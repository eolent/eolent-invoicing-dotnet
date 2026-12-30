using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Parties.Contracts;

namespace Eolent.Invoicing.Tests;

/// <summary>Prices are resolved again when a draft changes or is copied, and confirming checks them and the tax rates (PRD P4, I3, I6); the seller's company must be active (S1).</summary>
public sealed class RepricingTests
{
    private static readonly Guid Other = Guid.Parse("a4444444-0000-4000-8000-000000000004");

    private sealed class Shop(ServiceTests.Fixture f, Guid product, Guid wholesale, Guid retail)
    {
        public ServiceTests.Fixture F => f;

        public Guid Product => product;

        public Guid Wholesale => wholesale;

        public Guid Retail => retail;

        public async Task<(Invoice Invoice, InvoiceLine Line)> DraftAsync()
        {
            var invoice = await f.DraftAsync();
            var line = await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Widgets", 2m, 3m, ProductId: product), CancellationToken.None);
            return (invoice, line);
        }
    }

    // The customer is in the wholesale group (10 CZK this year), the other customer in the retail group (15 CZK).
    private static async Task<Shop> ShopAsync()
    {
        var f = new ServiceTests.Fixture();
        f.Companies.Rows[Other] = f.Companies.Rows[ServiceTests.Fixture.CustomerCompany] with { Id = Other };
        var unit = await f.Catalog.CreateUnitAsync("pcs", CancellationToken.None);
        var product = await f.Catalog.CreateProductAsync("Widget", null, unit.Id, CancellationToken.None);
        var wholesale = await f.Catalog.CreateGroupAsync("Wholesale", CancellationToken.None);
        var retail = await f.Catalog.CreateGroupAsync("Retail", CancellationToken.None);
        var list = await f.Catalog.CreatePriceListAsync("2026", wholesale.Id, null, new DateOnly(2026, 12, 31), CancellationToken.None);
        await f.Catalog.CreatePriceAsync(list.Id, product.Id, "CZK", 10m, CancellationToken.None);
        var shop = await f.Catalog.CreatePriceListAsync("Shop", retail.Id, null, null, CancellationToken.None);
        await f.Catalog.CreatePriceAsync(shop.Id, product.Id, "CZK", 15m, CancellationToken.None);
        await f.Catalog.SetSettingsAsync(ServiceTests.Fixture.CustomerCompany, wholesale.Id, null, CancellationToken.None);
        await f.Catalog.SetSettingsAsync(Other, retail.Id, null, CancellationToken.None);
        return new Shop(f, product.Id, wholesale.Id, retail.Id);
    }

    private static async Task<Guid> PriceListAsync(Shop shop, string name, string currency, decimal price, DateOnly from)
    {
        var list = await shop.F.Catalog.CreatePriceListAsync(name, shop.Wholesale, from, null, CancellationToken.None);
        await shop.F.Catalog.CreatePriceAsync(list.Id, shop.Product, currency, price, CancellationToken.None);
        return list.Id;
    }

    private static Patch PatchOf(string json) => Patch.Read(JsonDocument.Parse(json).RootElement, ["customerCompanyId", "currency", "taxPointDate", "conversionRate", "note"], null, ["conversionRate"]);

    private static async Task<(string Code, string? Pointer)> RefusedAsync(Func<Task> action)
    {
        var item = Assert.Single((await Assert.ThrowsAsync<EolentValidationException>(action)).Items);
        return (item.Code, item.BodyPath);
    }

    [Fact]
    [Trait("requirement", "P4")]
    public async Task A_change_of_the_customer_the_currency_or_the_tax_point_date_takes_the_prices_again()
    {
        var shop = await ShopAsync();
        var (invoice, line) = await shop.DraftAsync();
        Assert.Equal((10m, 20m), (line.UnitPrice, line.LineTotal));
        await shop.F.Invoicing.UpdateAsync(invoice, PatchOf($$"""{ "customerCompanyId": "{{Other}}" }"""), CancellationToken.None);
        Assert.Equal((15m, 30m), (line.UnitPrice, line.LineTotal));
        await shop.F.Invoicing.UpdateAsync(invoice, PatchOf($$"""{ "customerCompanyId": "{{ServiceTests.Fixture.CustomerCompany}}" }"""), CancellationToken.None);
        await PriceListAsync(shop, "November", "CZK", 12m, new DateOnly(2026, 11, 1));
        await shop.F.Invoicing.UpdateAsync(invoice, PatchOf("""{ "taxPointDate": "2026-11-10" }"""), CancellationToken.None);
        Assert.Equal((12m, 24m), (line.UnitPrice, line.LineTotal));
        await PriceListAsync(shop, "Euro", "EUR", 0.5m, new DateOnly(2026, 1, 1));
        await shop.F.Invoicing.UpdateAsync(invoice, PatchOf("""{ "currency": "EUR", "conversionRate": 25 }"""), CancellationToken.None);
        Assert.Equal((0.5m, 1m), (line.UnitPrice, line.LineTotal));

        // No price any more (the lists ended): the line keeps its price as a typed one.
        await shop.F.Invoicing.UpdateAsync(invoice, PatchOf($$"""{ "customerCompanyId": "{{Other}}" }"""), CancellationToken.None);
        Assert.Equal((0.5m, 1m), (line.UnitPrice, line.LineTotal));
    }

