using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Eolent.Architecture;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Tests;

/// <summary>
/// The printed page of layout 1 (PRD IS1): a change of what it shows is a new layout version with its own golden file. The files in <c>golden</c> are the same as those of eolent-invoicing-kotlin,
/// so both implementations print a document alike, but for how a letter outside ASCII is written.
/// </summary>
public sealed class LayoutGoldenTests
{
    private const string Parties = "\"seller\":{\"name\":\"Seller s.r.o.\",\"registrationNumber\":\"12345678\",\"taxNumber\":\"CZ12345678\","
        + "\"address\":{\"line1\":\"Long Street 1\",\"city\":\"Praha\",\"postalCode\":\"110 00\",\"country\":\"CZ\"}},"
        + "\"customer\":{\"name\":\"Customer <a.s.>\",\"registrationNumber\":null,\"taxNumber\":null,\"address\":null}";

    private const string InvoiceCopy = "{" + Parties + ",\"bank\":{\"name\":\"Bank\",\"iban\":\"CZ6508000000192000145399\",\"swift\":\"GIBACZPX\",\"accountNumber\":null},"
        + "\"version\":2,\"language\":\"cs\",\"layout\":\"1\",\"currencyDecimals\":2,\"accountingCurrency\":\"CZK\"}";

    private const string CreditNoteCopy = "{" + Parties + ",\"bank\":null,\"version\":2,\"language\":\"en\",\"layout\":\"1\",\"currencyDecimals\":2,"
        + "\"accountingCurrency\":\"CZK\",\"correctedDocumentNumber\":\"20260001\"}";

    private static Invoice Document(bool credit)
    {
        var sign = credit ? -1m : 1m;
        var document = new Invoice
        {
            Id = Guid.CreateVersion7(),
            DocumentType = credit ? DocumentTypes.CreditNote : DocumentTypes.Invoice,
            CorrectsInvoiceId = credit ? Guid.CreateVersion7() : null,
            Reason = credit ? "Returned goods" : null,
            Status = InvoiceStatuses.Confirmed,
            DocumentNumber = credit ? "CN2026001" : "20260001",
            // What the copy says wins over these: the page must not show them.
            PrintLanguage = "de",
            AccountingCurrency = "PLN",
            CorrectedDocumentNumber = credit ? "other" : null,
            Currency = "EUR",
            ConversionRate = 25m,
            IssueDate = new DateOnly(2026, 11, 24),
            TaxPointDate = new DateOnly(2026, 11, 20),
            DueDate = new DateOnly(2026, 12, 8),
            IsReverseCharge = true,
            DiscountPercent = 10m,
            Note = "Thank you",
            Snapshot = credit ? CreditNoteCopy : InvoiceCopy,
            GrandTotal = 2178.00m * sign,
            GrandTotalAccounting = 54450.00m * sign,
        };
        document.Lines.Add(new InvoiceLine
        {
            Id = Guid.CreateVersion7(),
            InvoiceId = document.Id,
            Narration = "Consulting & support",
            Quantity = 2.5m * sign,
            UnitPrice = 1000m,
            DiscountPercent = 20m,
            TaxRatePercent = 21m,
            LineTotal = 2000m * sign,
        });
        document.VatRows.Add(new InvoiceVatRow
        {
            Id = Guid.CreateVersion7(),
            InvoiceId = document.Id,
            RatePercent = 21m,
            Discount = 200m * sign,
            Base = 1800m * sign,
            Vat = 378m * sign,
            Total = 2178m * sign,
            BaseAccounting = 45000m * sign,
            VatAccounting = 9450m * sign,
            TotalAccounting = 54450m * sign,
        });
        if (!credit)
        {
            document.Instalments.Add(new InvoiceInstalment { Id = Guid.CreateVersion7(), InvoiceId = document.Id, DueDate = new DateOnly(2026, 12, 1), Amount = 1000m });
            document.Instalments.Add(new InvoiceInstalment { Id = Guid.CreateVersion7(), InvoiceId = document.Id, DueDate = new DateOnly(2026, 12, 8), Amount = 1178m });
        }

        return document;
    }

    [Theory]
    [Trait("requirement", "IS1")]
    [InlineData(false, "layout-1-invoice.html")]
    [InlineData(true, "layout-1-credit-note.html")]
    public void Layout_1_prints_as_the_golden_file(bool credit, string file)
    {
        var golden = File.ReadAllText(Path.Combine(ProjectGraph.FindRoot("Eolent.Invoicing.sln"), "tests", "Eolent.Invoicing.Tests", "golden", file));

        // .NET writes letters such as á as character references, which a browser shows as the same letter.
        var page = Regex.Replace(InvoicePrint.Render(Document(credit)), "&#([0-9]+);", static m => char.ConvertFromUtf32(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)), RegexOptions.None, TimeSpan.FromSeconds(1));

        Assert.Equal(golden.TrimEnd('\r', '\n'), page);
    }
}
