using System;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Load;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Invoicing.Load;

/// <summary>Registers, in a load program that has the Invoicing module, how its records are written.</summary>
public static class InvoicingLoadWriters
{
    /// <summary>
    /// The writers of <c>Invoicing.Seller</c>, <c>Invoicing.TaxRate</c>, <c>Invoicing.Unit</c>, <c>Invoicing.Product</c> and <c>Invoicing.Invoice</c> (credit notes are rows of the last one, with <c>documentType</c> <c>creditNote</c>). After a load the number series are raised
    /// above the numbers that were loaded. Call it after <c>AddEolent</c>, <c>AddEolentLoad</c> and <c>AddPartiesLoadWriters</c>, in a load program only.
    /// </summary>
    public static IServiceCollection AddInvoicingLoadWriters(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // No permissions are set up in a load program: the migration side answers to the load, and to nothing else.
        services.Replace(ServiceDescriptor.Scoped<IInvoicingMigrationGuard, LoadMigrationGuard>());
        services.AddScoped<InvoicingLoading>();
        services.AddEolentLoadWriter(new LoadWriter<LoadSeller>
        {
            Module = "invoicing",
            Entity = "Seller",
            RecordType = typeof(Seller),
            MayMark = InvoicingLoading.SellerMarks,
            // What a plan says of the values that a run refuses, with the code the run gives: compared as they are stored.
            Unique = [new LoadUniqueRule([nameof(LoadSeller.CompanyId)], "Invoicing.Seller.AlreadyRegistered")],
            Create = static (s, request, record, ct) => Loading(s).CreateSellerAsync(request, record.LegacyId, record.Mark, ct),
            Rebuild = static (s, ct) => Loading(s).RaiseSeriesAsync(ct),
        });
        services.AddEolentLoadWriter(new LoadWriter<LoadTaxRate>
        {
            Module = "invoicing",
            Entity = "TaxRate",
            RecordType = typeof(TaxRate),
            Unique = [Stored(nameof(LoadTaxRate.Name), "Invoicing.TaxRate.NameExists")],
            Create = static (s, request, record, ct) => Loading(s).CreateTaxRateAsync(request, record.LegacyId, ct),
        });
        services.AddEolentLoadWriter(new LoadWriter<LoadUnit>
        {
            Module = "invoicing",
            Entity = "Unit",
            RecordType = typeof(Unit),
            Unique = [Stored(nameof(LoadUnit.Name), "Invoicing.Unit.NameExists")],
            Create = static (s, request, record, ct) => Loading(s).CreateUnitAsync(request, record.LegacyId, ct),
        });
        services.AddEolentLoadWriter(new LoadWriter<LoadProduct>
        {
            Module = "invoicing",
            Entity = "Product",
            RecordType = typeof(Product),
            MayMark = InvoicingLoading.ProductMarks,
            Unique = [Stored(nameof(LoadProduct.Sku), "Invoicing.Product.SkuExists")],
            Create = static (s, request, record, ct) => Loading(s).CreateProductAsync(request, record.LegacyId, record.Mark, ct),
        });
        services.AddEolentLoadWriter(new LoadWriter<LoadInvoice>
        {
            Module = "invoicing",
            Entity = "Invoice",
            RecordType = typeof(Invoice),
            MayMark = InvoicingLoading.InvoiceMarks,
            // How `load check` reads back what the invoice holds in its copy of the parties and in other tables.
            Stored = InvoiceLoadCheckReaders.Stored(),
            Parts = InvoiceLoadCheckReaders.Parts(),
            Unique = [new LoadUniqueRule([nameof(LoadInvoice.SellerId), nameof(LoadInvoice.DocumentNumber)], "Invoicing.Legacy.NumberExists")],
            // An issued document of a customer erased since is loaded as one issued before the erasure exists (spec/load.md section 9.3).
            ResolvesErased = ["customerCompanyId"],
            Create = static (s, request, record, ct) =>
            {
                if (record.RefersToErased("customerCompanyId"))
                {
                    record.Mark("Invoicing.Legacy.CustomerErased", "customerCompanyId");
                }

                return Loading(s).CreateDocumentAsync(request, record.LegacyId, record.Loads("Payments.Payment"), record.Mark, ct);
            },
            Rebuild = static (s, ct) => Loading(s).RaiseSeriesAsync(ct),
        });
        return services;
    }

    // The load stores these texts without the spaces at their ends.
    private static LoadUniqueRule Stored(string field, string code) => new([field], code) { Compare = static value => value.Trim() };

    private static InvoicingLoading Loading(IServiceProvider services) => services.GetRequiredService<InvoicingLoading>();
}
