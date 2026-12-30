using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Fixture = Eolent.Invoicing.Tests.ServiceTests.Fixture;

namespace Eolent.Invoicing.Tests;

/// <summary>No invoice charges less than nothing (PRD I3b): per tax rate, checked at confirmation.</summary>
public sealed class NegativeInvoiceTests
{
    [Theory]
    [Trait("requirement", "I3b")]
    [InlineData(100, -100.01, 50)]
    [InlineData(-1, 0, 50)]
    [InlineData(100, 0, -0.01)]
    [InlineData(-100, 0, 0)]
    public async Task A_rate_whose_lines_sum_below_zero_is_not_confirmed_and_takes_no_number(double first, double discount, double other)
    {
        var f = new Fixture();
        var invoice = await f.DraftAsync();
        await AddAsync(f, invoice, f.Standard, (decimal)first);
        await AddAsync(f, invoice, f.Standard, (decimal)discount);
        await AddAsync(f, invoice, f.Reduced, (decimal)other);

        var refused = await Assert.ThrowsAsync<EolentValidationException>(() => f.Invoicing.ConfirmAsync(invoice, CancellationToken.None));

        Assert.Equal(("Invoicing.Invoice.NegativeRate", "/lines"), (refused.Items.Single().Code, refused.Items.Single().BodyPath));
        Assert.True(invoice.IsDraft);
        Assert.Null(invoice.DocumentNumber);
        Assert.Empty(invoice.VatRows);
        Assert.DoesNotContain(f.Events.Published, static e => e.Type == "invoicing.invoice.confirmed");
    }

    [Theory]
    [Trait("requirement", "I3b")]
    [InlineData(100, -100, 0)]
    [InlineData(100, -40, 0.01)]
    [InlineData(0, 0, 0)]
    public async Task A_discount_line_may_bring_a_rate_down_to_zero(double first, double discount, double other)
    {
        var f = new Fixture();
        var invoice = await f.DraftAsync();
        await AddAsync(f, invoice, f.Standard, (decimal)first);
        await AddAsync(f, invoice, f.Standard, (decimal)discount);
        await AddAsync(f, invoice, f.Reduced, (decimal)other);

        await f.Invoicing.ConfirmAsync(invoice, CancellationToken.None);

        Assert.Equal(InvoiceStatuses.Confirmed, invoice.Status);
        Assert.True(invoice.GrandTotal >= 0m);
    }

    [Fact]
    [Trait("requirement", "I3b")]
    public async Task A_negative_quantity_and_a_negative_unit_price_count_like_a_typed_negative_total()
    {
        var f = new Fixture();
        var invoice = await f.DraftAsync();
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Returned", -2m, 10m), CancellationToken.None);
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Goods", 1m, 19.99m), CancellationToken.None);
        await Assert.ThrowsAsync<EolentValidationException>(() => f.Invoicing.ConfirmAsync(invoice, CancellationToken.None));
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "More goods", 1m, 0.01m), CancellationToken.None);
        await f.Invoicing.ConfirmAsync(invoice, CancellationToken.None);
        Assert.Equal(0m, invoice.GrandTotal);
    }

    // A typed total of zero is a line too; the quantity stays 1.
    private static Task<InvoiceLine> AddAsync(Fixture f, Invoice invoice, TaxRate rate, decimal total)
        => f.Invoicing.AddLineAsync(invoice, new CreateLine(rate.Id, "Line", LineTotal: total), CancellationToken.None);
}
