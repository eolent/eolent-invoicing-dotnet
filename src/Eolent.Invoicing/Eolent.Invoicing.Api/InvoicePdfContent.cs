using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Api;

/// <summary>
/// What the PDF of an invoice (PRD PD1) or credit note says: the facts of the printable page (<see cref="InvoicePrint"/>, I11 and CN12), from the same snapshot, with the same words and number formats. A fact added to
/// the page is added here too. Nothing is encoded: the texts are the data itself.
/// </summary>
internal static class InvoicePdfContent
{
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    internal static PrintedDocument Of(Invoice invoice)
    {
        var snapshot = JsonSerializer.Deserialize<InvoiceSnapshot>(invoice.Snapshot ?? throw new InvalidOperationException("Only a confirmed invoice is printed."), SnapshotJson)!;
        var (code, t) = InvoicePrintLabels.ForTag(snapshot.Language ?? invoice.PrintLanguage);
        var credit = invoice.IsCreditNote;
        var title = $"{t[credit ? "creditNote.title" : "title"]} {invoice.DocumentNumber}";
        var corrected = snapshot.CorrectedDocumentNumber ?? invoice.CorrectedDocumentNumber;
        var accountingCurrency = snapshot.AccountingCurrency ?? invoice.AccountingCurrency;
        var variableSymbol = credit ? corrected ?? throw new InvalidOperationException("A credit note is printed with the number of its invoice.") : invoice.DocumentNumber!;

        List<PrintedBlock> blocks = [new PrintedParties([Party(t["seller"], snapshot.Seller, t), Party(t["customer"], snapshot.Customer, t)])];
        List<PrintedFact> facts = [new(t["issued"], PrintFormat.Date(invoice.IssueDate)), new(t[credit ? "creditNote.date" : "taxpoint"], PrintFormat.Date(invoice.TaxPointDate))];
        if (credit)
        {
            facts.Add(new(t["creditNote.corrects"], corrected!));
            facts.Add(new(t["creditNote.reason"], invoice.Reason ?? string.Empty));
        }
        else
        {
            facts.Add(new(t["due"], PrintFormat.Date(invoice.DueDate)));
        }

        facts.Add(new(t["vs"], variableSymbol));
        if (!credit)
        {
            if (snapshot.Bank is { } bank)
            {
                facts.Add(new(t["bank"], string.Join(' ', new[] { bank.Name, bank.Iban, bank.AccountNumber, bank.Swift }.Where(static p => !string.IsNullOrWhiteSpace(p)))));
            }

            facts.Add(new(t["method"], t["method." + invoice.PaymentMethod]));
        }

        blocks.Add(new PrintedFacts(facts));
        AddLines(blocks, invoice, t);

        var rows = invoice.VatRows.OrderBy(static r => r.RatePercent).ToList();
        blocks.Add(Recapitulation(t, rows.Select(static r => (r.RatePercent, r.Base, r.Vat, r.Total))));
        blocks.Add(new PrintedText($"{t[credit ? "creditNote.total" : "grand"]}: {PrintFormat.Money(invoice.GrandTotal ?? 0m)} {invoice.Currency}", PrintedTextStyle.Total));
        if (credit)
        {
            if (accountingCurrency != invoice.Currency)
            {
                blocks.Add(new PrintedText($"{t["creditNote.rate"]}: {PrintFormat.Rate(invoice.ConversionRate)}"));
                blocks.Add(new PrintedText($"{t["accounting"]}: {accountingCurrency}", PrintedTextStyle.Heading));
                blocks.Add(Recapitulation(t, rows.Select(static r => (r.RatePercent, r.BaseAccounting, r.VatAccounting, r.TotalAccounting))));
                blocks.Add(new PrintedText($"{t["creditNote.total"]}: {PrintFormat.Money(invoice.GrandTotalAccounting ?? 0m)} {accountingCurrency}", PrintedTextStyle.Strong));
            }
        }
        else if (invoice.ConversionRate != 1m)
        {
            blocks.Add(new PrintedText($"{t["accounting"]}: {PrintFormat.Money(invoice.GrandTotalAccounting ?? 0m)} (× {PrintFormat.Rate(invoice.ConversionRate)})"));
        }

        if (invoice.Instalments.Count > 0)
        {
            blocks.Add(new PrintedText(t["instalments"], PrintedTextStyle.Heading));
            blocks.Add(new PrintedTable(
                [new(t["due"]), new(t["instalments.amount"], IsNumber: true)],
                [.. invoice.Instalments.OrderBy(static i => i.DueDate).Select(static i => (IReadOnlyList<string>)[PrintFormat.Date(i.DueDate), PrintFormat.Money(i.Amount)])]));
        }

        if (invoice.IsReverseCharge)
        {
            blocks.Add(new PrintedText(t["reverse"], PrintedTextStyle.Strong));
        }

        if (!string.IsNullOrWhiteSpace(invoice.Note))
        {
            blocks.Add(new PrintedText($"{t["note"]}: {invoice.Note}"));
        }

        return new PrintedDocument(code, title, blocks);
    }

