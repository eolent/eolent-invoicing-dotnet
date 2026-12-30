using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Api;

/// <summary>
/// The printable invoice (PRD I11) or credit note (CN12): one HTML page that the browser prints to PDF. It is built from the invoice and the snapshot of the parties taken at confirmation, never from the live Parties records, in the language of the
/// invoice, with the currency of the invoice, the bank account of the invoice and the document number as the variable symbol. Every text that comes from data is HTML-encoded.
/// </summary>
public static class InvoicePrint
{
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    /// <summary>The page for a confirmed invoice. The language is the print language of the invoice when it is one of the languages released for printing (<see cref="InvoicePrintLabels"/>), English otherwise.</summary>
    public static string Render(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var snapshot = JsonSerializer.Deserialize<InvoiceSnapshot>(invoice.Snapshot ?? throw new InvalidOperationException("Only a confirmed invoice is printed."), SnapshotJson)!;
        var (code, t) = InvoicePrintLabels.ForTag(invoice.PrintLanguage);
        var culture = CultureInfo.InvariantCulture;
        string E(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);
        string M(decimal amount) => amount.ToString("N2", culture).Replace(',', ' ');
        string D(DateOnly date) => date.ToString("yyyy-MM-dd", culture);

        // A credit note prints as an invoice does, without what is only about paying, and with what it corrects and why (PRD CN12).
        var credit = invoice.IsCreditNote;
        var title = t[credit ? "creditNote.title" : "title"];
        var variableSymbol = credit ? invoice.CorrectedDocumentNumber ?? throw new InvalidOperationException("A credit note is printed with the number of its invoice.") : invoice.DocumentNumber;

        var page = new StringBuilder();
        page.Append("<!doctype html><html lang=\"").Append(E(code)).Append("\"><head><meta charset=\"utf-8\"><title>").Append(E(title)).Append(' ').Append(E(invoice.DocumentNumber)).Append("</title>")
            .Append("<style>body{font-family:sans-serif;margin:2rem;color:#111}table{border-collapse:collapse;width:100%;margin:1rem 0}th,td{border-bottom:1px solid #ccc;padding:.3rem;text-align:left}td.n,th.n{text-align:right}.parties{display:flex;gap:2rem}.parties div{flex:1}@media print{body{margin:0}}</style></head><body>");
        page.Append("<h1>").Append(E(title)).Append(' ').Append(E(invoice.DocumentNumber)).Append("</h1>");
        page.Append("<div class=\"parties\">").Append(Party(t["seller"], snapshot.Seller, t, E)).Append(Party(t["customer"], snapshot.Customer, t, E)).Append("</div>");
        page.Append("<p>").Append(E(t["issued"])).Append(": ").Append(D(invoice.IssueDate)).Append(" &middot; ").Append(E(t[credit ? "creditNote.date" : "taxpoint"])).Append(": ").Append(D(invoice.TaxPointDate));
        if (!credit)
        {
            page.Append(" &middot; ").Append(E(t["due"])).Append(": ").Append(D(invoice.DueDate));
        }
        else
        {
            page.Append("</p><p>").Append(E(t["creditNote.corrects"])).Append(": <strong>").Append(E(invoice.CorrectedDocumentNumber)).Append("</strong></p><p>").Append(E(t["creditNote.reason"])).Append(": ").Append(E(invoice.Reason));
        }

        page.Append("</p><p>").Append(E(t["vs"])).Append(": <strong>").Append(E(variableSymbol)).Append("</strong>");
        if (!credit)
        {
            if (snapshot.Bank is { } bank)
            {
                page.Append(" &middot; ").Append(E(t["bank"])).Append(": ").Append(E(string.Join(' ', new[] { bank.Name, bank.Iban, bank.AccountNumber, bank.Swift }.Where(static p => !string.IsNullOrWhiteSpace(p)))));
            }

            page.Append(" &middot; ").Append(E(t["method"])).Append(": ").Append(E(t["method." + invoice.PaymentMethod]));
        }

        // The column of the line discount is there only when a line has one (PRD DC4).
        var discounted = invoice.Lines.Any(static l => l.DiscountPercent != 0m);
        string P(decimal percent) => percent.ToString("0.##", culture);
        page.Append("</p><table><thead><tr><th>").Append(E(t["narration"])).Append("</th><th class=\"n\">").Append(E(t["qty"])).Append("</th><th class=\"n\">").Append(E(t["price"]));
        if (discounted)
        {
            page.Append("</th><th class=\"n\">").Append(E(t["discount"]));
        }

        page.Append("</th><th class=\"n\">").Append(E(t["rate"])).Append("</th><th class=\"n\">").Append(E(t["total"])).Append("</th></tr></thead><tbody>");
        foreach (var line in invoice.Lines.OrderBy(static l => l.Position))
        {
            page.Append("<tr><td>").Append(E(line.Narration)).Append("</td><td class=\"n\">").Append(line.Quantity.ToString("0.####", culture)).Append("</td><td class=\"n\">").Append(line.UnitPrice is { } price ? M(price) : string.Empty)
                .Append(discounted ? "</td><td class=\"n\">" + (line.DiscountPercent == 0m ? string.Empty : P(line.DiscountPercent)) : string.Empty)
                .Append("</td><td class=\"n\">").Append(line.TaxRatePercent.ToString("0.##", culture)).Append("</td><td class=\"n\">").Append(M(line.LineTotal)).Append("</td></tr>");
        }

        // With a document discount: the subtotal of the lines, the percent and the discount of each rate, before the bases and the VAT (PRD DC4).
        if (invoice.DiscountPercent != 0m)
        {
            page.Append("</tbody></table><p>").Append(E(t["subtotal"])).Append(": ").Append(M(invoice.VatRows.Sum(static r => r.Base + r.Discount))).Append("</p><p>").Append(E(t["discount.document"])).Append(": ").Append(P(invoice.DiscountPercent)).Append(" %</p>")
                .Append("<table><thead><tr><th>").Append(E(t["rate"])).Append("</th><th class=\"n\">").Append(E(t["subtotal"])).Append("</th><th class=\"n\">").Append(E(t["discount.document"])).Append("</th></tr></thead><tbody>");
            foreach (var row in invoice.VatRows.OrderBy(static r => r.RatePercent))
            {
                page.Append("<tr><td>").Append(P(row.RatePercent)).Append("</td><td class=\"n\">").Append(M(row.Base + row.Discount)).Append("</td><td class=\"n\">").Append(M(-row.Discount)).Append("</td></tr>");
            }
        }

        page.Append("</tbody></table><table><thead><tr><th>").Append(E(t["rate"])).Append("</th><th class=\"n\">").Append(E(t["base"])).Append("</th><th class=\"n\">").Append(E(t["vat"])).Append("</th><th class=\"n\">").Append(E(t["total"])).Append("</th></tr></thead><tbody>");
        foreach (var row in invoice.VatRows.OrderBy(static r => r.RatePercent))
        {
            page.Append("<tr><td>").Append(row.RatePercent.ToString("0.##", culture)).Append("</td><td class=\"n\">").Append(M(row.Base)).Append("</td><td class=\"n\">").Append(M(row.Vat)).Append("</td><td class=\"n\">").Append(M(row.Total)).Append("</td></tr>");
        }

        page.Append("</tbody></table><h2>").Append(E(t[credit ? "creditNote.total" : "grand"])).Append(": ").Append(M(invoice.GrandTotal ?? 0m)).Append(' ').Append(E(invoice.Currency)).Append("</h2>");
        if (credit)
        {
            if (invoice.AccountingCurrency != invoice.Currency)
            {
                page.Append("<p>").Append(E(t["creditNote.rate"])).Append(": ").Append(invoice.ConversionRate.ToString("0.######", culture)).Append("</p><p>").Append(E(t["accounting"])).Append(": ").Append(E(invoice.AccountingCurrency))
                    .Append("</p><table><thead><tr><th>").Append(E(t["rate"])).Append("</th><th class=\"n\">").Append(E(t["base"])).Append("</th><th class=\"n\">").Append(E(t["vat"])).Append("</th><th class=\"n\">").Append(E(t["total"])).Append("</th></tr></thead><tbody>");
                foreach (var row in invoice.VatRows.OrderBy(static r => r.RatePercent))
                {
                    page.Append("<tr><td>").Append(row.RatePercent.ToString("0.##", culture)).Append("</td><td class=\"n\">").Append(M(row.BaseAccounting)).Append("</td><td class=\"n\">").Append(M(row.VatAccounting)).Append("</td><td class=\"n\">").Append(M(row.TotalAccounting)).Append("</td></tr>");
                }

                page.Append("</tbody></table><p><strong>").Append(E(t["creditNote.total"])).Append(": ").Append(M(invoice.GrandTotalAccounting ?? 0m)).Append(' ').Append(E(invoice.AccountingCurrency)).Append("</strong></p>");
            }
        }
        else if (invoice.ConversionRate != 1m)
        {
            page.Append("<p>").Append(E(t["accounting"])).Append(": ").Append(M(invoice.GrandTotalAccounting ?? 0m)).Append(" (&times; ").Append(invoice.ConversionRate.ToString("0.######", culture)).Append(")</p>");
        }

        if (invoice.Instalments.Count > 0)
        {
            page.Append("<h3>").Append(E(t["instalments"])).Append("</h3><table><thead><tr><th>").Append(E(t["due"])).Append("</th><th class=\"n\">").Append(E(t["instalments.amount"])).Append("</th></tr></thead><tbody>");
            foreach (var instalment in invoice.Instalments.OrderBy(static i => i.DueDate))
            {
                page.Append("<tr><td>").Append(D(instalment.DueDate)).Append("</td><td class=\"n\">").Append(M(instalment.Amount)).Append("</td></tr>");
            }

            page.Append("</tbody></table>");
        }

        if (invoice.IsReverseCharge)
        {
            page.Append("<p><strong>").Append(E(t["reverse"])).Append("</strong></p>");
        }

        if (!string.IsNullOrWhiteSpace(invoice.Note))
        {
            page.Append("<p>").Append(E(t["note"])).Append(": ").Append(E(invoice.Note)).Append("</p>");
        }

        return page.Append("</body></html>").ToString();
    }

    private static string Party(string title, PartySnapshot party, IReadOnlyDictionary<string, string> t, Func<string?, string> e)
    {
        var text = new StringBuilder("<div><h3>").Append(e(title)).Append("</h3><p><strong>").Append(e(party.Name)).Append("</strong>");
        if (party.Address is { } address)
        {
            text.Append("<br>").Append(e(address.Line1)).Append(", ").Append(e(address.City)).Append(' ').Append(e(address.PostalCode)).Append(' ').Append(e(address.Country));
        }

        if (!string.IsNullOrEmpty(party.RegistrationNumber))
        {
            text.Append("<br>").Append(e(t["regno"])).Append(": ").Append(e(party.RegistrationNumber));
        }

        if (!string.IsNullOrEmpty(party.TaxNumber))
        {
            text.Append("<br>").Append(e(t["taxno"])).Append(": ").Append(e(party.TaxNumber));
        }

        return text.Append("</p></div>").ToString();
    }
}
