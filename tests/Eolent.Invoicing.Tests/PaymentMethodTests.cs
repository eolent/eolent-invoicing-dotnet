using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Fixture = Eolent.Invoicing.Tests.ServiceTests.Fixture;

namespace Eolent.Invoicing.Tests;

public sealed class PaymentMethodTests
{
    private static Patch Change(string json) => Patch.Read(JsonDocument.Parse(json).RootElement, ["paymentMethod", "paidAtConfirmation", "defaultPaymentMethod"], ["paidAtConfirmation"], []);

    private static CreateInvoice Draft(Fixture f, string? method = null, bool paid = false)
        => new(f.Seller.Id, Fixture.CustomerCompany, new DateOnly(2026, 11, 24), PaymentMethod: method, PaidAtConfirmation: paid);

    private static async Task<string> RefusedAsync(Func<Task> act)
        => Assert.Single((await Assert.ThrowsAsync<EolentValidationException>(act)).Items).Code;

    [Fact]
    [Trait("requirement", "I13")]
    public async Task A_draft_takes_the_sellers_payment_method_unless_it_says_another()
    {
        var f = new Fixture();
        Assert.Equal(PaymentMethods.BankTransfer, (await f.DraftAsync()).PaymentMethod);

        await f.SellerService.UpdateAsync(f.Seller, Change("""{ "defaultPaymentMethod": "card" }"""), CancellationToken.None);
        Assert.Equal(PaymentMethods.Card, (await f.DraftAsync()).PaymentMethod);
        Assert.Equal(PaymentMethods.Cash, (await f.Invoicing.CreateAsync(Draft(f, PaymentMethods.Cash), CancellationToken.None)).PaymentMethod);
    }

    [Fact]
    [Trait("requirement", "I13")]
    public async Task A_method_that_is_not_on_the_list_is_refused_and_a_duplicate_keeps_the_method()
    {
        var f = new Fixture();
        await RefusedAsync(() => f.Invoicing.CreateAsync(Draft(f, "barter"), CancellationToken.None));
        var invoice = await f.Invoicing.CreateAsync(Draft(f, PaymentMethods.Cash, paid: true), CancellationToken.None);
        await RefusedAsync(() => f.Invoicing.UpdateAsync(invoice, Change("""{ "paymentMethod": "barter" }"""), CancellationToken.None));
        await RefusedAsync(() => f.SellerService.UpdateAsync(f.Seller, Change("""{ "defaultPaymentMethod": "barter" }"""), CancellationToken.None));

        var copy = await f.Invoicing.DuplicateAsync(invoice, CancellationToken.None);
        Assert.Equal((PaymentMethods.Cash, true), (copy.PaymentMethod, copy.PaidAtConfirmation));
    }

    [Theory]
    [InlineData(PaymentMethods.Cash)]
    [InlineData(PaymentMethods.Card)]
    [InlineData(PaymentMethods.QrPayment)]
    [Trait("requirement", "I14")]
    public async Task Cash_card_and_QR_payment_can_be_paid_at_confirmation(string method)
    {
        var f = new Fixture();
        Assert.True((await f.Invoicing.CreateAsync(Draft(f, method, paid: true), CancellationToken.None)).PaidAtConfirmation);
    }

    [Fact]
    [Trait("requirement", "I14")]
    public async Task Another_method_is_refused_when_the_draft_is_saved_and_when_it_is_confirmed()
    {
        var f = new Fixture();
        const string Code = "Invoicing.Invoice.NotPayableAtConfirmation";
        Assert.Equal(Code, await RefusedAsync(() => f.Invoicing.CreateAsync(Draft(f, paid: true), CancellationToken.None)));

        var invoice = await f.Invoicing.CreateAsync(Draft(f, PaymentMethods.Cash, paid: true), CancellationToken.None);
        Assert.Equal(Code, await RefusedAsync(() => f.Invoicing.UpdateAsync(invoice, Change("""{ "paymentMethod": "cashOnDelivery" }"""), CancellationToken.None)));
        Assert.Equal(PaymentMethods.Cash, invoice.PaymentMethod);

        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "A", LineTotal: 100m), CancellationToken.None);
        invoice.PaymentMethod = PaymentMethods.BankTransfer;
        Assert.Equal(Code, await RefusedAsync(() => f.Invoicing.ConfirmAsync(invoice, CancellationToken.None)));
        Assert.True(invoice.IsDraft);
    }

    [Fact]
    [Trait("requirement", "I13")]
    [Trait("requirement", "I11")]
    public async Task Every_method_is_printed_in_each_language()
    {
        var f = new Fixture();
        var invoice = await f.ConfirmedAsync();
        var methods = typeof(PaymentMethods).GetFields().Where(static x => x.IsLiteral).Select(static x => (string)x.GetRawConstantValue()!).ToList();
        Assert.Equal(10, methods.Count);
        foreach (var language in new[] { "en", "cs" })
        {
            invoice.PrintLanguage = language;
            foreach (var method in methods)
            {
                invoice.PaymentMethod = method;
                Assert.NotEmpty(InvoicePrint.Render(invoice));
            }
        }
    }

    [Fact]
    [Trait("requirement", "K2")]
    public async Task The_confirmed_event_says_how_and_when_the_invoice_is_paid()
    {
        var f = new Fixture();
        var invoice = await f.Invoicing.CreateAsync(Draft(f, PaymentMethods.QrPayment, paid: true), CancellationToken.None);
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "A", LineTotal: 100m), CancellationToken.None);
        await f.Invoicing.ConfirmAsync(invoice, CancellationToken.None);

        var data = (InvoiceConfirmedData)f.Events.Published.Single(static e => e.Type == "invoicing.invoice.confirmed").Data;
        Assert.Equal((PaymentMethods.QrPayment, true, "CZK", 1m, 121m), (data.PaymentMethod, data.PaidAtConfirmation, data.AccountingCurrency, data.ConversionRate, data.AccountingGrandTotal));
        Assert.Equal((invoice.ConfirmedAt!.Value, TimeSpan.Zero), (data.ConfirmedAt, data.ConfirmedAt.Offset));
    }
}
