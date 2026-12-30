using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Kernel.Errors;
using Fixture = Eolent.Invoicing.Tests.ServiceTests.Fixture;

namespace Eolent.Invoicing.Tests;

public sealed class PaymentStateTests
{
    private static InvoicePaymentStateWriter Writer(Fixture f, bool granted = true) => new(f.Invoices, f.Unit, f.Events, TimeProvider.System, new PaymentStateGrant(granted));

    private static Task<bool> SetAsync(InvoicePaymentStateWriter writer, Guid invoice, string state, decimal paid, long version)
        => writer.UpdateAsync(invoice, state, paid, version, CancellationToken.None);

    [Fact]
    [Trait("requirement", "I15")]
    [Trait("requirement", "K3")]
    public async Task The_state_is_absent_until_set_and_then_shows_the_newest_version()
    {
        var f = new Fixture();
        var invoice = await f.ConfirmedAsync();
        Assert.Null(invoice.PaymentState);
        var writer = Writer(f);

        Assert.True(await SetAsync(writer, invoice.Id, InvoicePaymentStates.PartlyPaid, 20m, 2));
        Assert.Equal((InvoicePaymentStates.PartlyPaid, 20m, 2L), (invoice.PaymentState, invoice.PaidAmount!.Value, invoice.PaymentStateVersion!.Value));
        Assert.NotNull(invoice.PaymentStateAsOf);
        var data = (PaymentStateChangedData)f.Events.Published.Single(static e => e.Type == InvoicePaymentStateWriter.Changed).Data;
        Assert.Equal((invoice.Id, 20m, 2L), (data.InvoiceId, data.PaidAmount, data.PaymentStateVersion));

        // A repeat and an older update change nothing and publish nothing.
        Assert.False(await SetAsync(writer, invoice.Id, InvoicePaymentStates.Paid, 99m, 2));
        Assert.False(await SetAsync(writer, invoice.Id, InvoicePaymentStates.Unpaid, 0m, 1));
        Assert.Equal((InvoicePaymentStates.PartlyPaid, 20m), (invoice.PaymentState, invoice.PaidAmount!.Value));
        Assert.Single(f.Events.Published, static e => e.Type == InvoicePaymentStateWriter.Changed);
    }

    [Fact]
    [Trait("requirement", "K3")]
    public async Task A_draft_an_unknown_invoice_a_wrong_value_and_a_host_that_did_not_grant_it_are_refused()
    {
        var f = new Fixture();
        var draft = await f.DraftAsync();
        var confirmed = await f.ConfirmedAsync();
        var writer = Writer(f);

        await Assert.ThrowsAsync<EolentException>(() => SetAsync(writer, draft.Id, InvoicePaymentStates.Paid, 1m, 1));
        await Assert.ThrowsAsync<EolentException>(() => SetAsync(writer, Guid.NewGuid(), InvoicePaymentStates.Paid, 1m, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => SetAsync(writer, confirmed.Id, "overpaid", 1m, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => SetAsync(writer, confirmed.Id, InvoicePaymentStates.Paid, 1.001m, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => SetAsync(writer, confirmed.Id, InvoicePaymentStates.Paid, Eolent.Invoicing.Domain.AmountLimits.Amount + 0.01m, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => SetAsync(writer, confirmed.Id, InvoicePaymentStates.Paid, 1m, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => SetAsync(writer, confirmed.Id, InvoicePaymentStates.Paid, -1m, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SetAsync(Writer(f, granted: false), confirmed.Id, InvoicePaymentStates.Paid, 1m, 1));
        Assert.Null(confirmed.PaymentState);
    }

    [Fact]
    [Trait("requirement", "I15")]
    public async Task A_duplicate_starts_without_a_payment_state()
    {
        var f = new Fixture();
        var invoice = await f.ConfirmedAsync();
        await SetAsync(Writer(f), invoice.Id, InvoicePaymentStates.Paid, invoice.GrandTotal!.Value, 1);
        var copy = await f.Invoicing.DuplicateAsync(invoice, CancellationToken.None);
        Assert.Equal((null, null), (copy.PaymentState, copy.PaymentStateVersion));
    }

    [Fact]
    [Trait("requirement", "K4")]
    public async Task The_seller_lookup_gives_the_accounting_currency_and_whether_it_is_active()
    {
        var f = new Fixture();
        ISellerLookup lookup = f.SellerService;
        Assert.Equal(new SellerInfo(f.Seller.Id, "CZK", true), await lookup.GetAsync(f.Seller.Id, CancellationToken.None));
        await f.SellerService.DeactivateAsync(f.Seller, CancellationToken.None);
        Assert.False((await lookup.GetAsync(f.Seller.Id, CancellationToken.None))!.IsActive);
        Assert.Null(await lookup.GetAsync(Guid.NewGuid(), CancellationToken.None));
    }
}
