using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.DataContract;

/// <summary>PRD IP1 to IP4 on a real database.</summary>
public abstract partial class InvoicingDataContract
{
    [Fact]
    [Trait("requirement", "IP1")]
    [Trait("requirement", "IP2")]
    [Trait("requirement", "IP3")]
    [Trait("requirement", "IP4")]
    [Trait("requirement", "IP5")]
    public async Task Instalments_are_set_as_a_whole_confirmed_when_they_add_up_and_drive_the_overdue_filter()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var issue = new DateOnly(2026, 11, 2);

        async Task WithAsync(Guid id, Func<InvoiceService, Invoice, Task> action)
        {
            await using var scope = host.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
            await action(service, await service.GetRequiredAsync(id, CancellationToken.None));
        }

        Guid id;
        await using (var scope = host.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
            var draft = await service.CreateAsync(new CreateInvoice(seller, CustomerCompany, issue), CancellationToken.None);
            await service.AddLineAsync(draft, new CreateLine(rate, "Work", LineTotal: 100m), CancellationToken.None);
            id = draft.Id;
        }

        InstalmentRequest On(int days, decimal amount) => new(issue.AddDays(days), amount);
        Task SetAsync(params InstalmentRequest[] set) => WithAsync(id, (s, i) => s.SetInstalmentsAsync(i, set, CancellationToken.None));
        string Show(Invoice invoice) => string.Join(" ", invoice.Instalments.OrderBy(static i => i.DueDate).Select(i => FormattableString.Invariant($"{i.DueDate.DayNumber - invoice.IssueDate.DayNumber}:{i.Amount:0.00}")));

        await SetAsync(On(30, 50m), On(60, 50m));
        // Replaced as a whole: one day stays with another amount, one goes, one comes.
        await SetAsync(On(30, 40m), On(45, 41m), On(90, 39m));
        await WithAsync(id, (_, invoice) =>
        {
            Assert.Equal("30:40.00 45:41.00 90:39.00", Show(invoice));
            Assert.Equal(issue.AddDays(90), invoice.DueDate);
            return Task.CompletedTask;
        });

        await WithAsync(id, async (service, invoice) =>
        {
            var sum = await Assert.ThrowsAsync<EolentValidationException>(() => service.ConfirmAsync(invoice, CancellationToken.None));
            Assert.Equal("Invoicing.Invoice.InstalmentsDoNotAddUp", sum.Items.Single().Code);
        });
        await SetAsync(On(30, 40.34m), On(45, 40.33m), On(90, 40.33m));
        await WithAsync(id, (service, invoice) => service.ConfirmAsync(invoice, CancellationToken.None));
        await Assert.ThrowsAsync<EolentException>(() => SetAsync());

        // Before the first date nothing is overdue; after it what is not covered is.
        await using (var scope = host.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IInvoicePaymentState>().UpdateAsync(id, InvoicePaymentStates.PartlyPaid, 40.34m, 1, CancellationToken.None);
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IInvoiceStore>();
            var invoice = (await store.GetAsync(id, CancellationToken.None))!;
            foreach (var days in new[] { 0, 30, 31, 45, 46, 90, 91, 200 })
            {
                var day = issue.AddDays(days);
                var listed = (await store.ListAsync(10, null, Filter() with { OverdueOn = day }, CancellationToken.None)).Items;
                Assert.Equal(invoice.IsOverdue(day), listed.Count == 1);
                Assert.Equal(days >= 46, invoice.IsOverdue(day));
            }

            Assert.Equal((40.33m, issue.AddDays(90)), (invoice.AmountDue(issue.AddDays(46)), invoice.NextDueDate(issue.AddDays(46))));
            var info = await scope.ServiceProvider.GetRequiredService<IInvoiceLookup>().GetAsync(id, CancellationToken.None);
            Assert.Equal([new InvoiceInstalmentInfo(issue.AddDays(30), 40.34m), new InvoiceInstalmentInfo(issue.AddDays(45), 40.33m), new InvoiceInstalmentInfo(issue.AddDays(90), 40.33m)], info!.Instalments);
            Assert.Equal(3, (await store.ListAsync(10, null, Filter(), CancellationToken.None)).Items.Single().Instalments.Count);
        }

        // A duplicate has the same amounts, the days moved with the issue date; deleting it deletes them.
        await using (var scope = host.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
            var copy = await service.DuplicateAsync(await service.GetRequiredAsync(id, CancellationToken.None), CancellationToken.None);
            Assert.Equal("30:40.34 45:40.33 90:40.33", Show(copy));
            Assert.Equal(copy.IssueDate.AddDays(90), copy.DueDate);
            var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
            Assert.Equal(6, await context.Set<InvoiceInstalment>().CountAsync());
            await service.DeleteDraftAsync(copy, CancellationToken.None);
            Assert.Equal(3, await context.Set<InvoiceInstalment>().CountAsync());

            // One instalment per invoice and day, whatever writes it.
            context.Set<InvoiceInstalment>().Add(new InvoiceInstalment { Id = Guid.CreateVersion7(), InvoiceId = id, DueDate = issue.AddDays(30), Amount = 1m });
            await Assert.ThrowsAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => scope.ServiceProvider.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None));
        }
    }
}
