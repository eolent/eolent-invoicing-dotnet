using System;
using System.Collections.Generic;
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

/// <summary>PRD L1 to L4 on a real database: the list filters say what the invoice itself says.</summary>
public abstract partial class InvoicingDataContract
{
    private static InvoiceFilter Filter() => new(null, null, null, null, null, null);

    [Fact]
    [Trait("requirement", "L1")]
    [Trait("requirement", "L3")]
    [Trait("requirement", "L4")]
    public async Task The_unpaid_and_overdue_filters_agree_with_the_invoices_and_the_due_date_order_pages_through_ties()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var day = new DateOnly(2026, 11, 20);
        var random = new Random(5);
        for (var i = 0; i < 24; i++)
        {
            // Six due dates, so that the order has ties.
            var (id, _) = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 1).AddDays(i % 6), 10.01m * (i + 1));
            await using var scope = host.CreateAsyncScope();
            var total = 12.11m * (i + 1);
            if (i % 4 != 3)
            {
                var state = (i % 4) switch { 0 => InvoicePaymentStates.Unpaid, 1 => InvoicePaymentStates.PartlyPaid, _ => InvoicePaymentStates.Paid };
                await scope.ServiceProvider.GetRequiredService<IInvoicePaymentState>().UpdateAsync(id, state, i % 4 == 0 ? 0m : random.Next(0, 4000) / 100m, 1, CancellationToken.None);
            }

            if (i % 5 == 0)
            {
                var credited = -Math.Min(total, random.Next(0, 30000) / 100m);
                await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<Invoice>().Where(x => x.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(static x => x.CreditedTotal, credited));
            }
        }

        await using var read = host.CreateAsyncScope();
        var store = read.ServiceProvider.GetRequiredService<IInvoiceStore>();
        var all = (await store.ListAsync(100, null, Filter(), CancellationToken.None)).Items;
        Assert.Equal(24, all.Count);

        async Task SameAsync(InvoiceFilter filter, Func<Invoice, bool> expected)
        {
            var listed = (await store.ListAsync(100, null, filter, CancellationToken.None)).Items;
            Assert.Equal(all.Where(expected).Select(static x => x.Id).Order(), listed.Select(static x => x.Id).Order());
            Assert.Equal(all.Count(expected), await store.CountAsync(filter, CancellationToken.None));
        }

        Assert.Contains(all, static x => x.IsUnpaid);
        Assert.Contains(all, static x => x.PaymentState == InvoicePaymentStates.PartlyPaid && !x.IsUnpaid);
        await SameAsync(Filter() with { Unpaid = true }, static x => x.IsUnpaid);
        await SameAsync(Filter() with { OverdueOn = day }, x => x.IsOverdue(day));
        await SameAsync(Filter() with { PaymentStates = [PaymentStates.Unknown] }, static x => x.PaymentState is null);
        await SameAsync(Filter() with { PaymentStates = [PaymentStates.Paid, PaymentStates.Unknown] }, static x => x.PaymentState is null or InvoicePaymentStates.Paid);
        await SameAsync(Filter() with { DueFrom = day.AddDays(-4), DueTo = day.AddDays(-2) }, x => x.DueDate >= day.AddDays(-4) && x.DueDate <= day.AddDays(-2));

        foreach (var order in new[] { InvoiceOrder.DueDate, InvoiceOrder.DueDateDescending })
        {
            var seen = new List<Invoice>();
            InvoicePosition? after = null;
            InvoicePage page;
            do
            {
                page = await store.ListAsync(5, after, Filter() with { Order = order }, CancellationToken.None);
                seen.AddRange(page.Items);
                var last = page.Items[^1];
                after = new InvoicePosition(last.CreatedAt, last.Id) { DueDate = last.DueDate };
            }
            while (page.HasMore);

            Assert.Equal(24, seen.Select(static x => x.Id).Distinct().Count());
            var dates = seen.Select(static x => x.DueDate).ToList();
            Assert.Equal(order == InvoiceOrder.DueDate ? dates.Order() : dates.OrderDescending(), dates);
        }
    }
}
