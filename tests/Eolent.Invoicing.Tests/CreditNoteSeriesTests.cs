using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Fixture = Eolent.Invoicing.Tests.ServiceTests.Fixture;

namespace Eolent.Invoicing.Tests;

/// <summary>A seller has one active series per document type and never two with the same format (PRD N1).</summary>
public sealed class CreditNoteSeriesTests
{
    [Fact]
    [Trait("requirement", "N1")]
    public async Task The_credit_note_series_lives_beside_the_invoice_series_and_no_format_is_used_twice()
    {
        var f = new Fixture();
        var invoices = f.Seller.ActiveInvoiceSeries!;

        await f.SellerService.AddSeriesAsync(f.Seller, new CreateSeries("CN{yyyy}{counter:000}", 1, DocumentTypes.CreditNote), CancellationToken.None);
        Assert.Same(invoices, f.Seller.ActiveInvoiceSeries);
        Assert.Equal("CN{yyyy}{counter:000}", f.Seller.ActiveCreditNoteSeries!.Format);

        foreach (var request in new[] { new CreateSeries(invoices.Format, 1, DocumentTypes.CreditNote), new CreateSeries("CN{yyyy}{counter:000}", 1), new CreateSeries("CN{yyyy}{counter:000}", 1, DocumentTypes.CreditNote) })
        {
            var refused = await Assert.ThrowsAsync<EolentValidationException>(() => f.SellerService.AddSeriesAsync(f.Seller, request, CancellationToken.None));
            Assert.Equal("Invoicing.Series.FormatUsed", refused.Items.Single().Code);
        }

        await Assert.ThrowsAsync<EolentValidationException>(() => f.SellerService.AddSeriesAsync(f.Seller, new CreateSeries("D{counter:000}", 1, "debitNote"), CancellationToken.None));

        // A new credit note series retires only the credit note series.
        await f.SellerService.AddSeriesAsync(f.Seller, new CreateSeries("D{counter:000}", 1, DocumentTypes.CreditNote), CancellationToken.None);
        Assert.Equal("D{counter:000}", f.Seller.ActiveCreditNoteSeries!.Format);
        Assert.True(invoices.IsActive);
        Assert.Equal(2, f.Seller.Series.Count(static s => s.IsActive));
    }

    [Fact]
    [Trait("requirement", "N1")]
    [Trait("requirement", "S1")]
    public async Task A_seller_with_only_a_credit_note_series_issues_no_invoice()
    {
        var f = new Fixture();
        f.Seller.ActiveInvoiceSeries!.Retire();
        await f.SellerService.AddSeriesAsync(f.Seller, new CreateSeries("CN{counter:000}", 1, DocumentTypes.CreditNote), CancellationToken.None);
        var refused = await Assert.ThrowsAsync<EolentValidationException>(() => f.DraftAsync());
        Assert.Equal("Invoicing.Invoice.SellerHasNoSeries", refused.Items.Single().Code);
    }
}
