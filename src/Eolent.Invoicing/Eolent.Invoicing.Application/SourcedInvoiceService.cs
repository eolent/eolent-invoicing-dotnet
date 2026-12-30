using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Outbox;

namespace Eolent.Invoicing.Application;

/// <summary>Whether the host lets another module create draft invoices (PRD O1).</summary>
/// <param name="Allowed">Granted by the host.</param>
public sealed record SourcedInvoiceGrant(bool Allowed);

/// <summary>The draft invoice of a record of another module (PRD O1 to O6). It never commits.</summary>
public sealed class SourcedInvoiceService : ISourcedInvoices
{
    private readonly InvoiceService _invoices;
    private readonly IInvoiceStore _store;
    private readonly IOutbox _outbox;
    private readonly TimeProvider _time;
    private readonly SourcedInvoiceGrant _grant;

    /// <summary>Creates the service.</summary>
    public SourcedInvoiceService(InvoiceService invoices, IInvoiceStore store, IOutbox outbox, TimeProvider time, SourcedInvoiceGrant grant)
    {
        ArgumentNullException.ThrowIfNull(invoices);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(grant);
        _invoices = invoices;
        _store = store;
        _outbox = outbox;
        _time = time;
        _grant = grant;
    }

    /// <inheritdoc />
    public async Task<SourcedInvoice> CreateDraftAsync(SourcedInvoiceRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_grant.Allowed)
        {
            throw new InvalidOperationException("The host has not granted the creation of invoices for other modules: add InvoicingModule with AcceptsSourcedInvoices = true.");
        }

        var source = Checked(request.Source);
        var key = Key(source.Module, source.Type, source.Id);
        if (await _store.FindBySourceAsync(key, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return Show(existing);
        }

        if (request.Lines is null || request.Lines.Count == 0)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.NoLines", "/lines")]);
        }

        var header = new CreateInvoice(
            request.SellerId,
            request.CustomerCompanyId,
            request.IssueDate ?? DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime),
            request.Currency,
            request.TaxPointDate,
            request.DueDate,
            request.PaymentTermDays,
            null,
            request.IsReverseCharge,
            request.BankAccountId,
            request.Note,
            request.ConversionRate,
            request.PaymentMethod);
        var invoice = await _invoices.BuildDraftAsync(header, cancellationToken).ConfigureAwait(false);
        invoice.SourceModule = source.Module;
        invoice.SourceType = source.Type;
        invoice.SourceId = source.Id;
        invoice.SourceLabel = string.IsNullOrWhiteSpace(source.Label) ? null : source.Label;
        invoice.SourceKey = key;

        // Every line is checked before anything is added to the caller's unit of work, so that a refusal leaves nothing in it.
        var lines = new List<InvoiceLine>();
        for (var index = 0; index < request.Lines.Count; index++)
        {
            lines.Add(await LineAsync(invoice, request.Lines[index], index, cancellationToken).ConfigureAwait(false));
        }

        _store.Add(invoice);
        foreach (var line in lines)
        {
            invoice.Lines.Add(line);
            _store.AddLine(line);
        }

        _outbox.Publish(InvoiceService.Created, new InvoiceEventData(invoice.Id, invoice.SellerId), invoice.Id.ToString());
        return Show(invoice);
    }

    /// <inheritdoc />
    public async Task<SourcedInvoice?> FindBySourceAsync(string sourceModule, string sourceType, string sourceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceModule);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceType);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        return await _store.FindBySourceAsync(Key(sourceModule, sourceType, sourceId), cancellationToken).ConfigureAwait(false) is { } found ? Show(found) : null;
    }

    private static SourcedInvoice Show(Invoice invoice) => new(invoice.Id, invoice.Status, invoice.DocumentNumber);

    // The lengths of the three parts are part of the hashed text, so that no two sources give the same one.
    private static string Key(string module, string type, string id)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{module.Length}:{module}{type.Length}:{type}{id}"))));

    private static InvoiceSource Checked(InvoiceSource? source)
    {
        if (source is null)
        {
            throw new EolentValidationException([ValidationItem.Required("/source")]);
        }

        foreach (var (field, value) in new[] { ("module", source.Module), ("type", source.Type), ("id", source.Id) })
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 100)
            {
                throw new EolentValidationException([ValidationItem.Invalid("/source/" + field)]);
            }
        }

        return source.Label?.Length > 255 ? throw new EolentValidationException([ValidationItem.Invalid("/source/label")]) : source;
    }

    private async Task<InvoiceLine> LineAsync(Invoice invoice, SourcedInvoiceLine? given, int index, CancellationToken cancellationToken)
    {
        var linePointer = FormattableString.Invariant($"/lines/{index}");
        if (given is null)
        {
            throw new EolentValidationException([ValidationItem.Required(linePointer)]);
        }

        try
        {
            var request = new CreateLine(given.TaxRateId, given.Narration, given.Quantity, given.UnitPrice, given.LineTotal, given.ProductId, given.DiscountPercent);
            var line = await _invoices.BuildLineAsync(invoice, request, given.AgreedPrice, cancellationToken).ConfigureAwait(false);

            // Nothing the caller gave is silently replaced (PRD O4): the price of the price list, or the total it gives, or a refusal.
            if ((given.UnitPrice is { } price && price != line.UnitPrice) || (given.LineTotal is { } total && total != line.LineTotal))
            {
                var priced = !given.AgreedPrice && await _invoices.PriceAsync(invoice, given.ProductId, false, cancellationToken).ConfigureAwait(false) is not null;
                throw new EolentValidationException([priced ? new ValidationItem("Invoicing.Line.PriceDiffers", given.UnitPrice is null ? "/lineTotal" : "/unitPrice") : ValidationItem.Invalid("/lineTotal")]);
            }

            return line;
        }
        catch (EolentValidationException error)
        {
            throw new EolentValidationException([.. error.Items.Select(i => new ValidationItem(i.Code, linePointer + i.BodyPath))]);
        }
    }
}
