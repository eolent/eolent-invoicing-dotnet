using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.Api;

/// <summary>A row of the import of prices: the body of a new price, and the list that the address of an ordinary create names.</summary>
internal sealed record PriceRow(Guid? PriceListId, Guid? ProductId, string? Currency, decimal? UnitPrice);

/// <summary>
/// The import of products and of prices (hub spec/import.md, ADR 0041). The kernel does the work; this says what a row is, made by the ordinary use case of a create, so every rule of a create holds for
/// every row, also between two rows of one request. Units, customer groups and price lists are not imported: a row names them, and they exist before.
/// </summary>
internal static class CatalogImports
{
    private const string ReadPermission = "Invoicing.Catalog.Read";
    private const string ManagePermission = "Invoicing.Catalog.Manage";

    // A product is named by its SKU, unique in the tenant when given: a row without one has no key.
    private static readonly ImportAction<CatalogEndpoints.CreateProductBody> Products = new()
    {
        Module = InvoicingEndpoints.Module,
        Entity = "Product",
        CollectionPath = "/api/v1/products",
        OperationPrefix = "invoicingProducts",
        ImportPermission = "Invoicing.Products.Import",
        CreatePermission = ManagePermission,
        Validate = static request => CatalogService.CheckProductText(request.Name, request.Sku),
        Create = static async (services, request, cancellationToken)
            => (await services.GetRequiredService<CatalogService>().CreateProductAsync(request.Name, request.Sku, request.UnitId, cancellationToken).ConfigureAwait(false)).Id,
        Key = new()
        {
            Property = "sku",
            Of = static request => CatalogService.StoredSku(request.Sku),
            Find = static async (services, request, cancellationToken) => CatalogService.StoredSku(request.Sku) is { } sku
                ? await services.GetRequiredService<ICatalogStore>().FindProductBySkuAsync(sku, cancellationToken).ConfigureAwait(false)
                : null,
        },
        References =
        [
            new ImportReference { IdProperty = "unitId", Find = static (services, names, ct) => VisibleAsync(services, static (store, n, c) => store.FindUnitsByNamesAsync(n, c), names, ct) },
        ],
    };

    // A price is the one of its list, product and currency (PRD P3). A row whose price exists is skipped, also when it says another amount: an import changes nothing.
    private static readonly ImportAction<PriceRow> Prices = new()
    {
        Module = InvoicingEndpoints.Module,
        Entity = "ProductPrice",
        CollectionPath = "/api/v1/prices",
        OperationPrefix = "invoicingProductPrices",
        ImportPermission = "Invoicing.ProductPrices.Import",
        CreatePermission = ManagePermission,
        Validate = static request =>
        {
            if (request.PriceListId is null)
            {
                throw new EolentValidationException([ValidationItem.Required("/priceListId")]);
            }

            CatalogService.CheckPriceValues(request.UnitPrice, request.Currency);
        },
        Create = static async (services, request, cancellationToken)
            => (await services.GetRequiredService<CatalogService>().CreatePriceAsync(request.PriceListId!.Value, request.ProductId, request.Currency, request.UnitPrice, cancellationToken).ConfigureAwait(false)).Id,
        Key = new()
        {
            Property = "productId",
            Of = static request => PriceKey(request),
            Find = static async (services, request, cancellationToken) => PriceKey(request) is var (list, product, currency)
                ? await services.GetRequiredService<ICatalogStore>().FindPriceAsync(list, product, currency, cancellationToken).ConfigureAwait(false)
                : null,
        },

        // The list by its name, the product by its SKU.
        References =
        [
            new ImportReference { IdProperty = "priceListId", Find = static (services, names, ct) => VisibleAsync(services, static (store, n, c) => store.FindPriceListsByNamesAsync(n, c), names, ct) },
            new ImportReference { IdProperty = "productId", Find = static (services, skus, ct) => VisibleAsync(services, static (store, n, c) => store.FindProductsBySkusAsync(n, c), skus, ct) },
        ],
    };

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapImport(Products);
        endpoints.MapImport(Prices);
    }

    private static (Guid List, Guid Product, string Currency)? PriceKey(PriceRow request)
        => request is { PriceListId: { } list, ProductId: { } product } ? (list, product, string.IsNullOrWhiteSpace(request.Currency) ? ProductPrice.AnyCurrency : request.Currency) : null;

    // Only records the caller can see are matched (spec/import.md section 4): without the permission to read the catalog nothing is.
    private static async Task<IReadOnlyList<ImportMatch>> VisibleAsync(
        IServiceProvider services,
        Func<ICatalogStore, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<(string Name, Guid Id)>>> find,
        IReadOnlyList<string> names,
        CancellationToken cancellationToken)
    {
        if (services.GetRequiredService<ICallerAccessor>().Current is not { } caller
            || !await services.GetRequiredService<IPermissionChecker>().HasAsync(caller, ReadPermission, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var found = await find(services.GetRequiredService<ICatalogStore>(), names, cancellationToken).ConfigureAwait(false);
        return [.. found.Select(static m => new ImportMatch(m.Name, m.Id))];
    }
}
