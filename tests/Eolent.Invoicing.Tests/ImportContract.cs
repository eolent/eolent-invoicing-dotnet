using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.Tests;

/// <summary>The import of products and prices (hub spec/import.md) over HTTP, on each database.</summary>
public abstract class ImportContract
{
    private const string Products = "/api/v1/products/actions/import";
    private const string Prices = "/api/v1/prices/actions/import";

    /// <summary>The provider of a new, empty database.</summary>
    protected abstract Action<DbContextOptionsBuilder> Database();

    [Fact]
    [Trait("requirement", "IM1")]
    [Trait("requirement", "P1")]
    public async Task A_check_of_products_writes_nothing_and_an_existing_SKU_is_skipped()
    {
        await using var host = new InvoicingHost(Database());
        await CreateAsync(host, "/api/v1/units", new { name = "Hour" });
        var rows = new object[]
        {
            new { name = "Consulting", sku = " CONS ", unit = "hour" },
            new { name = "Travel", unit = "HOUR" },
        };

        var check = await ImportAsync(host, InvoicingHost.Admin, Products, true, rows);

        Assert.Equal((2, 0, 0), (Int(check, "wouldCreate"), Int(check, "skipped"), check.GetProperty("errors").GetArrayLength()));
        Assert.Equal((0, 0), (await CountAsync<Product>(host), await OutboxCountAsync(host)));
        Assert.Empty(host.RecordedImports);

        Assert.Equal(2, Int(await ImportAsync(host, InvoicingHost.Admin, Products, false, rows), "created"));
        var again = await ImportAsync(host, InvoicingHost.Admin, Products, false, rows);
        Assert.Equal((1, 1), (Int(again, "created"), Int(again, "skipped")));
        Assert.Equal(3, await CountAsync<Product>(host));
        Assert.Equal([("Product", 2), ("Product", 1)], host.RecordedImports);
    }

    [Fact]
    [Trait("requirement", "IM1")]
    [Trait("requirement", "P1")]
    [Trait("requirement", "U1")]
    public async Task A_wrong_row_of_products_is_reported_with_its_column_and_nothing_is_created()
    {
        await using var host = new InvoicingHost(Database());
        await CreateAsync(host, "/api/v1/units", new { name = "Piece" });

        foreach (var dryRun in new[] { true, false })
        {
            var answer = await ImportAsync(host, InvoicingHost.Admin, Products, dryRun,
                new { name = "Right", sku = "A", unit = "Piece" },
                new { name = "", sku = "B", unit = "Piece" },
                new { name = "No unit", sku = "C" },
                new { name = "Unknown unit", sku = "D", unit = "Litre" },
                new { name = "Twice", sku = "E", unit = "Piece" },
                new { name = "Twice again", sku = "E", unit = "Piece" },
                new { name = "Extra", unit = "Piece", price = 5 });

            Assert.Equal(
                [
                    (2, "name", "Eolent.Validation.Invalid"),
                    (3, "unitId", "Invoicing.Product.UnitNotActive"),
                    (4, "unit", "Eolent.Validation.UnknownValue"),
                    (5, "sku", "Eolent.Validation.Duplicate"),
                    (6, "sku", "Eolent.Validation.Duplicate"),
                    (7, "price", "Eolent.Validation.UnknownValue"),
                ],
                Errors(answer));
            Assert.Equal(0, await CountAsync<Product>(host));
        }
    }

    [Fact]
    [Trait("requirement", "IM1")]
    [Trait("requirement", "P3")]
    public async Task Prices_name_their_list_and_product_and_an_existing_price_is_skipped_and_not_changed()
    {
        await using var host = new InvoicingHost(Database());
        await SeedPricesAsync(host);
        var rows = new object[]
        {
            new { priceList = "wholesale 2027", product = "cons", currency = "CZK", unitPrice = 1500 },
            new { priceList = "Wholesale 2027", product = "CONS", unitPrice = 60.5 },
        };

        var check = await ImportAsync(host, InvoicingHost.Admin, Prices, true, rows);
        Assert.Equal((2, 0), (Int(check, "wouldCreate"), Int(check, "skipped")));
        Assert.Equal((0, 0), (await CountAsync<ProductPrice>(host), await OutboxCountAsync(host)));

        Assert.Equal(2, Int(await ImportAsync(host, InvoicingHost.Admin, Prices, false, rows), "created"));
        var again = await ImportAsync(host, InvoicingHost.Admin, Prices, false, new { priceList = "Wholesale 2027", product = "CONS", currency = "CZK", unitPrice = 9999 });
        Assert.Equal((0, 1), (Int(again, "created"), Int(again, "skipped")));

        using var scope = host.Services.CreateScope();
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        var amounts = await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<ProductPrice>().Select(static p => p.UnitPrice).ToListAsync();
        Assert.Equal([60.5m, 1500m], amounts.Order());
    }

