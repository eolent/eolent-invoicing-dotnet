using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Fixture = Eolent.Invoicing.Tests.ServiceTests.Fixture;

namespace Eolent.Invoicing.Tests;

/// <summary>The printed credit note (PRD CN12).</summary>
public sealed class CreditNotePrintTests
{
    private static readonly DateOnly Day = new(2026, 11, 24);

    private static async Task<(Invoice Invoice, Invoice Note)> CreditedAsync(string language, string currency, decimal? rate, bool reverseCharge = false)
    {
        var f = await CreditNoteServiceTests.ShopAsync();
        f.Seller.BankAccounts.Add(new SellerBankAccount { Id = Guid.CreateVersion7(), SellerId = f.Seller.Id, Name = "Main", Iban = "CZ6508000000192000145399" });
        var invoice = await f.Invoicing.CreateAsync(new CreateInvoice(f.Seller.Id, Fixture.CustomerCompany, Day, currency, ConversionRate: rate, PrintLanguage: language, IsReverseCharge: reverseCharge, BankAccountId: f.Seller.BankAccounts[0].Id), CancellationToken.None);
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Goods", 2m, 50m), CancellationToken.None);
        await f.Invoicing.ConfirmAsync(invoice, CancellationToken.None);
        var note = await f.CreditNotes.CreateAsync(invoice.Id, new CreateCreditNote(new DateOnly(2026, 11, 20), "Returned <b>", "Sorry", Lines: [new CreditNoteLineRequest(invoice.Lines[0].Id, 1m)]), CancellationToken.None);
        await f.CreditNotes.ConfirmAsync(note, CancellationToken.None);
        return (invoice, note);
    }

    [Theory]
    [Trait("requirement", "CN12")]
    [InlineData("cs", "Opravný daňový doklad", "Datum opravy", "Variabilní symbol")]
    [InlineData("en", "Credit note", "Date of correction", "Variable symbol")]
    public async Task A_credit_note_prints_as_a_correction_of_its_invoice(string language, string title, string correctionDate, string variableSymbol)
    {
        var (invoice, note) = await CreditedAsync(language, "EUR", 25m);
        var page = InvoicePrint.Render(note);
        var t = InvoicePrintLabels.ForTag(language).Labels;

        Assert.Contains($"<h1>{Encoded(title)} {note.DocumentNumber}</h1>", page, StringComparison.Ordinal);
        foreach (var expected in new[]
        {
            Encoded(t["creditNote.corrects"]) + ": <strong>" + invoice.DocumentNumber,
            Encoded(t["creditNote.reason"]) + ": Returned &lt;b&gt;",
            Encoded(correctionDate) + ": 2026-11-20",
            Encoded(t["issued"]) + ": 2026-11-24",
            Encoded(variableSymbol) + ": <strong>" + invoice.DocumentNumber,
            "CZ12345678",
            "<td>21</td><td class=\"n\">-50.00</td><td class=\"n\">-10.50</td><td class=\"n\">-60.50</td>",
            "<td>21</td><td class=\"n\">-1 250.00</td><td class=\"n\">-262.50</td><td class=\"n\">-1 512.50</td>",
            Encoded(t["creditNote.total"]) + ": -60.50 EUR",
            Encoded(t["creditNote.rate"]) + ": 25",
            "CZK",
            "Sorry",
        })
        {
            Assert.Contains(expected, page, StringComparison.Ordinal);
        }

        foreach (var absent in new[] { t["due"], t["bank"], t["method"], "CZ6508000000192000145399", t["reverse"] })
        {
            Assert.DoesNotContain(Encoded(absent), page, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("requirement", "CN12")]
    public async Task A_credit_note_in_the_accounting_currency_shows_no_conversion_and_a_reverse_charge_is_stated()
    {
        var (_, note) = await CreditedAsync("de", "CZK", null, reverseCharge: true);
        var page = InvoicePrint.Render(note);
        var t = InvoicePrintLabels.ForTag("de").Labels;
        Assert.Contains("<html lang=\"en\">", page, StringComparison.Ordinal);
        Assert.Contains(Encoded(t["reverse"]), page, StringComparison.Ordinal);
        Assert.DoesNotContain(Encoded(t["creditNote.rate"]), page, StringComparison.Ordinal);
        Assert.DoesNotContain(Encoded(t["accounting"]), page, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "CN12")]
    public void Every_language_has_the_words_of_a_credit_note()
        => Assert.All(InvoicePrintLabels.Tables.Values, static table => Assert.Equal(6, table.Keys.Count(static k => k.StartsWith("creditNote.", StringComparison.Ordinal))));

    private static string Encoded(string text) => System.Net.WebUtility.HtmlEncode(text);
}
