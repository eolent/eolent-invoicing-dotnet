using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.Invoicing.Application;

/// <summary>What a client sends to e-mail a confirmed document (PRD PD3).</summary>
/// <param name="Recipients">One to ten addresses; the customer's invoicing e-mail when null.</param>
/// <param name="Message">A text of at most 2000 characters that goes before the standard text.</param>
public sealed record SendDocument(IReadOnlyList<string>? Recipients = null, string? Message = null);

/// <summary>What is sent: the words in the print language and the file.</summary>
/// <param name="Subject">The subject.</param>
/// <param name="Text">The standard text.</param>
/// <param name="ReplyTo">The general e-mail of the seller's company as the snapshot holds it.</param>
/// <param name="FileName">The name of the attachment.</param>
/// <param name="Pdf">The file.</param>
public sealed record SendContent(string Subject, string Text, string? ReplyTo, string FileName, byte[] Pdf);

/// <summary>The position of a send in the list, newest first.</summary>
/// <param name="CreatedAt">When it was sent.</param>
/// <param name="Id">The identifier.</param>
public sealed record SendPosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>A page of sends.</summary>
/// <param name="Items">The sends.</param>
/// <param name="HasMore">Whether there are more.</param>
public sealed record SendPage(IReadOnlyList<InvoiceSend> Items, bool HasMore);

/// <summary>The traces of sending.</summary>
public interface IInvoiceSendStore
{
    /// <summary>Adds a trace to the unit of work.</summary>
    void Add(InvoiceSend send);

    /// <summary>The trace, tracked; null when the tenant has none.</summary>
    Task<InvoiceSend?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The traces of one document, or those with an address (compared without case), newest first.</summary>
    Task<SendPage> ListAsync(Guid? invoiceId, string? recipient, int limit, SendPosition? after, CancellationToken cancellationToken);

    /// <summary>The traces, tracked, that still hold addresses, of the documents of a customer.</summary>
    Task<IReadOnlyList<InvoiceSend>> ListWithRecipientsAsync(Guid customerCompanyId, CancellationToken cancellationToken);
}

