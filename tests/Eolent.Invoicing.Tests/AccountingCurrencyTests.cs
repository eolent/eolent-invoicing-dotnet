using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;

namespace Eolent.Invoicing.Tests;

/// <summary>An invoice keeps the accounting currency its conversion rate was set for (PRD I1, K1).</summary>
public sealed class AccountingCurrencyTests
{
    private sealed class Open : IInvoicingMigrationGuard
    {
        public Task RequireAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static Patch PatchOf(string json) => Patch.Read(JsonDocument.Parse(json).RootElement, ["currency", "conversionRate", "accountingCurrency"], null, ["conversionRate"]);

    private static Task<Invoice> EuroDraftAsync(ServiceTests.Fixture f, string currency = "EUR")
        => f.Invoicing.CreateAsync(new CreateInvoice(f.Seller.Id, ServiceTests.Fixture.CustomerCompany, new DateOnly(2026, 11, 24), Currency: currency, ConversionRate: 25m), CancellationToken.None);

    private static Task<InvoiceLine> LineAsync(ServiceTests.Fixture f, Invoice invoice)
        => f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Work", LineTotal: 100m), CancellationToken.None);

    private static Task ChangeAccountingAsync(ServiceTests.Fixture f, string currency)
        => f.SellerService.UpdateAsync(f.Seller, PatchOf($$"""{ "accountingCurrency": "{{currency}}" }"""), CancellationToken.None);

