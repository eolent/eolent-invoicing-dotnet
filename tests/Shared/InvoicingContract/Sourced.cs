using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.DataContract;

/// <summary>PRD O1 to O6 on a real database: the draft another module asks for in its own unit of work.</summary>
public abstract partial class InvoicingDataContract
{
    private static SourcedInvoiceRequest Order(Guid seller, Guid rate, string id, params SourcedInvoiceLine[] lines)
        => new(new InvoiceSource("Sales", "order", id, "SO-" + id), seller, CustomerCompany, lines.Length > 0 ? lines : [new SourcedInvoiceLine("Goods", 2m, rate, 50m)]) { IssueDate = new DateOnly(2026, 11, 24) };

    // What the caller does: ask for the draft and commit its own unit of work.
    private static async Task<SourcedInvoice> OrderAsync(ServiceProvider host, SourcedInvoiceRequest request)
    {
        await using var scope = host.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<ISourcedInvoices>().CreateDraftAsync(request, CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        return created;
    }

    private static async Task<(int Invoices, int Lines, int Events)> CountRowsAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
        var events = (await context.Outbox.AsNoTracking().ToListAsync()).Count(static r => r.Json.Contains("invoicing.invoice.created", StringComparison.Ordinal));
        return (await context.Set<Invoice>().CountAsync(), await context.Set<InvoiceLine>().CountAsync(), events);
    }

