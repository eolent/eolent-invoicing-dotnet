using System.IO;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Parties.Api;
using Eolent.Parties.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.DataContract;

/// <summary>
/// What the database does for Invoicing, run on each real provider: the number of a confirmation comes from the platform's sequence inside the transaction (so concurrent confirmations get distinct, gap-free numbers,
/// and a year restarts the counter), the unique number per seller, the shape of a draft and of a confirmed invoice, the keys with the tenant in them, the one default account and the one active series.
/// </summary>
public abstract partial class InvoicingDataContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid SellerCompany = Guid.Parse("a1111111-0000-4000-8000-000000000001");
    private static readonly Guid CustomerCompany = Guid.Parse("a2222222-0000-4000-8000-000000000002");

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class MailContext(DbContextOptions<MailContext> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class Companies : ICompanyLookup
    {
        public Task<CompanyInfo?> GetAsync(Guid id, CancellationToken cancellationToken)
            => Task.FromResult<CompanyInfo?>(new CompanyInfo(id, id == SellerCompany ? "Seller Ltd" : "Customer Ltd", "legalEntity", "12345678", "CZ12345678", "CZ", "info@example.test", "cs", "active", false, null, []));

        public Task<IReadOnlyList<CompanyInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CompanyInfo>>([]);

        public Task<IReadOnlyList<CompanyInfo>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CompanyInfo>>([]);
    }

    private sealed class OpenGuard : IInvoicingMigrationGuard
    {
        public Task RequireAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ActiveTenants : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(new(id, "t", TenantStatus.Active));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private static string FilesFolder(string database)
        => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "eolent-invoicing-files", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(database)))[..16])).FullName;

    private ServiceProvider Host(string database, IInterceptor? interceptor = null, Action<IServiceCollection>? more = null, bool mail = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IInvoicingMigrationGuard, OpenGuard>();
        services.AddSingleton<ICompanyLookup, Companies>();
        services.AddSingleton<ITenantDirectory, ActiveTenants>();
        services.AddEolent(modules =>
        {
            modules.AddModule(new PartiesModule()).AddModule(new InvoicingModule { AcceptsPaymentState = true, AcceptsSourcedInvoices = true });
            if (mail)
            {
                modules.AddModule(new Eolent.Mail.Api.MailModule());
                // The hosts that make PDFs store them (PRD IS3).
                modules.AddModule(new Eolent.Files.Api.FilesModule(new Eolent.Files.Application.FilesOptions { Folder = FilesFolder(database) }));
                modules.AddModule(new Eolent.Audit.Api.AuditModule());
            }
        });
        services.AddEolentTenancy();
        void Configure(IServiceProvider provider, DbContextOptionsBuilder options)
        {
            UseProvider(options, database);
            if (interceptor is not null)
            {
                options.AddInterceptors(interceptor);
            }
        }

        // EF keeps one model per context type, so the hosts with the mail module have a type of their own.
        if (mail)
        {
            services.AddEolentData<MailContext>(Configure);
        }
        else
        {
            services.AddEolentData<Context>(Configure);
        }

        more?.Invoke(services);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<(Guid Seller, Guid Rate)> SetUpAsync(ServiceProvider host, string format = "{yyyy}{counter:0000}", long first = 1)
    {
        await using var scope = host.CreateAsyncScope();
        var seller = await scope.ServiceProvider.GetRequiredService<SellerService>().CreateAsync(new CreateSeller(SellerCompany, "CZK", null, 14), CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<SellerService>().AddSeriesAsync(seller, new CreateSeries(format, first), CancellationToken.None);
        var rate = await scope.ServiceProvider.GetRequiredService<TaxRateService>().CreateAsync(new CreateTaxRate("Standard", 21m), CancellationToken.None);
        return (seller.Id, rate.Id);
    }

    private static async Task<(Guid Id, string Number)> ConfirmOneAsync(ServiceProvider host, Guid seller, Guid rate, DateOnly issue, decimal total = 100m)
    {
        await using var scope = host.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
        var draft = await service.CreateAsync(new CreateInvoice(seller, CustomerCompany, issue), CancellationToken.None);
        await service.AddLineAsync(draft, new CreateLine(rate, "Work", LineTotal: total), CancellationToken.None);
        await service.ConfirmAsync(draft, CancellationToken.None);
        return (draft.Id, draft.DocumentNumber!);
    }

    [Fact]
    [Trait("requirement", "N2")]
    public async Task Confirmations_at_the_same_time_get_distinct_numbers_without_a_gap()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var inner = AmbientTenantContext.Use(TenantA);
            return await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24));
        }));
        Assert.Equal(Enumerable.Range(1, 8).Select(static n => "2026" + n.ToString("D4", System.Globalization.CultureInfo.InvariantCulture)), results.Select(static r => r.Number).Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task A_change_of_the_accounting_currency_stamps_the_older_confirmed_invoices_with_the_old_one()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var id = (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24))).Id;
        await using (var scope = host.CreateAsyncScope())
        {
            // A row from before the column existed.
            await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<Invoice>().Where(i => i.Id == id)
                .ExecuteUpdateAsync(static s => s.SetProperty(static i => i.AccountingCurrency, static _ => null));
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var sellers = scope.ServiceProvider.GetRequiredService<SellerService>();
            var patch = Patch.Read(System.Text.Json.JsonDocument.Parse("""{ "accountingCurrency": "EUR" }""").RootElement, ["accountingCurrency"]);
            await sellers.UpdateAsync(await sellers.GetRequiredAsync(seller, CancellationToken.None), patch, CancellationToken.None);
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
            Assert.Equal("CZK", (await service.GetRequiredAsync(id, CancellationToken.None)).AccountingCurrency);
            Assert.Equal("CZK", (await service.GetAsync(id, CancellationToken.None))!.AccountingCurrency);
        }
    }

    [Fact]
    [Trait("requirement", "I12c")]
    public async Task Of_many_requests_for_one_print_link_at_once_exactly_one_consumes_it_and_none_needs_a_tenant()
    {
        using var host = Host(Guid.NewGuid().ToString());
        string token;
        Guid invoiceId;
        using (AmbientTenantContext.Use(TenantA))
        {
            var (seller, rate) = await SetUpAsync(host);
            invoiceId = (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24))).Id;
            await using var scope = host.CreateAsyncScope();
            var invoice = await scope.ServiceProvider.GetRequiredService<InvoiceService>().GetRequiredAsync(invoiceId, CancellationToken.None);
            token = (await scope.ServiceProvider.GetRequiredService<PrintLinkService>().CreateAsync(invoice, CancellationToken.None)).Token;
        }

        // The requests of a browser tab have no tenant at all.
        var opened = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var none = AmbientTenantContext.Use(null);
            await using var scope = host.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<PrintLinkService>().OpenAsync(token, CancellationToken.None);
        }));

        var winner = Assert.Single(opened, static i => i is not null);
        Assert.Equal(invoiceId, winner!.Id);
        Assert.NotEmpty(winner.Lines);
    }

    [Fact]
    [Trait("requirement", "K2")]
    public async Task The_confirmed_event_is_saved_with_the_invoice_and_carries_its_document_number()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var confirmed = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24));

        await using var scope = host.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<Context>().Outbox.AsNoTracking().Where(r => r.Type == "invoicing.invoice.confirmed").ToListAsync();
        var row = Assert.Single(rows);
        var data = Eolent.Kernel.Events.EventEnvelope.FromJson(row.Json).Data;
        Assert.Equal((confirmed.Number, confirmed.Id.ToString(), TenantA), (data.GetProperty("documentNumber").GetString(), data.GetProperty("invoiceId").GetString(), row.TenantId));

        // The names a subscriber reads (PRD K2).
        Assert.Equal(("CZK", 1m, 121m, "bankTransfer", false), (data.GetProperty("accountingCurrency").GetString(), data.GetProperty("conversionRate").GetDecimal(),
            data.GetProperty("accountingGrandTotal").GetDecimal(), data.GetProperty("paymentMethod").GetString(), data.GetProperty("paidAtConfirmation").GetBoolean()));
        Assert.Equal(TimeSpan.Zero, data.GetProperty("confirmedAt").GetDateTimeOffset().Offset);
    }

    [Theory]
    [Trait("requirement", "N1")]
    [InlineData("{yyyy}{counter:0000}", 1001L, "20261001", "20261002")]
    [InlineData("INV-{yyyy}-{counter:0000}", 1L, "INV-2026-0001", "INV-2026-0002")]
    [InlineData("{yyyy}{counter:0000}", 1L, "20260001", "20260002")]
    public async Task A_series_gives_the_numbers_of_its_own_format_from_its_first_counter(string format, long first, string expectedFirst, string expectedSecond)
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host, format, first);
        Assert.Equal(expectedFirst, (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24))).Number);
        Assert.Equal(expectedSecond, (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 25))).Number);
    }

    [Fact]
    [Trait("requirement", "N1")]
    public async Task A_new_year_restarts_the_counter_and_a_series_without_a_year_goes_on()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host, "{yyyy}-{counter:000}", 5);
        Assert.Equal("2026-005", (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 12, 31))).Number);
        Assert.Equal("2026-006", (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 12, 31))).Number);
        Assert.Equal("2027-005", (await ConfirmOneAsync(host, seller, rate, new DateOnly(2027, 1, 1))).Number);
        await using (var scope = host.CreateAsyncScope())
        {
            var sellers = scope.ServiceProvider.GetRequiredService<SellerService>();
            await sellers.AddSeriesAsync(await sellers.GetRequiredAsync(seller, CancellationToken.None), new CreateSeries("INV{counter:0000}", 100), CancellationToken.None);
        }

        Assert.Equal("INV0100", (await ConfirmOneAsync(host, seller, rate, new DateOnly(2027, 2, 1))).Number);
        Assert.Equal("INV0101", (await ConfirmOneAsync(host, seller, rate, new DateOnly(2028, 2, 1))).Number);
    }

    [Fact]
    [Trait("requirement", "I3")]
    public async Task A_confirmed_invoice_is_stored_and_read_back_with_its_totals_VAT_rows_and_snapshot()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var confirmed = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24), 1234.56m);
        await using var scope = host.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
        var invoice = await service.GetRequiredAsync(confirmed.Id, CancellationToken.None);
        Assert.Equal((InvoiceStatuses.Confirmed, 1234.56m, 1493.82m), (invoice.Status, invoice.TotalLines, invoice.GrandTotal));
        var row = Assert.Single(invoice.VatRows);
        Assert.Equal((21m, 1234.56m, 259.26m), (row.RatePercent, row.Base, row.Vat));
        Assert.Contains("Customer Ltd", invoice.Snapshot, StringComparison.Ordinal);
        var info = await service.GetAsync(confirmed.Id, CancellationToken.None);
        Assert.Equal(confirmed.Number, info!.DocumentNumber);
        Assert.Single(await service.ListByTaxPointAsync(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), 10, null, CancellationToken.None));
        Assert.Single(await service.SearchAsync("0001", 10, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "K3")]
    public async Task A_payment_state_write_on_a_stale_read_does_not_overwrite_a_newer_one()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var (id, _) = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24));

        await using var slow = host.CreateAsyncScope();
        await slow.ServiceProvider.GetRequiredService<InvoiceService>().GetRequiredAsync(id, CancellationToken.None);
        await using (var fast = host.CreateAsyncScope())
        {
            Assert.True(await fast.ServiceProvider.GetRequiredService<IInvoicePaymentState>().UpdateAsync(id, InvoicePaymentStates.Paid, 121m, 3, CancellationToken.None));
        }

        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => slow.ServiceProvider.GetRequiredService<IInvoicePaymentState>().UpdateAsync(id, InvoicePaymentStates.PartlyPaid, 20m, 2, CancellationToken.None));

        await using var after = host.CreateAsyncScope();
        Assert.False(await after.ServiceProvider.GetRequiredService<IInvoicePaymentState>().UpdateAsync(id, InvoicePaymentStates.PartlyPaid, 20m, 2, CancellationToken.None));
        var invoice = await after.ServiceProvider.GetRequiredService<InvoiceService>().GetRequiredAsync(id, CancellationToken.None);
        Assert.Equal((InvoicePaymentStates.Paid, 3L), (invoice.PaymentState, invoice.PaymentStateVersion!.Value));
    }

    [Fact]
    [Trait("requirement", "N3")]
    public async Task A_document_number_is_unique_per_seller_and_a_tenant_never_sees_another_tenants_invoices()
    {
        var database = Guid.NewGuid().ToString();
        using var host = Host(database);
        Guid sellerA, rateA;
        using (AmbientTenantContext.Use(TenantA))
        {
            (sellerA, rateA) = await SetUpAsync(host);
            var first = await ConfirmOneAsync(host, sellerA, rateA, new DateOnly(2026, 11, 24));
            var second = await ConfirmOneAsync(host, sellerA, rateA, new DateOnly(2026, 11, 24));
            await using var scope = host.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var loaded = await context.Set<Invoice>().SingleAsync(i => i.Id == second.Id);
            loaded.DocumentNumber = first.Number;
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var scope = host.CreateAsyncScope();
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<SellerService>().ListAsync(true, CancellationToken.None));
            var (sellerB, rateB) = await SetUpAsync(host);
            Assert.Equal("20260001", (await ConfirmOneAsync(host, sellerB, rateB, new DateOnly(2026, 11, 24))).Number);
        }
    }

    [Fact]
    [Trait("requirement", "I5")]
    public async Task The_shape_of_a_draft_and_of_a_confirmed_invoice_is_checked_by_the_database()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        Guid draftId;
        await using (var scope = host.CreateAsyncScope())
        {
            var draft = await scope.ServiceProvider.GetRequiredService<InvoiceService>().CreateAsync(new CreateInvoice(seller, CustomerCompany, new DateOnly(2026, 11, 24)), CancellationToken.None);
            draftId = draft.Id;
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var draft = await context.Set<Invoice>().SingleAsync(i => i.Id == draftId);
            draft.DocumentNumber = "SNEAKY-1";
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var draft = await context.Set<Invoice>().SingleAsync(i => i.Id == draftId);
            draft.Status = InvoiceStatuses.Confirmed;
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var draft = await context.Set<Invoice>().SingleAsync(i => i.Id == draftId);
            draft.ConversionRate = 0m;
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        Assert.NotEqual(Guid.Empty, rate);
    }

    [Fact]
    [Trait("requirement", "S2")]
    public async Task A_seller_has_one_default_account_and_one_active_series_and_an_invoice_uses_its_own_sellers_account()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, _) = await SetUpAsync(host);
        var otherCompany = Guid.Parse("a3333333-0000-4000-8000-000000000003");
        Guid otherSeller;
        await using (var scope = host.CreateAsyncScope())
        {
            var sellers = scope.ServiceProvider.GetRequiredService<SellerService>();
            var mine = await sellers.GetRequiredAsync(seller, CancellationToken.None);
            await sellers.AddBankAccountAsync(mine, new CreateBankAccount("Main", "CZ65", null, null), CancellationToken.None);
            await sellers.AddBankAccountAsync(mine, new CreateBankAccount("Second", "CZ66", null, null, IsDefault: true), CancellationToken.None);
            otherSeller = (await sellers.CreateAsync(new CreateSeller(otherCompany, "CZK"), CancellationToken.None)).Id;
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var sellers = scope.ServiceProvider.GetRequiredService<SellerService>();
            var mine = await sellers.GetRequiredAsync(seller, CancellationToken.None);
            Assert.Equal(["Second"], mine.BankAccounts.Where(static a => a.IsDefault).Select(static a => a.Name));
            Assert.Single(mine.Series, static s => s.IsActive);
            var context = scope.ServiceProvider.GetRequiredService<Context>();

            // Two defaults, or two active series, are refused by the unique indexes.
            var extra = new SellerBankAccount { Id = Guid.CreateVersion7(), SellerId = seller, Name = "Third", Iban = "CZ67" };
            extra.SetDefault(true);
            context.Add(extra);
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var otherAccount = new SellerBankAccount { Id = Guid.CreateVersion7(), SellerId = otherSeller, Name = "Other", Iban = "CZ68", CreatedAt = DateTimeOffset.UtcNow };
            otherAccount.SetDefault(true);
            context.Add(otherAccount);
            await context.SaveChangesAsync();
            var invoice = await scope.ServiceProvider.GetRequiredService<InvoiceService>().CreateAsync(new CreateInvoice(seller, CustomerCompany, new DateOnly(2026, 11, 24)), CancellationToken.None);
            var loaded = await context.Set<Invoice>().SingleAsync(i => i.Id == invoice.Id);
            loaded.BankAccountId = otherAccount.Id;
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }
    }

    [Fact]
    [Trait("requirement", "T1")]
    public async Task A_tax_rate_name_is_unique_per_tenant()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using (AmbientTenantContext.Use(TenantA))
        {
            await SetUpAsync(host);
            await using var scope = host.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            context.Add(new TaxRate { Id = Guid.CreateVersion7(), Name = "Standard", RatePercent = 10m });
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var scope = host.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            context.Add(new TaxRate { Id = Guid.CreateVersion7(), Name = "Standard", RatePercent = 10m });
            await context.SaveChangesAsync();
        }
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_price_is_unique_per_list_product_and_currency_and_never_negative_and_a_sku_is_unique()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        Guid list, product;
        await using (var scope = host.CreateAsyncScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogService>();
            var unit = await catalog.CreateUnitAsync("pcs", CancellationToken.None);
            var group = await catalog.CreateGroupAsync("Wholesale", CancellationToken.None);
            product = (await catalog.CreateProductAsync("Widget", "W-1", unit.Id, CancellationToken.None)).Id;
            list = (await catalog.CreatePriceListAsync("2026", group.Id, new DateOnly(2026, 1, 1), null, CancellationToken.None)).Id;
            await catalog.CreatePriceAsync(list, product, null, 10m, CancellationToken.None);
            await catalog.CreatePriceAsync(list, product, "EUR", 0.4m, CancellationToken.None);
            await catalog.CreatePriceAsync(list, product, "USD", 0.5m, CancellationToken.None);
            Assert.Equal(3, (await catalog.ListPricesAsync(list, CancellationToken.None)).Count);
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var duplicate = new ProductPrice { Id = Guid.CreateVersion7(), PriceListId = list, ProductId = product, UnitPrice = 11m, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
            duplicate.SetCurrency(null);
            context.Add(duplicate);
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var negative = new ProductPrice { Id = Guid.CreateVersion7(), PriceListId = list, ProductId = product, UnitPrice = -1m, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
            negative.SetCurrency("GBP");
            context.Add(negative);
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var twin = await context.Set<Product>().SingleAsync(p => p.Id == product);
            context.Add(new Product { Id = Guid.CreateVersion7(), Name = "Other", Sku = twin.Sku, UnitId = twin.UnitId, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        // A product without a SKU may repeat: several nulls are allowed.
        await using (var scope = host.CreateAsyncScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogService>();
            var unit = (await catalog.ListUnitsAsync(false, CancellationToken.None))[0];
            await catalog.CreateProductAsync("A", null, unit.Id, CancellationToken.None);
            await catalog.CreateProductAsync("B", null, unit.Id, CancellationToken.None);
        }
    }

    [Fact]
    [Trait("requirement", "P1")]
    public async Task The_price_list_query_translates_and_the_product_search_finds_by_name_and_sku()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogService>();
        var unit = await catalog.CreateUnitAsync("pcs", CancellationToken.None);
        var group = await catalog.CreateGroupAsync("Wholesale", CancellationToken.None);
        var widget = await catalog.CreateProductAsync("Widget", "W-1", unit.Id, CancellationToken.None);
        await catalog.CreateProductAsync("Gadget", "G-9", unit.Id, CancellationToken.None);
        var list = await catalog.CreatePriceListAsync("2026", group.Id, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), CancellationToken.None);
        await catalog.CreatePriceAsync(list.Id, widget.Id, "CZK", 10m, CancellationToken.None);
        await catalog.SetSettingsAsync(CustomerCompany, group.Id, "x@example.test", CancellationToken.None);
        Assert.Equal(["Widget"], (await catalog.ListProductsAsync(false, "WIDG", 10, CancellationToken.None)).Select(static p => p.Name));
        Assert.Equal(["Gadget"], (await catalog.ListProductsAsync(false, "g-9", 10, CancellationToken.None)).Select(static p => p.Name));
        Assert.Equal(10m, (await catalog.ResolveAsync(CustomerCompany, widget.Id, new DateOnly(2026, 6, 1), "CZK", CancellationToken.None))!.UnitPrice);
        Assert.Null(await catalog.ResolveAsync(CustomerCompany, widget.Id, new DateOnly(2026, 6, 1), "EUR", CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "G3")]
    public async Task An_old_invoice_is_loaded_with_its_stored_figures_once_and_the_check_reads_it_back()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        LegacyInvoice Old(string id, string number, decimal grand) => new(
            id, seller, CustomerCompany, number, "CZK", new DateOnly(2026, 10, 5), new DateOnly(2026, 9, 30), new DateOnly(2026, 10, 19), 14, 1m, false, "cs",
            100m, grand, 100m, grand, [new LegacyLine(1, "Work", 1m, 100m, rate, 21m)], [new LegacyVatRow(21m, 100m, grand - 100m, 100m, grand - 100m)]);
        Guid first;
        await using (var scope = host.CreateAsyncScope())
        {
            var migration = scope.ServiceProvider.GetRequiredService<IInvoicingMigration>();
            first = await migration.ImportInvoiceAsync(Old("erp:1", "20260042", 121m), CancellationToken.None);
            await migration.ImportInvoiceAsync(Old("erp:2", "20260043", 150m), CancellationToken.None);
            Assert.Equal(first, await migration.ImportInvoiceAsync(Old("erp:1", "20260042", 121m), CancellationToken.None));
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var migration = scope.ServiceProvider.GetRequiredService<IInvoicingMigration>();
            Assert.Equal(first, await migration.ResolveInvoiceAsync("erp:1", CancellationToken.None));
            var differences = (await migration.FindDifferencesAsync(10, null, CancellationToken.None)).Items;
            Assert.All(differences, static d => Assert.Equal("20260043", d.DocumentNumber));
            Assert.NotEmpty(differences);
            await Assert.ThrowsAsync<EolentValidationException>(() => migration.ImportInvoiceAsync(Old("erp:3", "20260042", 121m), CancellationToken.None));
            var info = await scope.ServiceProvider.GetRequiredService<InvoiceService>().GetAsync(first, CancellationToken.None);
            Assert.Equal(("20260042", 121m), (info!.DocumentNumber, info.GrandTotal));
            Assert.Contains("Customer Ltd", info.Snapshot, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("requirement", "G5")]
    public async Task An_old_credit_note_is_loaded_with_its_invoices_credited_total_or_not_at_all()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        LegacyCreditNote Old(string id, string number, decimal amount) => new(
            id, "erp:1", number, "Returned", new DateOnly(2026, 10, 8), new DateOnly(2026, 10, 7), -amount, -amount * 1.21m, -amount, -amount * 1.21m,
            [new LegacyLine(1, "Back", -1m, -amount, rate, 21m)], [new LegacyVatRow(21m, -amount, -amount * 0.21m, -amount, -amount * 0.21m)]);
        await using (var scope = host.CreateAsyncScope())
        {
            var migration = scope.ServiceProvider.GetRequiredService<IInvoicingMigration>();
            var invoice = await migration.ImportInvoiceAsync(new LegacyInvoice(
                "erp:1", seller, CustomerCompany, "20260042", "CZK", new DateOnly(2026, 10, 5), new DateOnly(2026, 9, 30), new DateOnly(2026, 10, 19), 14, 1m, false, "cs",
                100m, 121m, 100m, 121m, [new LegacyLine(1, "Work", 1m, 100m, rate, 21m)], [new LegacyVatRow(21m, 100m, 21m, 100m, 21m)]), CancellationToken.None);
            var first = await migration.ImportCreditNoteAsync(Old("erp:cn1", "CN001", 100m), CancellationToken.None);
            Assert.Equal(first, await migration.ImportCreditNoteAsync(Old("erp:cn1", "CN001", 100m), CancellationToken.None));

        }

        // Refused by the database (two lines at one position): neither the credit note nor the change of the credited total is saved.
        await using (var scope = host.CreateAsyncScope())
        {
            var broken = Old("erp:cn2", "CN002", 100m);
            await Assert.ThrowsAnyAsync<Exception>(() => scope.ServiceProvider.GetRequiredService<IInvoicingMigration>().ImportCreditNoteAsync(broken with { Lines = [broken.Lines[0], broken.Lines[0]] }, CancellationToken.None));
        }

        await using (var scope = host.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IInvoicingMigration>().ImportCreditNoteAsync(Old("erp:cn3", "CN003", 100m), CancellationToken.None);
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var invoice = await context.Set<Invoice>().AsNoTracking().SingleAsync(i => i.LegacyId == "erp:1");
            Assert.Equal((-242m, -242m), (invoice.CreditedTotal, invoice.CreditedTotalAccounting));
            Assert.Equal(2, await context.Set<Invoice>().CountAsync(i => i.CorrectsInvoiceId == invoice.Id));
            var migration = scope.ServiceProvider.GetRequiredService<IInvoicingMigration>();
            var over = Assert.Single((await migration.FindDifferencesAsync(10, null, CancellationToken.None)).Items);
            Assert.Equal(("20260042", "creditLimit:21", -200m, -100m), (over.DocumentNumber, over.Field, over.Stored, over.Recomputed));
        }
    }

    [Fact]
    [Trait("requirement", "CN1")]
    [Trait("requirement", "CN7")]
    public async Task The_database_keeps_the_shape_of_a_credit_note_and_the_invoice_and_line_it_corrects()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var invoiceId = (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24))).Id;

        Invoice Note(Guid? corrects, Guid? line = null, string type = DocumentTypes.CreditNote) => new()
        {
            Id = Guid.CreateVersion7(),
            DocumentType = type,
            CorrectsInvoiceId = corrects,
            SellerId = seller,
            CustomerCompanyId = CustomerCompany,
            Currency = "CZK",
            IssueDate = new DateOnly(2026, 11, 25),
            TaxPointDate = new DateOnly(2026, 11, 25),
            DueDate = new DateOnly(2026, 11, 25),
            Lines = { new InvoiceLine { Id = Guid.CreateVersion7(), Position = 1, Narration = "Back", Quantity = -1m, TaxRateId = rate, TaxRatePercent = 21m, LineTotal = -1m, CorrectsLineId = line, CreatedAt = DateTimeOffset.UtcNow } },
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        async Task RefusedAsync(Invoice document)
        {
            await using var scope = host.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            context.Add(document);
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        await RefusedAsync(Note(null));
        await RefusedAsync(Note(invoiceId, type: DocumentTypes.Invoice));
        await RefusedAsync(Note(invoiceId, type: "debitNote"));
        await RefusedAsync(Note(Guid.CreateVersion7()));
        await RefusedAsync(Note(invoiceId, line: Guid.CreateVersion7()));

        Guid draftId;
        await using (var scope = host.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var line = (await context.Set<InvoiceLine>().SingleAsync(l => l.InvoiceId == invoiceId)).Id;
            var draft = Note(invoiceId, line);
            context.Add(draft);
            await context.SaveChangesAsync();
            draftId = draft.Id;
            var invoice = await context.Set<Invoice>().AsNoTracking().SingleAsync(i => i.Id == invoiceId);
            Assert.Equal((0m, 0m), (invoice.CreditedTotal, invoice.CreditedTotalAccounting));
        }

        // What the credit notes took from an invoice is never above zero.
        foreach (var (total, accounting) in new[] { (1m, 0m), (0m, 1m) })
        {
            await using var scope = host.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var invoice = await context.Set<Invoice>().SingleAsync(i => i.Id == invoiceId);
            (invoice.CreditedTotal, invoice.CreditedTotalAccounting) = (total, accounting);
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        // A confirmed credit note has a reason and a total below zero.
        foreach (var (reason, total) in new (string?, decimal)[] { (null, -1m), ("Returned", 0m), ("Returned", 1m) })
        {
            await using var scope = host.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            var draft = await context.Set<Invoice>().SingleAsync(i => i.Id == draftId);
            (draft.Status, draft.DocumentNumber, draft.ConfirmedAt, draft.Snapshot, draft.Reason) = (InvoiceStatuses.Confirmed, "CN-1", DateTimeOffset.UtcNow, "{}", reason);
            (draft.TotalLines, draft.GrandTotal, draft.TotalLinesAccounting, draft.GrandTotalAccounting) = (total, total, total, total);
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }
    }

    [Fact]
    [Trait("requirement", "N1")]
    public async Task A_seller_has_one_active_series_of_each_document_type()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, _) = await SetUpAsync(host);
        await using (var scope = host.CreateAsyncScope())
        {
            var sellers = scope.ServiceProvider.GetRequiredService<SellerService>();
            var mine = await sellers.GetRequiredAsync(seller, CancellationToken.None);
            await sellers.AddSeriesAsync(mine, new CreateSeries("CN{counter:000}", 1, DocumentTypes.CreditNote), CancellationToken.None);
            await sellers.AddSeriesAsync(mine, new CreateSeries("CR{counter:000}", 1, DocumentTypes.CreditNote), CancellationToken.None);
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var mine = await scope.ServiceProvider.GetRequiredService<SellerService>().GetRequiredAsync(seller, CancellationToken.None);
            Assert.Equal(("{yyyy}{counter:0000}", "CR{counter:000}"), (mine.ActiveInvoiceSeries!.Format, mine.ActiveCreditNoteSeries!.Format));
            var context = scope.ServiceProvider.GetRequiredService<Context>();
            context.Add(new NumberSeries { Id = Guid.CreateVersion7(), SellerId = seller, DocumentType = DocumentTypes.CreditNote, Format = "X{counter:00}", CreatedAt = DateTimeOffset.UtcNow });
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }
    }

    // Holds every confirmation at its read of the seller, which comes after it has counted what was already credited.
    private sealed class Meeting(ISellerStore sellers, Barrier barrier) : ISellerStore
    {
        public async Task<Seller?> GetAsync(Guid id, CancellationToken cancellationToken)
        {
            var seller = await sellers.GetAsync(id, cancellationToken);
            Assert.True(await Task.Run(() => barrier.SignalAndWait(TimeSpan.FromSeconds(30)), cancellationToken), "the other confirmation did not come");
            return seller;
        }

        public Task<Guid?> FindByCompanyAsync(Guid companyId, CancellationToken cancellationToken) => sellers.FindByCompanyAsync(companyId, cancellationToken);

        public Task<IReadOnlyList<Seller>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken) => sellers.ListAsync(includeDeactivated, cancellationToken);

        public void Add(Seller seller) => sellers.Add(seller);

        public void AddBankAccount(SellerBankAccount account) => sellers.AddBankAccount(account);

        public void RemoveBankAccount(SellerBankAccount account) => sellers.RemoveBankAccount(account);

        public void AddSeries(NumberSeries series) => sellers.AddSeries(series);

        public Task WholeAsync(Func<Task> work, CancellationToken cancellationToken) => sellers.WholeAsync(work, cancellationToken);
    }

    // A seller with both series and a confirmed invoice of 100 + 21.
    private static async Task<Guid> SellAsync(ServiceProvider host)
    {
        var (seller, rate) = await SetUpAsync(host);
        await using (var scope = host.CreateAsyncScope())
        {
            var sellers = scope.ServiceProvider.GetRequiredService<SellerService>();
            await sellers.AddSeriesAsync(await sellers.GetRequiredAsync(seller, CancellationToken.None), new CreateSeries("CN{counter:000}", 1, DocumentTypes.CreditNote), CancellationToken.None);
        }

        return (await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24))).Id;
    }

    private static async Task<Guid> DraftCreditAsync(ServiceProvider host, Guid invoice)
    {
        await using var scope = host.CreateAsyncScope();
        var request = new CreateCreditNote(new DateOnly(2026, 11, 25), "Returned", IssueDate: new DateOnly(2026, 11, 25));
        return (await scope.ServiceProvider.GetRequiredService<CreditNoteService>().CreateAsync(invoice, request, CancellationToken.None)).Id;
    }

    // The number of the confirmed credit note, or null when the confirmation was refused because of the other one.
    private static async Task<string?> ConfirmCreditAsync(ServiceProvider host, Guid id, Barrier? barrier = null)
    {
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var service = barrier is null
            ? services.GetRequiredService<CreditNoteService>()
            : new CreditNoteService(services.GetRequiredService<IInvoiceStore>(), new Meeting(services.GetRequiredService<ISellerStore>(), barrier), services.GetRequiredService<ISequenceAdmin>(),
                services.GetRequiredService<IUnitOfWork>(), services.GetRequiredService<IIdGenerator>(), TimeProvider.System, services.GetRequiredService<IOutbox>(), services.GetRequiredService<DocumentCopies>());
        var note = await service.GetRequiredAsync(id, CancellationToken.None);
        try
        {
            await service.ConfirmAsync(note, CancellationToken.None);
            return note.DocumentNumber;
        }
        catch (ConcurrencyConflictException)
        {
            return null;
        }
        catch (EolentValidationException refused) when (barrier is null && refused.Items.Single().Code is "Invoicing.CreditNote.LineExceeded" or "Invoicing.CreditNote.RateExceeded")
        {
            return null;
        }
    }

    private static async Task AssertCreditedOnceAsync(ServiceProvider host, Guid invoiceId)
    {
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<Context>();
        var invoice = await context.Set<Invoice>().AsNoTracking().SingleAsync(i => i.Id == invoiceId);
        Assert.Equal((-121m, -121m), (invoice.CreditedTotal, invoice.CreditedTotalAccounting));
        Assert.Single(await context.Set<Invoice>().AsNoTracking().Where(i => i.CorrectsInvoiceId == invoiceId && i.Status == InvoiceStatuses.Confirmed).ToListAsync());
        Assert.Single(await context.Outbox.AsNoTracking().Where(r => r.Type == "invoicing.credit-note.confirmed").ToListAsync());
    }

    [Fact]
    [Trait("requirement", "CN5")]
    public async Task Of_two_confirmations_that_both_counted_before_the_other_was_saved_only_one_passes_the_limit()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var invoice = await SellAsync(host);
        var first = await DraftCreditAsync(host, invoice);
        var second = await DraftCreditAsync(host, invoice);

        using var barrier = new Barrier(2);
        var numbers = await Task.WhenAll(ConfirmCreditAsync(host, first, barrier), ConfirmCreditAsync(host, second, barrier));
        Assert.Equal("CN001", Assert.Single(numbers, static n => n is not null));
        await AssertCreditedOnceAsync(host, invoice);
    }

    [Fact]
    [Trait("requirement", "CN5")]
    public async Task Of_many_confirmations_at_once_for_one_invoice_exactly_one_passes()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var invoice = await SellAsync(host);
        var drafts = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            drafts.Add(await DraftCreditAsync(host, invoice));
        }

        var numbers = await Task.WhenAll(drafts.Select(id => ConfirmCreditAsync(host, id)));
        Assert.Equal("CN001", Assert.Single(numbers, static n => n is not null));
        await AssertCreditedOnceAsync(host, invoice);
    }

    [Fact]
    [Trait("requirement", "K5")]
    [Trait("requirement", "CN7")]
    public async Task A_confirmed_credit_note_and_its_event_are_saved_together_and_no_invoice_event_is()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var invoice = await SellAsync(host);
        var id = await DraftCreditAsync(host, invoice);

        int invoiceEvents;
        await using (var scope = host.CreateAsyncScope())
        {
            invoiceEvents = await scope.ServiceProvider.GetRequiredService<Context>().Outbox.CountAsync(r => r.Type.StartsWith("invoicing.invoice."));
        }

        // The lines are replaced as a whole, at the same positions.
        await using (var scope = host.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<CreditNoteService>();
            var note = await service.GetRequiredAsync(id, CancellationToken.None);
            var patch = Patch.Read(System.Text.Json.JsonDocument.Parse("{}").RootElement, []);
            await service.UpdateAsync(note, new CreditNotePatch(patch, [new CreditNoteLineRequest(RatePercent: 21m, Narration: "Rebate", Amount: 10m)]), CancellationToken.None);
        }

        Assert.Equal("CN001", await ConfirmCreditAsync(host, id));

        await using var read = host.CreateAsyncScope();
        var context = read.ServiceProvider.GetRequiredService<Context>();
        var row = Assert.Single(await context.Outbox.AsNoTracking().Where(r => r.Type == "invoicing.credit-note.confirmed").ToListAsync());
        var data = Eolent.Kernel.Events.EventEnvelope.FromJson(row.Json).Data;
        Assert.Equal(("CN001", id.ToString(), invoice.ToString(), -12.1m, "2026-11-25", TenantA), (data.GetProperty("documentNumber").GetString(), data.GetProperty("creditNoteId").GetString(),
            data.GetProperty("correctedInvoiceId").GetString(), data.GetProperty("grandTotal").GetDecimal(), data.GetProperty("taxPointDate").GetString(), row.TenantId));
        Assert.Equal(invoiceEvents, await context.Outbox.CountAsync(r => r.Type.StartsWith("invoicing.invoice.")));
        var stored = await read.ServiceProvider.GetRequiredService<CreditNoteService>().GetRequiredAsync(id, CancellationToken.None);
        Assert.Equal((-10m, -12.1m, 1), (Assert.Single(stored.Lines).LineTotal, stored.GrandTotal, stored.VatRows.Count));

        var lookup = read.ServiceProvider.GetRequiredService<ICreditNoteLookup>();
        var found = (await lookup.GetAsync(id, CancellationToken.None))!;
        Assert.Equal((invoice, "20260001", -12.1m, 1), (found.CorrectedInvoiceId, found.CorrectedDocumentNumber, found.GrandTotal, found.VatRows.Count));
        Assert.Equal([id], (await lookup.SearchAsync("CN0", 10, CancellationToken.None)).Select(static n => n.Id));
        Assert.Equal([id], (await lookup.ListByTaxPointAsync(found.TaxPointDate, found.TaxPointDate, 10, null, CancellationToken.None)).Select(static n => n.Id));
        Assert.Empty(await lookup.ListByTaxPointAsync(found.TaxPointDate, found.TaxPointDate, 10, id, CancellationToken.None));
        Assert.Equal([id], (await lookup.ListByInvoiceAsync(invoice, CancellationToken.None)).Select(static n => n.Id));
        Assert.Equal(-12.1m, (await read.ServiceProvider.GetRequiredService<IInvoiceLookup>().GetAsync(invoice, CancellationToken.None))!.CreditedTotal);
        var list = await read.ServiceProvider.GetRequiredService<CreditNoteService>().ListAsync(10, null, new InvoiceFilter(null, null, null, null, null, "CN") { CorrectsInvoiceId = invoice, TaxPointFrom = found.TaxPointDate, TaxPointTo = found.TaxPointDate }, CancellationToken.None);
        Assert.Equal("20260001", Assert.Single(list.Items).CorrectedDocumentNumber);

        // A print link of a credit note is opened like that of an invoice, without any tenant of the request.
        var links = read.ServiceProvider.GetRequiredService<PrintLinkService>();
        var link = await links.CreateAsync(await read.ServiceProvider.GetRequiredService<CreditNoteService>().GetRequiredAsync(id, CancellationToken.None), CancellationToken.None);
        using (AmbientTenantContext.Use(null))
        {
            await using var anonymous = host.CreateAsyncScope();
            var opened = await anonymous.ServiceProvider.GetRequiredService<PrintLinkService>().OpenAsync(link.Token, CancellationToken.None);
            Assert.Equal((id, "20260001"), (opened!.Id, opened.CorrectedDocumentNumber));
        }
    }
}

