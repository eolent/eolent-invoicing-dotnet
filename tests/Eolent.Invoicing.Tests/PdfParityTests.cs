using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Fixture = Eolent.Invoicing.Tests.ServiceTests.Fixture;

namespace Eolent.Invoicing.Tests;

/// <summary>
/// The PDF says what the print page says (PRD PD1: the same content as I11 and CN12). The two are built separately, so this test reads both, word by word and in order: a fact added to, changed in or removed from one of
/// them alone fails it.
/// </summary>
public sealed class PdfParityTests
{
    // Everything that differs on purpose. Anything else that differs is a mistake.
    // 1. The page joins the facts of one paragraph with a middle dot; the PDF has a row for each.
    private const string PageSeparator = "·";

    // 2. The page writes "label: value"; the PDF holds the label and the value of a fact apart, and its layout sets them in two columns. So a colon at the end of a word is not compared.
    private const char LabelColon = ':';

    // 3. The title of the browser window and the style of the page are not text of the document: everything before <body> is left out.
    private static IEnumerable<string> Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(static w => w != PageSeparator).Select(static w => w.TrimEnd(LabelColon));

    private static List<string> PageWords(string html)
        => [.. Words(WebUtility.HtmlDecode(Regex.Replace(html[html.IndexOf("<body>", StringComparison.Ordinal)..], "<[^>]*>", " ")))];

    private static IEnumerable<string> Texts(PrintedBlock block) => block switch
    {
        PrintedParties p => p.Parties.SelectMany(static x => (IEnumerable<string>)[x.Caption, x.Name, .. x.Lines]),
        PrintedFacts f => f.Facts.SelectMany(static x => (IEnumerable<string>)[x.Label, x.Value]),
        PrintedTable t => t.Columns.Select(static c => c.Title).Concat(t.Rows.SelectMany(static r => r)),
        PrintedText t => [t.Text],
        _ => throw new InvalidOperationException("The test does not know the block " + block.GetType().Name + "."),
    };

    private static List<string> DocumentWords(PrintedDocument document) => [.. new[] { document.Title }.Concat(document.Blocks.SelectMany(Texts)).SelectMany(Words)];

    // An invoice and a credit note of it that use everything a document can show.
    private static async Task<(Invoice Invoice, Invoice Note)> DocumentsAsync()
    {
        var f = await CreditNoteServiceTests.ShopAsync();
        f.Seller.BankAccounts.Add(new SellerBankAccount { Id = Guid.CreateVersion7(), SellerId = f.Seller.Id, Name = "Main account", Iban = "CZ6508000000192000145399", AccountNumber = "19-2000145399/0800", Swift = "GIBACZPX" });
        var invoice = await f.Invoicing.CreateAsync(new CreateInvoice(f.Seller.Id, Fixture.CustomerCompany, new DateOnly(2026, 11, 24), "EUR", ConversionRate: 24.335m, IsReverseCharge: true, BankAccountId: f.Seller.BankAccounts[0].Id, Note: "Thank you <b>&amp;</b> \"goodbye\".\nSecond line.", DiscountPercent: 5m), CancellationToken.None);
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Consulting & <development>", 12m, 85.5m, DiscountPercent: 10m), CancellationToken.None);
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Reduced.Id, "Transport", 2m, 1045m), CancellationToken.None);
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "A typed total", LineTotal: 1234.56m), CancellationToken.None);
        var total = invoice.Calculate().GrandTotal;
        foreach (var (amount, day) in new[] { (total - 1000m, 22), (1000m, 8) })
        {
            var instalment = new InvoiceInstalment { Id = Guid.CreateVersion7(), InvoiceId = invoice.Id, Amount = amount, DueDate = new DateOnly(2026, 12, day) };
            invoice.Instalments.Add(instalment);
            f.Invoices.AddInstalment(instalment);
        }

        invoice.DueDate = new DateOnly(2026, 12, 22);
        await f.Invoicing.ConfirmAsync(invoice, CancellationToken.None);
        var note = await f.CreditNotes.CreateAsync(invoice.Id, new CreateCreditNote(new DateOnly(2026, 11, 26), "Returned <goods> & more", "A note on the credit note", Lines: [new CreditNoteLineRequest(invoice.Lines[0].Id, 5m), new CreditNoteLineRequest(invoice.Lines[1].Id, 1m)]), CancellationToken.None);
        await f.CreditNotes.ConfirmAsync(note, CancellationToken.None);
        return (invoice, note);
    }

    [Theory]
    [Trait("requirement", "PD1")]
    [InlineData("en")]
    [InlineData("cs")]
    public async Task The_PDF_of_an_invoice_and_of_a_credit_note_says_what_the_print_page_says(string language)
    {
        var (invoice, note) = await DocumentsAsync();

        foreach (var document in new[] { invoice, note })
        {
            document.PrintLanguage = language;
            document.Snapshot = DocumentCopies.Write(DocumentCopies.Read(document.Snapshot!) with { Language = language, Labels = InvoicePrintLabels.ForTag(language).Labels });
            Assert.Equal(PageWords(InvoicePrint.Render(document)), DocumentWords(InvoicePdfContent.Of(document)));
        }

        // The two documents together show every word the print pages have, so no part of either page is left out of the comparison. Not here: the other payment methods (a document has one), the words of the e-mail (PD3) and "number", a label that neither the page nor the PDF uses.
        var shown = string.Join(' ', DocumentWords(InvoicePdfContent.Of(invoice)).Concat(DocumentWords(InvoicePdfContent.Of(note))));
        var unused = InvoicePrintLabels.Tables[language]
            .Where(l => l.Key != "number" && !l.Key.Contains("mail.", StringComparison.Ordinal) && !l.Key.StartsWith("method.", StringComparison.Ordinal) && !shown.Contains(string.Join(' ', Words(l.Value)), StringComparison.Ordinal))
            .Select(static l => l.Key);
        Assert.Empty(unused);
    }
}