    [Fact]
    [Trait("requirement", "IM1")]
    [Trait("requirement", "P3")]
    public async Task A_wrong_row_of_prices_is_reported_also_between_two_rows_of_one_request()
    {
        await using var host = new InvoicingHost(Database());
        var group = await SeedPricesAsync(host);
        await CreateAsync(host, "/api/v1/price-lists", new { name = "Doubled", customerGroupId = group });
        await CreateAsync(host, "/api/v1/price-lists", new { name = "Doubled", customerGroupId = group });

        var answer = await ImportAsync(host, InvoicingHost.Admin, Prices, false,
            new { product = "CONS", unitPrice = 1 },
            new { priceList = "Wholesale 2027", unitPrice = 1 },
            new { priceList = "Wholesale 2027", product = "CONS", currency = "czk", unitPrice = 1 },
            new { priceList = "Wholesale 2027", product = "CONS", unitPrice = -1 },
            new { priceList = "Doubled", product = "CONS", unitPrice = 1 },
            new { priceList = "Wholesale 2027", product = "nothing", unitPrice = 1 },
            new { priceList = "Wholesale 2027", product = "CONS", currency = "EUR", unitPrice = 1 },
            new { priceList = "Wholesale 2027", product = "cons", currency = "EUR", unitPrice = 2 });

        Assert.Equal(
            [
                (1, "priceListId", "Eolent.Validation.Required"),
                (2, "productId", "Invoicing.Price.ProductNotFound"),
                (3, "currency", "Eolent.Validation.Invalid"),
                (4, "unitPrice", "Eolent.Validation.Invalid"),
                (5, "priceList", "Eolent.Validation.Ambiguous"),
                (6, "product", "Eolent.Validation.UnknownValue"),
                (7, "productId", "Eolent.Validation.Duplicate"),
                (8, "productId", "Eolent.Validation.Duplicate"),
            ],
            Errors(answer));
        Assert.Equal(0, await CountAsync<ProductPrice>(host));
    }

    [Fact]
    [Trait("requirement", "IM1")]
    [Trait("requirement", "X3")]
    public async Task An_import_needs_its_permission_and_names_nothing_to_a_caller_who_cannot_read_the_catalog()
    {
        await using var host = new InvoicingHost(Database());
        await SeedPricesAsync(host);

        foreach (var subject in new[] { InvoicingHost.CatalogClerk, InvoicingHost.Reader })
        {
            foreach (var path in new[] { Products, Prices })
            {
                var response = await host.Client(subject).PostAsync(path, InvoicingHost.Json(new { dryRun = true, rows = new object[] { new { name = "A" } } }));
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            }
        }

        var hidden = await ImportAsync(host, InvoicingHost.BlindImporter, Products, true, new { name = "A", unit = "Hour" });
        Assert.Equal([(1, "unit", "Eolent.Validation.UnknownValue")], Errors(hidden));
    }

    // A unit, a product with the SKU CONS, a customer group and its price list; the group's id.
    private static async Task<Guid> SeedPricesAsync(InvoicingHost host)
    {
        var unit = await CreateAsync(host, "/api/v1/units", new { name = "Hour" });
        await CreateAsync(host, "/api/v1/products", new { name = "Consulting", sku = "CONS", unitId = unit });
        var group = await CreateAsync(host, "/api/v1/customer-groups", new { name = "Wholesale" });
        await CreateAsync(host, "/api/v1/price-lists", new { name = "Wholesale 2027", customerGroupId = group });
        return group;
    }

    private static async Task<Guid> CreateAsync(InvoicingHost host, string path, object body)
    {
        var response = await host.Client(InvoicingHost.Admin).PostAsync(path, InvoicingHost.Json(body));
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await InvoicingHost.ReadAsync(response)).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> ImportAsync(InvoicingHost host, Guid subject, string path, bool dryRun, params object[] rows)
    {
        var response = await host.Client(subject).PostAsync(path, InvoicingHost.Json(new { dryRun, rows }));
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await InvoicingHost.ReadAsync(response);
    }

    private static int Int(JsonElement answer, string name) => answer.GetProperty(name).GetInt32();

    private static List<(int Row, string? Field, string Code)> Errors(JsonElement answer)
        => [.. answer.GetProperty("errors").EnumerateArray().Select(static e => (e.GetProperty("row").GetInt32(), e.TryGetProperty("field", out var field) ? field.GetString() : null, e.GetProperty("code").GetString()!))];

    private static async Task<int> CountAsync<T>(InvoicingHost host)
        where T : class
    {
        using var scope = host.Services.CreateScope();
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        return await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<T>().CountAsync();
    }

    private static async Task<int> OutboxCountAsync(InvoicingHost host)
    {
        using var scope = host.Services.CreateScope();
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        // Without the entries of the audit log, which the audit module (the files of the PDF package need it) sends the same way.
        return await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Outbox.CountAsync(static m => m.Type != "audit.entry.recorded");
    }
}