    [Fact]
    [Trait("requirement", "O1")]
    [Trait("requirement", "O2")]
    [Trait("requirement", "O5")]
    [Trait("requirement", "O6")]
    public async Task A_source_has_one_invoice_and_is_free_again_when_its_draft_is_deleted()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);

        var first = await OrderAsync(host, Order(seller, rate, "A-1"));
        Assert.Equal(("draft", null), (first.Status, first.DocumentNumber));
        var rows = await CountRowsAsync(host);
        Assert.Equal((1, 1, 1), rows);

        // A repeat changes and publishes nothing, whatever it says.
        Assert.Equal(first, await OrderAsync(host, Order(Guid.NewGuid(), rate, "A-1")));
        Assert.Equal(rows, await CountRowsAsync(host));

        // The identifier is exact: another case is another source, also where the database compares text without case.
        Assert.NotEqual(first.Id, (await OrderAsync(host, Order(seller, rate, "a-1"))).Id);

        await using (var scope = host.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
            var draft = await service.GetRequiredAsync(first.Id, CancellationToken.None);
            Assert.Equal(("Sales", "order", "A-1", "SO-A-1"), (draft.SourceModule, draft.SourceType, draft.SourceId, draft.SourceLabel));
            await service.ConfirmAsync(draft, CancellationToken.None);
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var sources = scope.ServiceProvider.GetRequiredService<ISourcedInvoices>();
            var found = await sources.FindBySourceAsync("Sales", "order", "A-1", CancellationToken.None);
            Assert.Equal((first.Id, "confirmed"), (found!.Id, found.Status));
            Assert.NotNull(found.DocumentNumber);
            Assert.Null(await sources.FindBySourceAsync("Sales", "order", "A-2", CancellationToken.None));
            var info = await scope.ServiceProvider.GetRequiredService<IInvoiceLookup>().GetAsync(first.Id, CancellationToken.None);
            Assert.Equal(new InvoiceSource("Sales", "order", "A-1", "SO-A-1"), info!.Source);
            var copy = await scope.ServiceProvider.GetRequiredService<InvoiceService>().DuplicateAsync(await scope.ServiceProvider.GetRequiredService<InvoiceService>().GetRequiredAsync(first.Id, CancellationToken.None), CancellationToken.None);
            Assert.Null(copy.SourceId);
            Assert.Null(copy.SourceKey);
        }

        // Another tenant knows nothing of it.
        using (AmbientTenantContext.Use(TenantB))
        {
            await using var scope = host.CreateAsyncScope();
            Assert.Null(await scope.ServiceProvider.GetRequiredService<ISourcedInvoices>().FindBySourceAsync("Sales", "order", "A-1", CancellationToken.None));
        }

        var second = await OrderAsync(host, Order(seller, rate, "B-1"));
        await using (var scope = host.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
            await service.DeleteDraftAsync(await service.GetRequiredAsync(second.Id, CancellationToken.None), CancellationToken.None);
        }

        Assert.NotEqual(second.Id, (await OrderAsync(host, Order(seller, rate, "B-1"))).Id);
    }

    [Fact]
    [Trait("requirement", "O2")]
    [Trait("requirement", "O3")]
    public async Task The_draft_is_saved_with_the_caller_or_not_at_all_and_two_calls_at_once_create_one()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);

        // The caller does not commit.
        await using (var scope = host.CreateAsyncScope())
        {
            var sources = scope.ServiceProvider.GetRequiredService<ISourcedInvoices>();
            var created = await sources.CreateDraftAsync(Order(seller, rate, "1"), CancellationToken.None);
            Assert.Equal(created, await sources.CreateDraftAsync(Order(seller, rate, "1"), CancellationToken.None));
        }

        Assert.Equal((0, 0, 0), await CountRowsAsync(host));

        // The caller's own change fails: nothing of either is saved.
        await using (var scope = host.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISourcedInvoices>().CreateDraftAsync(Order(seller, rate, "1"), CancellationToken.None);
            scope.ServiceProvider.GetRequiredService<ITaxRateStore>().Add(new TaxRate { Id = Guid.CreateVersion7(), Name = "Standard", RatePercent = 21m });
            await Assert.ThrowsAsync<UniqueViolationException>(() => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));
        }

        Assert.Equal((0, 0, 0), await CountRowsAsync(host));

        // A refusal leaves nothing behind, even when the caller commits.
        await using (var scope = host.CreateAsyncScope())
        {
            var bad = Order(seller, rate, "1", new SourcedInvoiceLine("Goods", 1m, rate, 10m), new SourcedInvoiceLine("Goods", 1m, Guid.NewGuid(), 10m));
            var error = await Assert.ThrowsAsync<EolentValidationException>(() => scope.ServiceProvider.GetRequiredService<ISourcedInvoices>().CreateDraftAsync(bad, CancellationToken.None));
            Assert.Equal(("Invoicing.Line.TaxRateNotFound", "/lines/1/taxRateId"), (error.Items.Single().Code, error.Items.Single().BodyPath));
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        Assert.Equal((0, 0, 0), await CountRowsAsync(host));

        // Two callers at once: both pass the check, one commit wins, and the loser's repeat finds the winner's invoice.
        await using var one = host.CreateAsyncScope();
        await using var two = host.CreateAsyncScope();
        var a = await one.ServiceProvider.GetRequiredService<ISourcedInvoices>().CreateDraftAsync(Order(seller, rate, "1"), CancellationToken.None);
        var b = await two.ServiceProvider.GetRequiredService<ISourcedInvoices>().CreateDraftAsync(Order(seller, rate, "1"), CancellationToken.None);
        Assert.NotEqual(a.Id, b.Id);
        await one.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        await Assert.ThrowsAsync<UniqueViolationException>(() => two.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));
        Assert.Equal(a.Id, (await OrderAsync(host, Order(seller, rate, "1"))).Id);
        Assert.Equal((1, 1, 1), await CountRowsAsync(host));
    }

    [Fact]
    [Trait("requirement", "O4")]
    public async Task A_price_is_never_silently_replaced_and_an_agreed_price_is_kept_until_a_user_changes_it()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        Guid product;
        await using (var scope = host.CreateAsyncScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogService>();
            var piece = await catalog.CreateUnitAsync("piece", CancellationToken.None);
            product = (await catalog.CreateProductAsync("Widget", "W-1", piece.Id, CancellationToken.None)).Id;
            var customers = await catalog.CreateGroupAsync("Retail", CancellationToken.None);
            await catalog.SetSettingsAsync(CustomerCompany, customers.Id, null, CancellationToken.None);
            var list = await catalog.CreatePriceListAsync("General", customers.Id, null, null, CancellationToken.None);
            await catalog.CreatePriceAsync(list.Id, product, "CZK", 80m, CancellationToken.None);
        }

        async Task RefusedAsync(SourcedInvoiceLine line, string code, string field)
        {
            var error = await Assert.ThrowsAsync<EolentValidationException>(() => OrderAsync(host, Order(seller, rate, "P", line)));
            Assert.Equal((code, "/lines/0/" + field), (error.Items.Single().Code, error.Items.Single().BodyPath));
        }

        await RefusedAsync(new SourcedInvoiceLine("W", 3m, rate, 75m, ProductId: product), "Invoicing.Line.PriceDiffers", "unitPrice");
        await RefusedAsync(new SourcedInvoiceLine("W", 3m, rate, LineTotal: 200m, ProductId: product), "Invoicing.Line.PriceDiffers", "lineTotal");
        await RefusedAsync(new SourcedInvoiceLine("W", 3m, rate, LineTotal: 240m, ProductId: product, AgreedPrice: true), "Invoicing.Line.PriceRequired", "unitPrice");
        await RefusedAsync(new SourcedInvoiceLine("W", 3m, rate), "Invoicing.Line.PriceRequired", "unitPrice");

        var listed = await OrderAsync(host, Order(seller, rate, "L", new SourcedInvoiceLine("W", 3m, rate, ProductId: product)));
        var agreed = await OrderAsync(host, Order(seller, rate, "G", new SourcedInvoiceLine("W", 3m, rate, 75m, ProductId: product, AgreedPrice: true)));

        async Task WithDraftAsync(Guid id, Func<InvoiceService, Invoice, Task> action)
        {
            await using var scope = host.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
            await action(service, await service.GetRequiredAsync(id, CancellationToken.None));
        }

        static Patch Body(string json, string[] names, string[] numbers)
            => Patch.Read(System.Text.Json.JsonDocument.Parse(json).RootElement, names, null, numbers);

        await WithDraftAsync(listed.Id, static (_, draft) =>
        {
            Assert.Equal((80m, 240m, false), (draft.Lines[0].UnitPrice, draft.Lines[0].LineTotal, draft.Lines[0].AgreedPrice));
            return Task.CompletedTask;
        });
        await WithDraftAsync(agreed.Id, async (service, draft) =>
        {
            Assert.Equal((75m, 225m, true), (draft.Lines[0].UnitPrice, draft.Lines[0].LineTotal, draft.Lines[0].AgreedPrice));
            var currency = await Assert.ThrowsAsync<EolentValidationException>(() => service.UpdateAsync(draft, Body("""{ "currency": "EUR", "conversionRate": 25 }""", ["currency", "conversionRate"], ["conversionRate"]), CancellationToken.None));
            Assert.Equal("Invoicing.Line.PriceRequired", currency.Items.Single().Code);

            // Neither a new tax point date nor another quantity asks the price list.
            await service.UpdateAsync(draft, Body("""{ "taxPointDate": "2026-11-01" }""", ["taxPointDate"], []), CancellationToken.None);
            await service.UpdateLineAsync(draft, draft.Lines[0].Id, Body("""{ "quantity": 4 }""", ["quantity"], ["quantity"]), CancellationToken.None);
            Assert.Equal((75m, 300m, true), (draft.Lines[0].UnitPrice, draft.Lines[0].LineTotal, draft.Lines[0].AgreedPrice));
        });
        await WithDraftAsync(agreed.Id, async (service, draft) =>
        {
            // Confirming does not refuse an agreed price that differs from the list.
            await service.ConfirmAsync(draft, CancellationToken.None);
            Assert.Equal(363m, draft.GrandTotal);
        });

        var changed = await OrderAsync(host, Order(seller, rate, "C", new SourcedInvoiceLine("W", 3m, rate, 75m, ProductId: product, AgreedPrice: true)));
        await WithDraftAsync(changed.Id, async (service, draft) =>
        {
            await service.UpdateLineAsync(draft, draft.Lines[0].Id, Body("""{ "unitPrice": 70 }""", ["unitPrice"], ["unitPrice"]), CancellationToken.None);
            Assert.Equal((80m, 240m, false), (draft.Lines[0].UnitPrice, draft.Lines[0].LineTotal, draft.Lines[0].AgreedPrice));
        });

        await using var other = host.CreateAsyncScope();
        var source = await other.ServiceProvider.GetRequiredService<InvoiceService>().GetRequiredAsync(agreed.Id, CancellationToken.None);
        var copy = await other.ServiceProvider.GetRequiredService<InvoiceService>().DuplicateAsync(source, CancellationToken.None);
        Assert.Equal((80m, false), (copy.Lines[0].UnitPrice, copy.Lines[0].AgreedPrice));
    }
}
