using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Kernel.Data;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.DataContract;

/// <summary>
/// What an application's migration does to rows that exist: the new columns are taken out of a database with a confirmed invoice in it and added again as the model declares them, with the DDL EF generates for a
/// migration. The invoice keeps its figures.
/// </summary>
public abstract partial class InvoicingDataContract
{
    private static readonly (string Table, string[] Columns, string[] Indexed)[] Added =
    [
        ("invoicing_invoice", ["SourceModule", "SourceType", "SourceId", "SourceLabel", "SourceKey", "DiscountPercent"], ["SourceKey"]),
        ("invoicing_invoice_line", ["AgreedPrice", "DiscountPercent"], []),
        ("invoicing_invoice_vat_row", ["Discount"], []),
        ("invoicing_customer_settings", ["PaymentTermDays", "CreditLimit", "CreditCurrency"], []),
    ];

    private static async Task RunAsync(DbContext context, IReadOnlyList<MigrationOperation> operations)
    {
        var model = context.GetService<IDesignTimeModel>().Model;
        foreach (var command in context.GetService<IMigrationsSqlGenerator>().Generate(operations, model))
        {
            await context.Database.ExecuteSqlRawAsync(command.CommandText);
        }
    }

    // Takes the columns of the list out of the database and puts them back, as the migration of an application that had none of them would.
    private static async Task UpgradeAsync(DbContext context)
    {
        var model = context.GetService<IDesignTimeModel>().Model;
        var creation = context.GetService<IMigrationsModelDiffer>().GetDifferences(null, model.GetRelationalModel()).OfType<CreateTableOperation>().ToList();
        foreach (var (table, columns, indexed) in Added)
        {
            var declared = creation.Single(t => t.Name == table);
            var indexes = context.GetService<IMigrationsModelDiffer>().GetDifferences(null, model.GetRelationalModel()).OfType<CreateIndexOperation>()
                .Where(i => i.Table == table && i.Columns.Intersect(indexed).Any()).ToList();
            await RunAsync(context, [.. indexes.Select(i => new DropIndexOperation { Table = table, Name = i.Name })]);
            await RunAsync(context, [.. columns.Select(c => new DropColumnOperation { Table = table, Name = c })]);
            await RunAsync(context, [.. columns.Select(c => declared.Columns.Single(x => x.Name == c))]);
            await RunAsync(context, indexes);
        }
    }

    [Fact]
    [Trait("requirement", "G3")]
    [Trait("requirement", "DC6")]
    public async Task An_upgraded_database_keeps_the_figures_of_its_invoices()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var (id, number) = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24), 1234.56m);
        await using (var scope = host.CreateAsyncScope())
        {
            await UpgradeAsync(scope.ServiceProvider.GetRequiredService<EolentDbContext>());
        }

        await using var read = host.CreateAsyncScope();
        var invoice = await read.ServiceProvider.GetRequiredService<InvoiceService>().GetRequiredAsync(id, CancellationToken.None);
        Assert.Equal((number, 1234.56m, 1493.82m, 0m), (invoice.DocumentNumber, invoice.TotalLines, invoice.GrandTotal, invoice.DiscountPercent));
        Assert.Null(invoice.SourceKey);
        var row = Assert.Single(invoice.VatRows);
        Assert.Equal((1234.56m, 259.26m, 0m), (row.Base, row.Vat, row.Discount));
        var line = Assert.Single(invoice.Lines);
        Assert.Equal((1234.56m, 0m, false), (line.LineTotal, line.DiscountPercent, line.AgreedPrice));

        // What the columns hold now is what new rows hold.
        var (next, _) = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 25));
        Assert.NotEqual(id, next);
    }
}
