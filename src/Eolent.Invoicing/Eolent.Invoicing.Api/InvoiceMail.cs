using System;
using System.Linq;
using System.Text.Json;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Mail;

namespace Eolent.Invoicing.Api;

/// <summary>The e-mail of a confirmed document (PRD PD3): its words in the print language, the seller's address for replies and the PDF.</summary>
internal static class InvoiceMail
{
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    internal static SendContent Compose(Invoice document, IServiceProvider services)
    {
        var pdf = InvoicePdfResponse.Render(document, services);
        var seller = JsonSerializer.Deserialize<InvoiceSnapshot>(document.Snapshot!, SnapshotJson)!.Seller;
        var (_, t) = InvoicePrintLabels.ForTag(document.PrintLanguage);
        var prefix = document.IsCreditNote ? "mail.creditNote." : "mail.";

        // A subject is one line: a line break or another control character in a name becomes a space.
        var name = string.Concat(seller.Name.Select(static c => char.IsControl(c) ? ' ' : c));
        string Fill(string key) => t[prefix + key].Replace("{number}", document.DocumentNumber, StringComparison.Ordinal).Replace("{seller}", name, StringComparison.Ordinal);

        var subject = Fill("subject");
        if (subject.Length > MailLimits.MaxSubjectLength)
        {
            var length = char.IsHighSurrogate(subject[MailLimits.MaxSubjectLength - 1]) ? MailLimits.MaxSubjectLength - 1 : MailLimits.MaxSubjectLength;
            subject = subject[..length];
        }

        return new SendContent(subject, Fill("text"), MailLimits.IsAddress(seller.Email) ? seller.Email : null, InvoicePdfResponse.FileName(document.DocumentNumber!), pdf);
    }
}