    [Fact]
    [Trait("requirement", "P4")]
    public async Task A_change_of_the_currency_is_refused_while_a_line_has_a_list_price_without_one_in_the_new_currency()
    {
        var shop = await ShopAsync();
        var (invoice, line) = await shop.DraftAsync();
        var item = await RefusedAsync(() => shop.F.Invoicing.UpdateAsync(invoice, PatchOf("""{ "currency": "EUR", "conversionRate": 25, "note": "x" }"""), CancellationToken.None));
        Assert.Equal(("Invoicing.Line.PriceRequired", "/currency"), item);
        Assert.Equal(("CZK", 1m, null, 10m, 20m), (invoice.Currency, invoice.ConversionRate, invoice.Note, line.UnitPrice, line.LineTotal));
    }

    [Fact]
    [Trait("requirement", "I6")]
    public async Task A_copy_takes_the_prices_again_on_its_own_tax_point_date()
    {
        var shop = await ShopAsync();
        var (invoice, _) = await shop.DraftAsync();
        await PriceListAsync(shop, "October", "CZK", 11m, new DateOnly(2026, 10, 31));
        invoice.TaxPointDate = new DateOnly(2026, 9, 30);
        var copy = await shop.F.Invoicing.DuplicateAsync(invoice, CancellationToken.None);
        Assert.Equal((11m, 22m), (copy.Lines[0].UnitPrice, copy.Lines[0].LineTotal));
        Assert.Equal((10m, 20m), (invoice.Lines[0].UnitPrice, invoice.Lines[0].LineTotal));
    }

    [Fact]
    [Trait("requirement", "P4")]
    public async Task A_line_with_another_price_than_the_one_that_applies_is_not_confirmed()
    {
        var shop = await ShopAsync();
        var (invoice, line) = await shop.DraftAsync();
        await PriceListAsync(shop, "October", "CZK", 11m, new DateOnly(2026, 10, 1));
        var item = await RefusedAsync(() => shop.F.Invoicing.ConfirmAsync(invoice, CancellationToken.None));
        Assert.Equal(("Invoicing.Line.PriceChanged", "/lines"), item);
        Assert.Equal((InvoiceStatuses.Draft, 10m), (invoice.Status, line.UnitPrice));
        Assert.Empty(invoice.VatRows);
        Assert.Empty(shop.F.Sequences.Rows);
    }

    [Fact]
    [Trait("requirement", "I3")]
    public async Task A_tax_rate_that_is_not_valid_on_the_tax_point_date_stops_the_confirmation_and_a_deactivated_one_does_not()
    {
        var f = new ServiceTests.Fixture();
        var invoice = await f.DraftAsync();
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "A", LineTotal: 10m), CancellationToken.None);
        f.Standard.ValidTo = new DateOnly(2026, 6, 30);
        var item = await RefusedAsync(() => f.Invoicing.ConfirmAsync(invoice, CancellationToken.None));
        Assert.Equal(("Invoicing.Line.TaxRateNotValid", "/lines"), item);
        Assert.Empty(f.Sequences.Rows);
        f.Standard.ValidTo = null;
        await f.RateService.DeactivateAsync(f.Standard, CancellationToken.None);
        await f.Invoicing.ConfirmAsync(invoice, CancellationToken.None);
        Assert.Equal(InvoiceStatuses.Confirmed, invoice.Status);
    }

    [Theory]
    [InlineData("deactivated", false)]
    [InlineData("active", true)]
    [Trait("requirement", "S1")]
    public async Task No_invoice_is_created_copied_or_confirmed_for_a_seller_whose_company_is_not_active(string status, bool erased)
    {
        var f = new ServiceTests.Fixture();
        var invoice = await f.DraftAsync();
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "A", LineTotal: 10m), CancellationToken.None);
        CompanyInfo company = f.Companies.Rows[ServiceTests.Fixture.SellerCompany];
        f.Companies.Rows[ServiceTests.Fixture.SellerCompany] = company with { Status = status, IsErased = erased };
        var expected = ("Invoicing.Invoice.SellerNotActive", (string?)"/sellerId");
        Assert.Equal(expected, await RefusedAsync(() => f.DraftAsync()));
        Assert.Equal(expected, await RefusedAsync(() => f.Invoicing.DuplicateAsync(invoice, CancellationToken.None)));
        Assert.Equal(expected, await RefusedAsync(() => f.Invoicing.ConfirmAsync(invoice, CancellationToken.None)));
        Assert.Single(f.Invoices.Rows);
    }
}