    // The lines, with the column of the line discount only when a line has one, and with a document discount the subtotal and the discount of each rate (PRD DC4).
    private static void AddLines(List<PrintedBlock> blocks, Invoice invoice, IReadOnlyDictionary<string, string> t)
    {
        var discounted = invoice.Lines.Any(static l => l.DiscountPercent != 0m);
        List<PrintedColumn> columns = [new(t["narration"], Grows: true), new(t["qty"], IsNumber: true), new(t["price"], IsNumber: true)];
        if (discounted)
        {
            columns.Add(new(t["discount"], IsNumber: true));
        }

        columns.Add(new(t["rate"], IsNumber: true));
        columns.Add(new(t["total"], IsNumber: true));
        blocks.Add(new PrintedTable(columns, [.. invoice.Lines.OrderBy(static l => l.Position).Select(line =>
        {
            List<string> cells = [line.Narration, PrintFormat.Quantity(line.Quantity), line.UnitPrice is { } price ? PrintFormat.Money(price) : string.Empty];
            if (discounted)
            {
                cells.Add(line.DiscountPercent == 0m ? string.Empty : PrintFormat.Percent(line.DiscountPercent));
            }

            cells.Add(PrintFormat.Percent(line.TaxRatePercent));
            cells.Add(PrintFormat.Money(line.LineTotal));
            return (IReadOnlyList<string>)cells;
        })]));

        if (invoice.DiscountPercent != 0m)
        {
            blocks.Add(new PrintedText($"{t["subtotal"]}: {PrintFormat.Money(invoice.VatRows.Sum(static r => r.Base + r.Discount))}"));
            blocks.Add(new PrintedText($"{t["discount.document"]}: {PrintFormat.Percent(invoice.DiscountPercent)} %"));
            blocks.Add(new PrintedTable(
                [new(t["rate"]), new(t["subtotal"], IsNumber: true), new(t["discount.document"], IsNumber: true)],
                [.. invoice.VatRows.OrderBy(static r => r.RatePercent).Select(static r => (IReadOnlyList<string>)[PrintFormat.Percent(r.RatePercent), PrintFormat.Money(r.Base + r.Discount), PrintFormat.Money(-r.Discount)])]));
        }
    }

    private static PrintedTable Recapitulation(IReadOnlyDictionary<string, string> t, IEnumerable<(decimal Rate, decimal Base, decimal Vat, decimal Total)> rows)
        => new(
            [new(t["rate"]), new(t["base"], IsNumber: true), new(t["vat"], IsNumber: true), new(t["total"], IsNumber: true)],
            [.. rows.Select(static r => (IReadOnlyList<string>)[PrintFormat.Percent(r.Rate), PrintFormat.Money(r.Base), PrintFormat.Money(r.Vat), PrintFormat.Money(r.Total)])]);

    private static PrintedParty Party(string caption, PartySnapshot party, IReadOnlyDictionary<string, string> t)
    {
        List<string> lines = [];
        if (party.Address is { } address)
        {
            lines.Add($"{address.Line1}, {address.City} {address.PostalCode} {address.Country}");
        }

        if (!string.IsNullOrEmpty(party.RegistrationNumber))
        {
            lines.Add($"{t["regno"]}: {party.RegistrationNumber}");
        }

        if (!string.IsNullOrEmpty(party.TaxNumber))
        {
            lines.Add($"{t["taxno"]}: {party.TaxNumber}");
        }

        return new PrintedParty(caption, party.Name, lines);
    }
}
