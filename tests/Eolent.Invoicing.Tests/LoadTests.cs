using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Invoicing.Load;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.PostgreSql;
using Eolent.Kernel.Data.SqlServer;
using Eolent.Kernel.Load;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Parties.Api;
using Eolent.Parties.Contracts;
using Eolent.Parties.Load;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.Tests;

/// <summary>The load of an old system's invoices (hub spec/load.md), on each database.</summary>
public abstract class LoadContract : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly LoadKey Key = LoadKey.FromBase64("ZW9sZW50LWNvbmZvcm1hbmNlLWxvYWQta2V5LTAwMDE=");

    private const string Mapping = """
        { "mappingVersion": "1", "source": "old", "timeZone": "Europe/Prague",
          "entities": [
            { "target": "Parties.Company", "from": "firms", "key": ["id"],
              "fields": { "name": { "column": "name" }, "registrationNumber": { "column": "reg" }, "country": { "value": "CZ" }, "addressLine1": { "column": "street" }, "addressCity": { "column": "city" }, "addressCountry": { "value": "CZ" } } },
            { "target": "Invoicing.Seller", "from": "sellers", "key": ["id"],
              "fields": { "companyId": { "ref": "Parties.Company", "column": "firm" }, "defaultCurrency": { "value": "CZK" }, "invoiceNumberFormat": { "value": "{yyyy}{counter:0000}" },
                "creditNoteNumberFormat": { "value": "CN{counter:000}" }, "iban": { "column": "iban" } } },
            { "target": "Invoicing.TaxRate", "from": "rates", "key": ["id"], "fields": { "name": { "column": "name" }, "ratePercent": { "column": "percent" } } },
            { "target": "Invoicing.Unit", "from": "units", "key": ["id"], "fields": { "name": { "column": "name" }, "deactivated": { "column": "closed" } } },
            { "target": "Invoicing.Product", "from": "goods", "key": ["id"], "fields": { "name": { "column": "name" }, "sku": { "column": "code" }, "unitId": { "ref": "Invoicing.Unit", "column": "unit" } } },
            { "target": "Invoicing.Invoice", "from": "bills", "key": ["id"],
              "fields": {
                "sellerId": { "ref": "Invoicing.Seller", "column": "seller" }, "customerCompanyId": { "ref": "Parties.Company", "column": "buyer" }, "documentNumber": { "column": "no" },
                "issueDate": { "column": "issued" }, "dueDate": { "column": "due" }, "totalLines": { "column": "net" }, "grandTotal": { "column": "total" }, "lines": { "column": "lines" }, "vatRows": { "column": "vat" },
                "instalments": { "column": "parts" }, "customerName": { "column": "printedName" }, "customerTaxNumber": { "column": "printedTax" }, "customerAddressLine1": { "column": "printedAddress" },
                "sellerName": { "column": "printedSeller" }, "bankName": { "column": "bankName" }, "bankIban": { "column": "bankIban" }, "bankSwift": { "column": "bankSwift" }, "bankAccountNumber": { "column": "bankAccount" }, "sellerTaxNumber": { "column": "printedSellerTax" } } },
            { "target": "Invoicing.Invoice", "from": "credits", "alias": "credits", "key": ["id"],
              "fields": {
                "documentType": { "value": "creditNote" }, "correctsInvoiceId": { "ref": "Invoicing.Invoice", "column": "bill", "table": "bills" }, "documentNumber": { "column": "no" }, "reason": { "column": "reason" },
                "issueDate": { "column": "issued" }, "totalLines": { "column": "net" }, "grandTotal": { "column": "total" }, "lines": { "column": "lines" }, "vatRows": { "column": "vat" } } }
          ] }
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory("eolent-invoicing-load-").FullName;

    /// <summary>The connection string of a new, empty database.</summary>
    protected abstract string NewDatabase();

    protected abstract void UseProvider(DbContextOptionsBuilder builder, string connectionString);

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
        GC.SuppressFinalize(this);
    }

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private async Task<ServiceProvider> HostAsync()
    {
        var connection = NewDatabase();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Parties:TombstoneSecret"] = "test-secret-of-the-installation" }).Build());
        services.AddSingleton<ICallerAccessor, AmbientCaller>();
        services.AddEolent(static modules => modules.AddModule(new PartiesModule()).AddModule(new InvoicingModule { AcceptsPaymentState = true }));
        services.AddEolentTenancy();
        services.AddEolentData<Context>((_, options) => UseProvider(options, connection));
        services.AddEolentOutbox();
        services.AddEolentLoad();
        services.AddPartiesLoadWriters();
        services.AddInvoicingLoadWriters();
        services.AddInvoiceSumCheck(new InvoicingSourceTable("bills", "id", "seller", "old:sellers:", "issued", "currency", "total"));
        services.AddCreditNoteSumCheck(new InvoicingSourceTable("credits", "id", "seller", "old:sellers:", "issued", "currency", "total"));
        var host = services.BuildServiceProvider(validateScopes: true);
        using var tenant = AmbientTenantContext.Use(Tenant);
        await using var scope = host.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Context>().Database.EnsureCreatedAsync();
        return host;
    }

    private void Write(string table, params object[] rows) => File.WriteAllText(Path.Combine(_folder, table + ".json"), JsonSerializer.Serialize(rows));

    private static string Lines(decimal net) => JsonSerializer.Serialize(new[] { new { narration = "Work", quantity = 1, lineTotal = net, taxRate = "old:rates:1" } });

    private static string Vat(decimal net, decimal vat) => JsonSerializer.Serialize(new[] { new { ratePercent = 21, @base = net, vat } });

    private static object Bill(int id, string no, string issued, decimal net, decimal vat, decimal? total = null, string? printedName = null, string? printedTax = null, string? printedAddress = null, string? printedSeller = null, int buyer = 2, string? bankName = null, string? bankIban = null, string? bankSwift = null, string? bankAccount = null, string? printedSellerTax = null)
        => new { id, seller = 1, buyer, no, issued, due = issued, net, total = total ?? net + vat, currency = "CZK", lines = Lines(net), vat = Vat(net, vat), printedName, printedTax, printedAddress, printedSeller, printedSellerTax, bankName, bankIban, bankSwift, bankAccount };

    private static object Credit(int id, int bill, string no, decimal net, decimal vat)
        => new { id, seller = 1, bill, no, reason = "Returned", issued = "2025-02-01", net = -net, total = -(net + vat), currency = "CZK", lines = Lines(-net), vat = Vat(-net, -vat) };

    private void WriteSample()
    {
        Write("firms", new { id = 1, name = "Our Shop", reg = "111", street = "Long 1", city = "Brno" }, new { id = 2, name = "Buyer today", reg = "222", street = "New 2", city = "Praha" });
        Write("sellers", new { id = 1, firm = 1, iban = "CZ65 0800 0000 1920 0014 5399" });
        Write("rates", new { id = 1, name = "Basic", percent = 21 });
        Write("units", new { id = 1, name = "pcs", closed = false });
        Write("goods", new { id = 1, name = "Bolt", code = "B-1", unit = 1 });
        Write("bills",
            Bill(1, "20240007", "2024-03-05", 100m, 21m, printedName: "Buyer as printed", printedTax: "CZ-OLD-9", printedAddress: "Old 7, Olomouc", printedSeller: "Our Shop as printed"),
            Bill(2, "20250003", "2025-01-10", 200m, 42m, printedTax: "CZ-REPEATED", printedSellerTax: "CZ-SELLER"),
            Bill(3, "20250004", "2025-01-11", 50m, 10.5m, total: 99m),
            Bill(4, "20250003", "2025-01-12", 1m, 0.21m),
            Bill(5, "20250005", "2025-01-13", 1m, 0.21m, buyer: 77),
            Bill(6, "manual-1", "2025-01-14", 1m, 0.21m, printedAddress: "Old 1"));
        Write("credits", Credit(1, 1, "CN004", 10m, 2.1m), Credit(2, 2, "CN005", 500m, 105m), Credit(3, 5, "CN006", 1m, 0.21m));
    }

    [Fact]
    [Trait("requirement", "IS5")]
    public async Task An_old_invoice_keeps_the_bank_account_the_old_system_printed()
    {
        await using var host = await HostAsync();
        WriteSample();
        Write("bills",
            Bill(1, "20240007", "2024-03-05", 100m, 21m, bankName: "Old Bank", bankIban: "CZ0000000000000000000001", bankSwift: "OLDBCZPP", bankAccount: "1/0100"),
            Bill(2, "20250003", "2025-01-10", 200m, 42m));
        Write("credits");

        await RunAsync(host);

        var loaded = await DocumentsAsync(host);
        var old = loaded.Single(static i => i.DocumentNumber == "20240007");
        var bank = DocumentCopies.Read(old.Snapshot!).Bank!;
        Assert.Equal(("Old Bank", "CZ0000000000000000000001", "OLDBCZPP", "1/0100"), (bank.Name, bank.Iban, bank.Swift, bank.AccountNumber));
        Assert.Contains("CZ0000000000000000000001", InvoicePrint.Render(old), StringComparison.Ordinal);
        // An invoice the old system printed no account on gets none from today's seller.
        var without = loaded.Single(static i => i.DocumentNumber == "20250003");
        Assert.Null(DocumentCopies.Read(without.Snapshot!).Bank);
        Assert.DoesNotContain("0800", InvoicePrint.Render(without), StringComparison.Ordinal);
        // A loaded document keeps its words as a confirmed one does (PRD IS1).
        Assert.All(loaded, static d => Assert.Equal(InvoicePrintLabels.ForTag(d.PrintLanguage).Labels["title"], DocumentCopies.Read(d.Snapshot!).Labels!["title"]));
    }

    [Fact]
    [Trait("requirement", "G2")]
    public async Task An_old_invoice_of_a_customer_erased_since_keeps_the_printed_name_and_is_marked()
    {
        await using var host = await HostAsync();
        WriteSample();
        var bills = File.ReadAllText(Path.Combine(_folder, "bills.json"));
        Write("bills");
        Write("credits");
        await RunAsync(host);
        var customer = Key.IdOf(Tenant, "Parties.Company", "old:firms:2");
        await InScopeAsync(host, async services =>
        {
            await services.GetRequiredService<ILoadErasure>().ForgetAsync("Parties.Company", customer, default);
            await services.GetRequiredService<IUnitOfWork>().CommitAsync(default);
            return true;
        });
        File.WriteAllText(Path.Combine(_folder, "bills.json"), bills);

        var result = await RunAsync(host);

        var loaded = (await DocumentsAsync(host)).Single(static i => i.DocumentNumber == "20240007");
        Assert.Equal(customer, loaded.CustomerCompanyId);
        Assert.Contains("Buyer as printed", loaded.Snapshot, StringComparison.Ordinal);
        Assert.Contains(result.Marked, static m => m is { LegacyId: "old:bills:1", Code: "Invoicing.Legacy.CustomerErased" });
    }

    [Fact]
    [Trait("requirement", "G1")]
    public async Task A_plan_names_the_values_that_are_one_once_they_are_stored_with_the_code_of_the_run()
    {
        await using var host = await HostAsync();
        Write("firms", new { id = 1, name = "Our Shop", reg = "111", street = "Long 1", city = "Brno" });
        Write("sellers", new { id = 1, firm = 1 }, new { id = 2, firm = 1 });
        Write("rates", new { id = 1, name = "Basic", percent = 21 }, new { id = 2, name = "Basic ", percent = 12 });
        Write("units", new { id = 1, name = "pcs", closed = false }, new { id = 2, name = " pcs", closed = false });
        Write("goods", new { id = 1, name = "Bolt", code = "B-1", unit = 1 }, new { id = 2, name = "Nut", code = "B-1 ", unit = 1 });
        Write("bills");
        Write("credits");

        var plan = await LoadRunner.PlanAsync(host, new LoadPlanRequest { Mapping = LoadMapping.Parse(Mapping), Source = new FolderLoadSource(_folder), TenantId = Tenant });
        var result = await RunAsync(host);

        Assert.Equal(
            ["Invoicing.Product.SkuExists", "Invoicing.Seller.AlreadyRegistered", "Invoicing.TaxRate.NameExists", "Invoicing.Unit.NameExists"],
            Sorted(plan.Repeated.Select(static r => r.Code)));
        Assert.Equal(Sorted(plan.Repeated.Select(static r => r.Code)), Sorted(result.Rejected.Select(static r => r.Code)));
    }

    // An invoice of 100 + 21 with one line of these fields, and its instalments.
    private static object Detailed(int id, string no, object line, string? due = null, params (string Day, decimal Amount)[] parts)
        => new
        {
            id,
            seller = 1,
            buyer = 2,
            no,
            issued = "2025-03-01",
            due,
            net = 100m,
            total = 121m,
            currency = "CZK",
            lines = JsonSerializer.Serialize(new[] { line }),
            vat = Vat(100m, 21m),
            parts = parts.Length == 0 ? null : JsonSerializer.Serialize(parts.Select(static p => new { dueDate = p.Day, amount = p.Amount })),
        };

    private static object Sold(decimal quantity, decimal? unitPrice, string? product = "old:goods:1")
        => new { narration = "Bolts", quantity, unitPrice, product, lineTotal = 100m, taxRate = "old:rates:1" };

    private Task<LoadResult> RunAsync(IServiceProvider host) => LoadRunner.RunAsync(host, new LoadRequest { Mapping = LoadMapping.Parse(Mapping), Source = new FolderLoadSource(_folder), TenantId = Tenant, Key = Key });

    private static async Task<T> InScopeAsync<T>(ServiceProvider host, Func<IServiceProvider, Task<T>> work)
    {
        using var tenant = AmbientTenantContext.Use(Tenant);
        await using var scope = host.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    private static Task<List<Invoice>> DocumentsAsync(ServiceProvider host)
        => InScopeAsync(host, static services => services.GetRequiredService<Context>().Set<Invoice>().AsNoTracking().Include(static i => i.Lines).Include(static i => i.VatRows).ToListAsync());

    private static List<string> Sorted(IEnumerable<string> lines) => [.. lines.Order(StringComparer.Ordinal)];

    [Fact]
    [Trait("requirement", "G1")]
    [Trait("requirement", "G2")]
    [Trait("requirement", "G3")]
    [Trait("requirement", "G4")]
    [Trait("requirement", "G5")]
    [Trait("requirement", "G6")]
    [Trait("requirement", "G9")]
    public async Task Old_invoices_are_written_as_they_are_with_the_printed_parties_marks_for_the_doubtful_and_a_second_run_changes_nothing()
    {
        await using var host = await HostAsync();
        WriteSample();

        var result = await RunAsync(host);

        Assert.Equal(
            Sorted(["old:bills:4 Invoicing.Legacy.NumberExists", "old:bills:5 Eolent.Validation.UnknownValue", "old:bills:6 Eolent.Validation.Required", "old:credits:3 Eolent.Validation.UnknownValue"]),
            Sorted(result.Rejected.Select(static r => $"{r.LegacyId} {r.Code}")));
        var marks = Sorted(result.Marked.Select(static m => $"{m.LegacyId} {m.Code} {m.Field}"));
        Assert.Equal(
            Sorted([
                "old:bills:2 Invoicing.Legacy.SnapshotOfToday customerName", "old:bills:2 Invoicing.Legacy.SnapshotOfToday sellerName",
                "old:bills:3 Invoicing.Legacy.SnapshotOfToday customerName", "old:bills:3 Invoicing.Legacy.SnapshotOfToday sellerName", "old:bills:3 Invoicing.Legacy.TotalsDiffer grandTotal",
                "old:credits:2 Invoicing.Legacy.CreditExceedsInvoice grandTotal",
            ]),
            marks);

        var documents = (await DocumentsAsync(host)).ToDictionary(static d => d.LegacyId!);
        Assert.Equal(5, documents.Count);
        var printed = documents["old:bills:1"];
        using var snapshot = JsonDocument.Parse(printed.Snapshot!);
        var customer = snapshot.RootElement.GetProperty("customer");
        Assert.Equal(("Buyer as printed", "CZ-OLD-9", "Old 7, Olomouc"), (customer.GetProperty("name").GetString(), customer.GetProperty("taxNumber").GetString(), customer.GetProperty("address").GetProperty("line1").GetString()));
        Assert.Equal(JsonValueKind.Null, customer.GetProperty("registrationNumber").ValueKind);
        Assert.Equal("Our Shop as printed", snapshot.RootElement.GetProperty("seller").GetProperty("name").GetString());
        using var today = JsonDocument.Parse(documents["old:bills:2"].Snapshot!);
        Assert.Equal("Buyer today", today.RootElement.GetProperty("customer").GetProperty("name").GetString());
        // A tax number of the old system without a printed party goes into the copy of today's party, and into its credit note; the company stays without it.
        Assert.Equal("CZ-REPEATED", today.RootElement.GetProperty("customer").GetProperty("taxNumber").GetString());
        Assert.Equal("CZ-SELLER", today.RootElement.GetProperty("seller").GetProperty("taxNumber").GetString());
        using var corrected = JsonDocument.Parse(documents["old:credits:2"].Snapshot!);
        Assert.Equal("CZ-REPEATED", corrected.RootElement.GetProperty("customer").GetProperty("taxNumber").GetString());
        Assert.Null(await InScopeAsync(host, async services => (await services.GetRequiredService<ICompanyLookup>().GetAsync(documents["old:bills:2"].CustomerCompanyId, default))!.TaxNumber));
        // The old figures stay, also where they do not add up.
        Assert.Equal((99m, 60.5m), (documents["old:bills:3"].GrandTotal, documents["old:bills:3"].VatRows.Sum(static r => r.Total)));
        Assert.Equal(-12.1m, printed.CreditedTotal);
        Assert.Equal((DocumentTypes.CreditNote, printed.Id), (documents["old:credits:1"].DocumentType, documents["old:credits:1"].CorrectsInvoiceId!.Value));
        Assert.Equal("20240007", printed.DocumentNumber);
        Assert.Equal(InvoiceStatuses.Confirmed, printed.Status);

        // The next number of each series and year is above what was loaded, also on the second run.
        async Task<(long?, long?, long?)> LastAsync() => await InScopeAsync(host, async services =>
        {
            var seller = await services.GetRequiredService<Context>().Set<Seller>().AsNoTracking().Include(static s => s.Series).SingleAsync();
            var sequences = services.GetRequiredService<ISequenceAdmin>();
            var invoices = seller.ActiveInvoiceSeries!;
            var credits = seller.ActiveCreditNoteSeries!;
            return (
                await sequences.LastAsync(NumberFormat.SequenceKey(seller.Id, invoices.Id, invoices.Format, 2024), CancellationToken.None),
                await sequences.LastAsync(NumberFormat.SequenceKey(seller.Id, invoices.Id, invoices.Format, 2025), CancellationToken.None),
                await sequences.LastAsync(NumberFormat.SequenceKey(seller.Id, credits.Id, credits.Format, 2025, DocumentTypes.CreditNote), CancellationToken.None));
        });
        Assert.Equal((7L, 4L, 5L), await LastAsync());

        var second = await RunAsync(host);

        Assert.All(second.Entries, static e => Assert.Equal((0, 0), (e.Created, e.Updated)));
        Assert.Equal(5, (await DocumentsAsync(host)).Count);
        Assert.Equal(-12.1m, (await DocumentsAsync(host)).Single(static d => d.LegacyId == "old:bills:1").CreditedTotal);
        Assert.Equal((7L, 4L, 5L), await LastAsync());
    }

    [Fact]
    [Trait("requirement", "G2")]
    [Trait("requirement", "G3")]
    [Trait("requirement", "G10")]
    [Trait("requirement", "G11")]
    public async Task Lines_bring_their_product_quantity_and_price_and_an_invoice_its_instalments_and_no_amount_is_computed_again()
    {
        await using var host = await HostAsync();
        WriteSample();
        Write("units", new { id = 1, name = "pcs", closed = false }, new { id = 2, name = "box", closed = true });
        Write("goods", new { id = 1, name = "Bolt", code = "B-1", unit = 1 }, new { id = 2, name = "Nut", code = "N-1", unit = 2 }, new { id = 3, name = "Bolt again", code = "B-1", unit = 1 });
        Write("bills",
            Detailed(10, "A1", Sold(4m, 25m), due: "2025-04-01", parts: [("2025-03-15", 60.5m), ("2025-04-01", 60.5m)]),
            Detailed(11, "A2", Sold(3m, 33.333m)),
            Detailed(12, "A3", Sold(1m, null, product: "old:goods:2"), due: "2025-03-20", parts: [("2025-03-15", 60m), ("2025-04-15", 60m)]),
            Detailed(13, "A4", Sold(1m, 100m, product: "old:goods:9")),
            Detailed(14, "A5", Sold(1m, 100m), parts: [("2025-03-15", 60m), ("2025-03-15", 61m)]),
            Detailed(15, "A6", Sold(1m, 100m), parts: [("2025-03-15", 121m), ("2025-04-15", 0m)]),
            Detailed(16, "A7", Sold(1m, 10_000_000_000_000m)),
            Detailed(17, "A8", Sold(1m, 100m), parts: [("2025-03-15", 10_000_000_000_000m), ("2025-04-15", 1m)]));
        Write("credits");

        var result = await RunAsync(host);

        Assert.Equal(
            Sorted(["old:bills:13 Invoicing.Legacy.ProductNotLoaded", "old:bills:14 Eolent.Validation.Invalid", "old:bills:15 Eolent.Validation.Invalid", "old:bills:16 Eolent.Validation.Invalid", "old:bills:17 Eolent.Validation.Invalid", "old:goods:3 Invoicing.Product.SkuExists"]),
            Sorted(result.Rejected.Select(static r => $"{r.LegacyId} {r.Code}")));
        Assert.Equal(
            Sorted(["old:bills:11 Invoicing.Legacy.UnitPriceDiffers lines", "old:bills:12 Invoicing.Legacy.InstalmentsDiffer instalments", "old:bills:12 Invoicing.Legacy.DueDateDiffers dueDate", "old:goods:2 Invoicing.Product.UnitNotActive unitId"]),
            Sorted(result.Marked.Where(static m => m.Code != "Invoicing.Legacy.SnapshotOfToday").Select(static m => $"{m.LegacyId} {m.Code} {m.Field}")));

        var documents = await InScopeAsync(host, static services => services.GetRequiredService<Context>().Set<Invoice>().AsNoTracking().Include(static i => i.Lines).Include(static i => i.Instalments).ToDictionaryAsync(static d => d.LegacyId!));
        var products = await InScopeAsync(host, static services => services.GetRequiredService<Context>().Set<Product>().AsNoTracking().ToDictionaryAsync(static p => p.LegacyId!));
        Assert.Equal(["old:goods:1", "old:goods:2"], Sorted(products.Keys));
        (decimal, decimal?, decimal, Guid?) Line(string bill) => documents[bill].Lines.Select(static l => (l.Quantity, l.UnitPrice, l.LineTotal, l.ProductId)).Single();
        Assert.Equal((4m, 25m, 100m, products["old:goods:1"].Id), Line("old:bills:10"));
        Assert.Equal((3m, 33.33m, 100m, products["old:goods:1"].Id), Line("old:bills:11"));
        Assert.Equal((1m, null, 100m, products["old:goods:2"].Id), Line("old:bills:12"));
        Assert.Equal(["2025-03-15 60.50", "2025-04-01 60.50"], documents["old:bills:10"].Instalments.OrderBy(static i => i.DueDate).Select(static i => string.Create(CultureInfo.InvariantCulture, $"{i.DueDate:yyyy-MM-dd} {i.Amount:0.00}")));
        // The due date is the last instalment's, also where the old document said another.
        Assert.Equal((new DateOnly(2025, 4, 1), new DateOnly(2025, 4, 15)), (documents["old:bills:10"].DueDate, documents["old:bills:12"].DueDate));

        var second = await RunAsync(host);

        Assert.All(second.Entries, static e => Assert.Equal((0, 0), (e.Created, e.Updated)));
    }

    [Fact]
    [Trait("requirement", "DC1")]
    [Trait("requirement", "DC2")]
    [Trait("requirement", "G3")]
    public async Task Line_and_document_discounts_are_kept_and_checked_by_the_rule_of_the_module()
    {
        await using var host = await HostAsync();
        WriteSample();
        // 2 x 100 less 10 percent on the line is 180; less 5 percent on the document 171, plus 21 percent VAT.
        object Discounted(int id, string no, decimal line, decimal? unitPrice = 100m, decimal document = 5m, decimal net = 171m)
            => new
            {
                id,
                seller = 1,
                buyer = 2,
                no,
                issued = "2025-03-01",
                net,
                total = net + 35.91m,
                currency = "CZK",
                lines = JsonSerializer.Serialize(new[] { new { narration = "Bolts", quantity = 2m, unitPrice, discountPercent = line, lineTotal = 180m, taxRate = "old:rates:1" } }),
                vat = Vat(net, 35.91m),
                discount = document,
            };
        File.WriteAllText(Path.Combine(_folder, "bills.json"), JsonSerializer.Serialize(new[] { Discounted(20, "D1", 10m), Discounted(21, "D2", 9m), Discounted(22, "D3", 10m, document: 0m), Discounted(23, "D4", 101m), Discounted(24, "D5", 10m, unitPrice: null) }));
        Write("credits");
        var mapping = Mapping.Replace("\"instalments\": { \"column\": \"parts\" }", "\"discountPercent\": { \"column\": \"discount\" }", StringComparison.Ordinal);

        var result = await LoadRunner.RunAsync(host, new LoadRequest { Mapping = LoadMapping.Parse(mapping), Source = new FolderLoadSource(_folder), TenantId = Tenant, Key = Key });

        Assert.Equal(Sorted(["old:bills:23 Eolent.Validation.Invalid", "old:bills:24 Eolent.Validation.Invalid"]), Sorted(result.Rejected.Select(static r => $"{r.LegacyId} {r.Code}")));
        Assert.Equal(
            Sorted(["old:bills:21 Invoicing.Legacy.UnitPriceDiffers lines", "old:bills:22 Invoicing.Legacy.TotalsDiffer grandTotal", "old:bills:22 Invoicing.Legacy.TotalsDiffer totalLines", "old:bills:22 Invoicing.Legacy.TotalsDiffer vat:21"]),
            Sorted(result.Marked.Where(static m => m.Code != "Invoicing.Legacy.SnapshotOfToday").Select(static m => $"{m.LegacyId} {m.Code} {m.Field}")));
        var loaded = (await DocumentsAsync(host)).Single(static d => d.LegacyId == "old:bills:20");
        Assert.Equal((5m, 171m, 206.91m), (loaded.DiscountPercent, loaded.TotalLines!.Value, loaded.GrandTotal!.Value));
        Assert.Equal((10m, 180m), loaded.Lines.Select(static l => (l.DiscountPercent, l.LineTotal)).Single());
        Assert.Equal((9m, 171m), loaded.VatRows.Select(static r => (r.Discount, r.Base)).Single());
    }

    [Fact]
    [Trait("requirement", "G7")]
    public async Task A_load_that_stops_half_way_leaves_the_series_above_the_numbers_it_wrote()
    {
        await using var host = await HostAsync();
        WriteSample();
        // The credit notes cannot be read, after the invoices were written.
        File.WriteAllText(Path.Combine(_folder, "credits.json"), "[{ \"id\": 1, \"seller\": 1, \"bill\": ");

        await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host));

        Assert.Equal(3, (await DocumentsAsync(host)).Count);
        var last = await InScopeAsync(host, async services =>
        {
            var seller = await services.GetRequiredService<Context>().Set<Seller>().AsNoTracking().Include(static s => s.Series).SingleAsync();
            var series = seller.ActiveInvoiceSeries!;
            return await services.GetRequiredService<ISequenceAdmin>().LastAsync(NumberFormat.SequenceKey(seller.Id, series.Id, series.Format, 2025), CancellationToken.None);
        });
        Assert.Equal(4L, last);
    }

    [Fact]
    [Trait("requirement", "G8")]
    public async Task The_check_compares_the_totals_by_seller_year_and_currency()
    {
        await using var host = await HostAsync();
        WriteSample();
        await RunAsync(host);

        var report = await LoadRunner.CheckAsync(host, new LoadCheckRequest { Mapping = LoadMapping.Parse(Mapping), Source = new FolderLoadSource(_folder), TenantId = Tenant });

        using var json = JsonDocument.Parse(report.ToJson());
        var text = json.RootElement.ToString();
        Assert.Equal("failed", report.Verdict);
        // The three rows that were not loaded are the difference of 2025.
        Assert.Contains("old:sellers:1 2024 CZK", text, StringComparison.Ordinal);
        var sums = await InScopeAsync(host, static services => services.GetRequiredService<InvoicingLoading>().TotalsAsync(DocumentTypes.Invoice, CancellationToken.None));
        Assert.Equal(
            ["2024 121", "2025 341"],
            sums.OrderBy(static s => s.Year).Select(static s => string.Create(CultureInfo.InvariantCulture, $"{s.Year} {s.GrandTotal:0.##}")));
    }
}

[Trait("Category", "Database")]
[Trait("Database", "postgresql")]
[Collection("postgresql")]
public sealed class PostgreSqlLoadTests(PostgreSqlFixture server) : LoadContract
{
    protected override string NewDatabase() => server.EmptyConnectionString();

    protected override void UseProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseEolentPostgreSql(connectionString);
}

[Trait("Category", "Database")]
[Trait("Database", "sqlserver")]
[Collection("sqlserver")]
public sealed class SqlServerLoadTests(SqlServerFixture server) : LoadContract
{
    protected override string NewDatabase() => server.EmptyConnectionString();

    protected override void UseProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseEolentSqlServer(connectionString);
}
