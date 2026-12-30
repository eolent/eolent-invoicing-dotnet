using System;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Invoicing.Api;

/// <summary>
/// The Invoicing module: sales invoices, sellers with their number series, tax rates. Add it with <c>builder.AddModule(new InvoicingModule())</c> after the Parties module; it registers its own
/// model (<c>IModuleModel</c>), which the application's context takes from the container. Map the operations with <c>endpoints.MapEolentInvoicing()</c> and call <c>AddEolentListQueries()</c> for their cursors.
/// </summary>
public sealed class InvoicingModule : EolentModule
{
    /// <summary>Whether another module may set the payment state of invoices (PRD K3). Off unless the host turns it on, for the payments module.</summary>
    public bool AcceptsPaymentState { get; init; }

    /// <summary>Whether another module may create draft invoices for its own records (PRD O1). Off unless the host turns it on.</summary>
    public bool AcceptsSourcedInvoices { get; init; }

    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, InvoicingModel>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<IInvoiceStore, EfInvoiceStore>();
        services.TryAddScoped<IPrintLinkStore, EfPrintLinkStore>();
        services.TryAddScoped<PrintLinkService>();
        services.TryAddScoped<ISellerStore, EfSellerStore>();
        services.TryAddScoped<ITaxRateStore, EfTaxRateStore>();
        services.TryAddSingleton<IPrintLanguages, PrintLanguages>();
        services.TryAddScoped<DocumentCopies>();
        services.TryAddScoped<IIssuedFileStore, EfIssuedFileStore>();
        services.TryAddScoped<IssuedFiles>();
        services.TryAddScoped<IssuedDocumentService>();
        services.TryAddScoped<InvoiceService>();
        services.TryAddScoped<CreditNoteService>();
        services.TryAddScoped<SellerService>();
        services.TryAddScoped<TaxRateService>();
        services.TryAddScoped<ICatalogStore, EfCatalogStore>();
        services.TryAddScoped<CatalogService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventSubscriber, ErasedCompanySubscriber>());
        services.TryAddScoped<IInvoiceSendStore, EfInvoiceSendStore>();
        services.TryAddScoped<InvoiceSendService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventSubscriber, MailOutcomeSubscriber>());
        services.TryAddScoped<IInvoicingMigrationGuard, CallerMigrationGuard>();
        services.TryAddScoped<MigrationService>();

        // Other modules use this one only through its Contracts project (ADR 0009).
        services.TryAddScoped<IInvoiceLookup>(static provider => provider.GetRequiredService<InvoiceService>());
        services.TryAddSingleton(new PaymentStateGrant(AcceptsPaymentState));
        services.TryAddScoped<IInvoicePaymentState, InvoicePaymentStateWriter>();
        services.TryAddSingleton(new SourcedInvoiceGrant(AcceptsSourcedInvoices));
        services.TryAddScoped<ISourcedInvoices, SourcedInvoiceService>();
        services.TryAddScoped<ICreditNoteLookup>(static provider => provider.GetRequiredService<CreditNoteService>());
        services.TryAddScoped<ISellerLookup>(static provider => provider.GetRequiredService<SellerService>());
        services.TryAddScoped<IInvoicingMigration>(static provider => provider.GetRequiredService<MigrationService>());
    }
}