    [Fact]
    [Trait("requirement", "K1")]
    public async Task A_change_of_the_sellers_accounting_currency_changes_no_issued_invoice()
    {
        var f = new ServiceTests.Fixture();
        var invoice = await f.ConfirmedAsync();
        await ChangeAccountingAsync(f, "EUR");
        Assert.Equal("CZK", (await f.Invoicing.GetAsync(invoice.Id, CancellationToken.None))!.AccountingCurrency);
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task Confirmed_invoices_without_an_accounting_currency_are_stamped_with_the_old_one_before_it_changes()
    {
        var f = new ServiceTests.Fixture();
        var old = await f.ConfirmedAsync();
        old.AccountingCurrency = null;
        var draft = await f.DraftAsync();
        draft.AccountingCurrency = null;
        await ChangeAccountingAsync(f, "EUR");
        Assert.Equal("CZK", old.AccountingCurrency);
        Assert.Null(draft.AccountingCurrency);
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task A_rate_set_for_another_accounting_currency_stops_the_confirmation_until_it_is_set_again()
    {
        var f = new ServiceTests.Fixture();
        var invoice = await EuroDraftAsync(f);
        await LineAsync(f, invoice);
        Assert.Equal("CZK", invoice.AccountingCurrency);
        await ChangeAccountingAsync(f, "USD");
        var refused = await Assert.ThrowsAsync<EolentValidationException>(() => f.Invoicing.ConfirmAsync(invoice, CancellationToken.None));
        var item = Assert.Single(refused.Items);
        Assert.Equal(("Invoicing.Invoice.ConversionRateRequired", "/conversionRate"), (item.Code, item.BodyPath));
        Assert.Equal(InvoiceStatuses.Draft, invoice.Status);
        Assert.Empty(f.Sequences.Rows);

        // The same value again is a rate set for the new accounting currency.
        await f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "conversionRate": 25 }"""), CancellationToken.None);
        Assert.Equal("USD", invoice.AccountingCurrency);
        await f.Invoicing.ConfirmAsync(invoice, CancellationToken.None);
        Assert.Equal("USD", (await f.Invoicing.GetAsync(invoice.Id, CancellationToken.None))!.AccountingCurrency);
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task A_draft_in_the_sellers_new_accounting_currency_is_confirmed_with_the_rate_one()
    {
        var f = new ServiceTests.Fixture();
        var invoice = await EuroDraftAsync(f);
        await LineAsync(f, invoice);
        await ChangeAccountingAsync(f, "EUR");
        await f.Invoicing.ConfirmAsync(invoice, CancellationToken.None);
        Assert.Equal((1m, "EUR", 121m), (invoice.ConversionRate, invoice.AccountingCurrency, invoice.GrandTotalAccounting));
        var confirmed = (InvoiceConfirmedData)f.Events.Published.Single(static e => e.Type == "invoicing.invoice.confirmed").Data;
        Assert.Equal((1m, "EUR"), (confirmed.ConversionRate, confirmed.AccountingCurrency));
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task A_change_of_the_currency_takes_the_sellers_accounting_currency_of_the_moment()
    {
        var f = new ServiceTests.Fixture();
        var invoice = await f.DraftAsync();
        await ChangeAccountingAsync(f, "EUR");
        await f.Invoicing.UpdateAsync(invoice, PatchOf("""{ "currency": "USD", "conversionRate": 0.9 }"""), CancellationToken.None);
        Assert.Equal("EUR", invoice.AccountingCurrency);
    }

    [Fact]
    [Trait("requirement", "I6")]
    public async Task A_copy_keeps_the_accounting_currency_only_on_the_same_tax_point_date()
    {
        var f = new ServiceTests.Fixture();
        var older = await EuroDraftAsync(f);
        older.TaxPointDate = new DateOnly(2026, 9, 30);
        var foreign = await f.Invoicing.DuplicateAsync(older, CancellationToken.None);
        Assert.Equal((25m, null), (foreign.ConversionRate, foreign.AccountingCurrency));
        await LineAsync(f, foreign);
        var refused = await Assert.ThrowsAsync<EolentValidationException>(() => f.Invoicing.ConfirmAsync(foreign, CancellationToken.None));
        Assert.Equal("Invoicing.Invoice.ConversionRateRequired", Assert.Single(refused.Items).Code);

        var current = await EuroDraftAsync(f);
        var same = await f.Invoicing.DuplicateAsync(current, CancellationToken.None);
        Assert.Equal((25m, "CZK"), (same.ConversionRate, same.AccountingCurrency));

        // The invoice currency is the seller's accounting currency now: the rate is one, whatever it was.
        await ChangeAccountingAsync(f, "EUR");
        var local = await f.Invoicing.DuplicateAsync(older, CancellationToken.None);
        Assert.Equal((1m, "EUR"), (local.ConversionRate, local.AccountingCurrency));
    }

    [Fact]
    [Trait("requirement", "I6")]
    public async Task A_copy_of_an_invoice_confirmed_before_it_kept_its_accounting_currency_takes_the_sellers()
    {
        var f = new ServiceTests.Fixture();
        var old = await EuroDraftAsync(f);
        await LineAsync(f, old);
        await f.Invoicing.ConfirmAsync(old, CancellationToken.None);
        old.AccountingCurrency = null;
        var copy = await f.Invoicing.DuplicateAsync(old, CancellationToken.None);
        Assert.Equal((25m, "CZK"), (copy.ConversionRate, copy.AccountingCurrency));
        await f.Invoicing.ConfirmAsync(copy, CancellationToken.None);

        // Nobody knows what the rate of a draft that old was set for: its copy asks for it.
        var draft = await EuroDraftAsync(f);
        draft.AccountingCurrency = null;
        Assert.Null((await f.Invoicing.DuplicateAsync(draft, CancellationToken.None)).AccountingCurrency);
    }

    [Fact]
    [Trait("requirement", "G1")]
    [Trait("requirement", "I1")]
    public async Task A_loaded_invoice_gets_the_accounting_currency_of_its_seller()
    {
        var f = new ServiceTests.Fixture();
        var migration = new MigrationService(f.Invoices, f.SellerStore, f.RateStore, f.Companies, new Open(), f.Unit, new ServiceTests.Ids(), new ServiceTests.Clock(), f.Copies);
        var id = await migration.ImportInvoiceAsync(
            new LegacyInvoice("erp:1", f.Seller.Id, ServiceTests.Fixture.CustomerCompany, "OLD1", "CZK", new DateOnly(2026, 10, 5), new DateOnly(2026, 9, 30), new DateOnly(2026, 10, 19), 14, 1m, false, "cs", 100m, 121m, 100m, 121m, [new LegacyLine(1, "Work", 1m, 100m, f.Standard.Id, 21m)], [new LegacyVatRow(21m, 100m, 21m, 100m, 21m)]),
            CancellationToken.None);
        Assert.Equal("CZK", f.Invoices.Rows.Single(r => r.Id == id).AccountingCurrency);
    }
}