/// <summary>Sends confirmed documents by e-mail through the platform's mail sender and keeps their traces (PRD PD3 to PD5).</summary>
public sealed class InvoiceSendService(IInvoiceSendStore sends, ICatalogStore catalog, IMailSender mail, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
{
    /// <summary>The most addresses of one send.</summary>
    public const int MaxRecipients = 10;

    /// <summary>The longest message a person may add.</summary>
    public const int MaxMessageLength = 2000;

    /// <summary>
    /// Queues the e-mail and writes its trace in one unit of work, so a refused or failed request sends nothing. The recipients and the message are checked before <paramref name="compose"/> makes the file.
    /// The document does not change.
    /// </summary>
    public async Task<InvoiceSend> SendAsync(Invoice document, SendDocument request, Func<Task<SendContent>> compose, Guid sentBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(compose);

        // The kernel's stand-in of an application without the mail module: nothing would ever be sent, so nothing is made.
        if (mail is UnavailableMailSender)
        {
            throw NotAvailable();
        }

        var recipients = await RecipientsAsync(document, request.Recipients, cancellationToken).ConfigureAwait(false);
        var message = request.Message?.Trim();
        if (message is not null && (message.Length > MaxMessageLength || message.Any(static c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/message")]);
        }

        var content = await compose().ConfigureAwait(false);
        if (content.Pdf.Length > MailLimits.MaxAttachmentBytes)
        {
            throw EolentException.Of("Invoicing.Send.FileTooLarge", 409);
        }

        var send = new InvoiceSend
        {
            Id = ids.NewId(),
            InvoiceId = document.Id,
            Recipients = InvoiceSend.Join(recipients),
            ReplyTo = content.ReplyTo,
            PdfSha256 = SHA256.HashData(content.Pdf),
            SentBy = sentBy,
            CreatedAt = time.GetUtcNow(),
        };
        sends.Add(send);
        var text = string.IsNullOrEmpty(message) ? content.Text : message + "\n\n" + content.Text;
        var queued = await mail.QueueAsync(
            new MailMessage(Key(send.Id), recipients, content.Subject, text, ReplyTo: content.ReplyTo, Attachments: [new MailAttachment(content.FileName, "application/pdf", content.Pdf)]),
            cancellationToken).ConfigureAwait(false);
        if (queued == MailQueueResult.NotAvailable)
        {
            throw NotAvailable();
        }

        await unit.CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
        return send;
    }

    /// <summary>The traces of one document, or those with an address.</summary>
    public Task<SendPage> ListAsync(Guid? invoiceId, string? recipient, int limit, SendPosition? after, CancellationToken cancellationToken)
        => sends.ListAsync(invoiceId, recipient, limit, after, cancellationToken);

    /// <summary>Removes the addresses of one trace (PRD PD5); a repeat changes nothing. The date, the status and the hash stay.</summary>
    public async Task<InvoiceSend> ForgetRecipientsAsync(Guid sendId, CancellationToken cancellationToken)
    {
        var send = await sends.GetAsync(sendId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        if (send.Recipients is not null)
        {
            send.Recipients = null;
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return send;
    }

    /// <summary>The key of the mail of a send: no personal data in it.</summary>
    public static string Key(Guid sendId) => MailKeyPrefix + sendId.ToString("D");

    internal const string MailKeyPrefix = "invoicing:send:";

    private static EolentException NotAvailable() => EolentException.Of("Invoicing.Send.NotAvailable", 409);

    private async Task<IReadOnlyList<string>> RecipientsAsync(Invoice document, IReadOnlyList<string>? given, CancellationToken cancellationToken)
    {
        var addresses = given;
        if (addresses is null)
        {
            var settings = await catalog.GetSettingsAsync(document.CustomerCompanyId, cancellationToken).ConfigureAwait(false);
            addresses = string.IsNullOrWhiteSpace(settings?.InvoicingEmail) ? [] : [settings.InvoicingEmail];
        }

        if (addresses.Count == 0)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Send.NoRecipient", "/recipients")]);
        }

        var trimmed = addresses.Select(static a => a?.Trim() ?? string.Empty).ToList();
        var invalid = trimmed.Select(static (a, i) => (a, i)).Where(static x => !MailLimits.IsAddress(x.a)).Select(static x => ValidationItem.Invalid($"/recipients/{x.i}")).ToList();
        if (invalid.Count > 0)
        {
            throw new EolentValidationException(invalid);
        }

        var distinct = trimmed.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return distinct.Count <= MaxRecipients ? distinct : throw new EolentValidationException([ValidationItem.Invalid("/recipients")]);
    }
}

/// <summary>
/// Takes the outcome of a send from the events of the mail module (PRD PD4). The mail module is optional: without it the events never come. Delivery is at least once and a repeat changes nothing.
/// </summary>
public sealed class MailOutcomeSubscriber(IInvoiceSendStore sends, IUnitOfWork unit) : IEventSubscriber
{
    /// <inheritdoc />
    public IReadOnlyCollection<string> EventTypes { get; } = ["mail.message.sent", "mail.message.failed"];

    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var key = envelope.Data.GetProperty("key").GetString();

        // Every module queues mail: only the keys of this one are looked at.
        if (key is null || !key.StartsWith(InvoiceSendService.MailKeyPrefix, StringComparison.Ordinal) || !Guid.TryParse(key.AsSpan(InvoiceSendService.MailKeyPrefix.Length), out var id))
        {
            return;
        }

        var send = await sends.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (send is not { Status: SendStatuses.Queued })
        {
            return;
        }

        var failed = envelope.Type == "mail.message.failed";
        send.Status = failed ? SendStatuses.Failed : SendStatuses.Sent;

        // The mail module reports codes. Anything else could quote the relay, and with it an address: it is not kept.
        send.FailureReason = failed && envelope.Data.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String && IsCode(reason.GetString()!) ? reason.GetString() : null;
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool IsCode(string reason)
        => reason.Length is > 0 and <= 50 && char.IsAsciiLetterLower(reason[0]) && reason.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
}
