using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.DataContract;

/// <summary>PRD S3 (two writes happen whole) and X4 (a race past a uniqueness check is a conflict) on a real database.</summary>
public abstract partial class InvoicingDataContract
{
    // Watches the commands of a host: it fails, or runs something once, before the first command that writes what it is asked to.
    private sealed class Commands : DbCommandInterceptor
    {
        private string? _statement;
        private Func<Task>? _action;

        public void Before(string statement, Func<Task> action) => (_statement, _action) = (statement, action);

        public void FailOn(string statement) => Before(statement, static () => throw new InvalidOperationException("The write failed."));

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await RunAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await RunAsync(command);
            return result;
        }

        private async Task RunAsync(DbCommand command)
        {
            var text = command.CommandText.Replace("\"", string.Empty, StringComparison.Ordinal).Replace("[", string.Empty, StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal);
            if (_statement is { } statement && text.Contains(statement, StringComparison.OrdinalIgnoreCase))
            {
                var action = _action!;
                (_statement, _action) = (null, null);
                await action();
            }
        }
    }

    private static async Task<Seller> ReadSellerAsync(ServiceProvider host, Guid id)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SellerService>().GetRequiredAsync(id, CancellationToken.None);
    }

    private static async Task WithSellerAsync(ServiceProvider host, Guid id, Func<SellerService, Seller, Task> action)
    {
        await using var scope = host.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SellerService>();
        await action(service, await service.GetRequiredAsync(id, CancellationToken.None));
    }

    private static string Accounts(Seller seller) => string.Join(", ", seller.BankAccounts.OrderBy(static a => a.Name, StringComparer.Ordinal).Select(static a => a.Name + (a.IsDefault ? "*" : string.Empty)));

    [Fact]
    [Trait("requirement", "S3")]
    public async Task A_series_is_replaced_whole_or_not_at_all()
    {
        var database = Guid.NewGuid().ToString();
        var commands = new Commands();
        using var host = Host(database, commands);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, _) = await SetUpAsync(host);

        commands.FailOn("INSERT INTO invoicing_number_series");
        await Assert.ThrowsAnyAsync<Exception>(() => WithSellerAsync(host, seller, static (s, x) => s.AddSeriesAsync(x, new CreateSeries("B{counter:000}", 1), CancellationToken.None)));
        var series = Assert.Single((await ReadSellerAsync(host, seller)).Series);
        Assert.True(series.IsActive);

        await WithSellerAsync(host, seller, static (s, x) => s.AddSeriesAsync(x, new CreateSeries("B{counter:000}", 1), CancellationToken.None));
        Assert.Equal("B{counter:000}", (await ReadSellerAsync(host, seller)).ActiveInvoiceSeries!.Format);
        Assert.Equal(2, (await ReadSellerAsync(host, seller)).Series.Count);
    }

    [Fact]
    [Trait("requirement", "S3")]
    public async Task A_dropped_connection_in_a_whole_write_asks_the_client_to_try_again()
    {
        var database = Guid.NewGuid().ToString();
        var commands = new Commands();
        using var host = Host(database, commands);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, _) = await SetUpAsync(host);

        // The providers take a time-out for a failure that may pass and would run the work again, which it cannot be.
        commands.Before("INSERT INTO invoicing_number_series", static () => throw new TimeoutException("The connection was lost."));
        var refused = await Assert.ThrowsAsync<EolentUnavailableException>(() => WithSellerAsync(host, seller, static (s, x) => s.AddSeriesAsync(x, new CreateSeries("B{counter:000}", 1), CancellationToken.None)));
        Assert.NotNull(refused.InnerException);
        Assert.True(Assert.Single((await ReadSellerAsync(host, seller)).Series).IsActive);
    }

    [Fact]
    [Trait("requirement", "S3")]
    public async Task The_default_bank_account_is_added_chosen_and_removed_whole_or_not_at_all()
    {
        var database = Guid.NewGuid().ToString();
        var commands = new Commands();
        using var host = Host(database, commands);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, _) = await SetUpAsync(host);
        Task AddAsync(string name, bool isDefault) => WithSellerAsync(host, seller, (s, x) => s.AddBankAccountAsync(x, new CreateBankAccount(name, null, null, "1/0100", isDefault), CancellationToken.None));
        async Task<Guid> IdAsync(string name) => (await ReadSellerAsync(host, seller)).BankAccounts.Single(a => a.Name == name).Id;

        await AddAsync("A", false);
        commands.FailOn("INSERT INTO invoicing_seller_bank_account");
        await Assert.ThrowsAnyAsync<Exception>(() => AddAsync("B", true));
        Assert.Equal("A*", Accounts(await ReadSellerAsync(host, seller)));
        await AddAsync("B", true);
        Assert.Equal("A, B*", Accounts(await ReadSellerAsync(host, seller)));

        var first = await IdAsync("A");
        commands.FailOn("UPDATE invoicing_seller_bank_account");
        await Assert.ThrowsAnyAsync<Exception>(() => WithSellerAsync(host, seller, (s, x) => s.MakeDefaultAsync(x, first, CancellationToken.None)));
        Assert.Equal("A, B*", Accounts(await ReadSellerAsync(host, seller)));
        await WithSellerAsync(host, seller, (s, x) => s.MakeDefaultAsync(x, first, CancellationToken.None));
        Assert.Equal("A*, B", Accounts(await ReadSellerAsync(host, seller)));

        commands.FailOn("UPDATE invoicing_seller_bank_account");
        await Assert.ThrowsAnyAsync<Exception>(() => WithSellerAsync(host, seller, (s, x) => s.RemoveBankAccountAsync(x, first, false, CancellationToken.None)));
        Assert.Equal("A*, B", Accounts(await ReadSellerAsync(host, seller)));
        await WithSellerAsync(host, seller, (s, x) => s.RemoveBankAccountAsync(x, first, false, CancellationToken.None));
        Assert.Equal("B*", Accounts(await ReadSellerAsync(host, seller)));
    }

    [Fact]
    [Trait("requirement", "X4")]
    public async Task A_request_that_loses_a_race_past_a_uniqueness_check_is_a_conflict()
    {
        var database = Guid.NewGuid().ToString();
        var commands = new Commands();
        using var winner = Host(database);
        using var loser = Host(database, commands);
        using var tenant = AmbientTenantContext.Use(TenantA);

        async Task LosesAsync(string table, Func<IServiceProvider, Task> request)
        {
            // The winner saves the same thing after the loser has checked and before it writes.
            commands.Before("INSERT INTO " + table, async () =>
            {
                await using var other = winner.CreateAsyncScope();
                await request(other.ServiceProvider);
            });
            await using var scope = loser.CreateAsyncScope();
            var error = await Assert.ThrowsAsync<EolentException>(() => request(scope.ServiceProvider));
            Assert.Equal(("Invoicing.Request.Conflict", 409), (error.Code, error.Status));
        }

        await LosesAsync("invoicing_tax_rate", static s => s.GetRequiredService<TaxRateService>().CreateAsync(new CreateTaxRate("Standard", 21m), CancellationToken.None));
        await LosesAsync("invoicing_unit", static s => s.GetRequiredService<CatalogService>().CreateUnitAsync("piece", CancellationToken.None));
        await LosesAsync("invoicing_seller", static s => s.GetRequiredService<SellerService>().CreateAsync(new CreateSeller(SellerCompany, "CZK"), CancellationToken.None));
        await LosesAsync("invoicing_customer_settings", static s => s.GetRequiredService<CatalogService>().SetSettingsAsync(CustomerCompany, null, "billing@example.test", CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "X4")]
    public async Task Many_registrations_of_one_seller_at_once_give_one_seller_and_expected_errors()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var inner = AmbientTenantContext.Use(TenantA);
            await using var scope = host.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<SellerService>().CreateAsync(new CreateSeller(SellerCompany, "CZK"), CancellationToken.None);
                return "created";
            }
            catch (EolentValidationException e)
            {
                return e.Items.Single().Code;
            }
            catch (EolentException e)
            {
                return e.Code;
            }
        }));
        Assert.Single(results, static r => r == "created");
        Assert.All(results, static r => Assert.True(r is "created" or "Invoicing.Seller.AlreadyRegistered" or "Invoicing.Request.Conflict", r));
    }
}
