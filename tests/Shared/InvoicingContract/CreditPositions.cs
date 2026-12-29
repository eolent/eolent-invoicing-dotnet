using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.DataContract;

/// <summary>PRD CL1 to CL3 on a real database: the sums the database makes are the sums of the invoices.</summary>
public abstract partial class InvoicingDataContract
{
    [Fact]
    [Trait("requirement", "CL1")]
    [Trait("requirement", "CL2")]
    [Trait("requirement", "CL3")]
    public async Task The_credit_position_adds_up_the_invoices_and_the_customers_term_comes_first()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var day = new DateOnly(2026, 11, 24);

        async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
        {
            await using var scope = host.CreateAsyncScope();
            return await work(scope.ServiceProvider);
        }

        Task<CreditPosition> PositionAsync(Guid? draft = null)
            => InScopeAsync(s => s.GetRequiredService<InvoiceService>().GetCreditPositionAsync(CustomerCompany, draft, CancellationToken.None));

        Task<bool> SettingsAsync(CustomerTerms terms) => InScopeAsync(async s =>
        {
            await s.GetRequiredService<CatalogService>().SetSettingsAsync(CustomerCompany, null, null, terms, CancellationToken.None);
            return true;
        });

        Task<Invoice> DraftAsync(decimal total, CreateInvoice? request = null) => InScopeAsync(async s =>
        {
            var service = s.GetRequiredService<InvoiceService>();
            var draft = await service.CreateAsync(request ?? new CreateInvoice(seller, CustomerCompany, day), CancellationToken.None);
            await service.AddLineAsync(draft, new CreateLine(rate, "Work", LineTotal: total), CancellationToken.None);
            return draft;
        });

        Assert.Null((await PositionAsync()).CreditLimit);

        var random = new Random(9);
        var open = 0m;
        var unknown = 0m;
        for (var i = 0; i < 16; i++)
        {
            var (id, _) = await ConfirmOneAsync(host, seller, rate, day, (random.Next(1, 500000) / 100m) + 100m);
            var total = await InScopeAsync(async s => (await s.GetRequiredService<InvoiceService>().GetRequiredAsync(id, CancellationToken.None)).GrandTotal!.Value);
            var credited = i % 3 == 0 ? random.Next(1, 5000) / 100m : 0m;
            await InScopeAsync(async s => await s.GetRequiredService<EolentDbContext>().Set<Invoice>().Where(x => x.Id == id).ExecuteUpdateAsync(u => u.SetProperty(static x => x.CreditedTotal, -credited)));
            if (i % 4 == 3)
            {
                unknown += total - credited;
                continue;
            }

            var state = (i % 4) switch { 0 => InvoicePaymentStates.Unpaid, 1 => InvoicePaymentStates.PartlyPaid, _ => InvoicePaymentStates.Paid };
            var paid = i % 4 == 0 ? 0m : random.Next(0, 20000) / 100m;
            await InScopeAsync(s => s.GetRequiredService<IInvoicePaymentState>().UpdateAsync(id, state, paid, 1, CancellationToken.None));
            if (state != InvoicePaymentStates.Paid)
            {
                open += Math.Max(0m, total - credited - paid);
            }
        }

        // Another currency is told, not added.
        await InScopeAsync(async s =>
        {
            var service = s.GetRequiredService<InvoiceService>();
            var draft = await service.CreateAsync(new CreateInvoice(seller, CustomerCompany, day, "EUR", ConversionRate: 25m), CancellationToken.None);
            await service.AddLineAsync(draft, new CreateLine(rate, "Work", LineTotal: 10m), CancellationToken.None);
            var before = await s.GetRequiredService<IInvoiceStore>().GetCreditFiguresAsync(CustomerCompany, "CZK", CancellationToken.None);
            Assert.False(before.OtherCurrencies);
            await service.ConfirmAsync(draft, CancellationToken.None);
            return true;
        });

        var pending = await DraftAsync(100m);
        await SettingsAsync(new CustomerTerms(45, open + 121m, "CZK"));
        var position = await PositionAsync();
        Assert.Equal((open + 121m, "CZK", open, unknown, true, false), (position.CreditLimit, position.Currency, position.OpenAmount, position.UnknownAmount, position.OtherCurrencies, position.Exceeded));

        // With the draft it is at the limit and not above it, and one cent above with a cent less of limit.
        Assert.False((await PositionAsync(pending.Id)).Exceeded);
        await SettingsAsync(new CustomerTerms(45, open + 120.99m, "CZK"));
        Assert.True((await PositionAsync(pending.Id)).Exceeded);
        Assert.False((await PositionAsync()).Exceeded);

        // The customer's term comes before the seller's 14 days; a term or a due date of the request comes first; drafts that exist keep theirs.
        Assert.Equal((14, day.AddDays(14)), (pending.PaymentTermDays, pending.DueDate));
        var own = await DraftAsync(1m);
        Assert.Equal((45, day.AddDays(45)), (own.PaymentTermDays, own.DueDate));
        var asked = await DraftAsync(1m, new CreateInvoice(seller, CustomerCompany, day, PaymentTermDays: 7));
        Assert.Equal((7, day.AddDays(7)), (asked.PaymentTermDays, asked.DueDate));
        var due = await DraftAsync(1m, new CreateInvoice(seller, CustomerCompany, day, DueDate: day.AddDays(3)));
        Assert.Equal(day.AddDays(3), due.DueDate);

        // Nothing is refused because of the limit.
        await InScopeAsync(async s =>
        {
            var service = s.GetRequiredService<InvoiceService>();
            await service.ConfirmAsync(await service.GetRequiredAsync(pending.Id, CancellationToken.None), CancellationToken.None);
            return true;
        });
        Assert.True((await PositionAsync()).UnknownAmount > unknown);
    }
}
