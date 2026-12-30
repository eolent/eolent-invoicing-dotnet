using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Eolent.Invoicing.DataContract;
using Eolent.Audit.Infrastructure;
using Eolent.Files.Infrastructure;
using Eolent.Invoicing.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.PostgreSql;
using Eolent.Kernel.Data.SqlServer;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing.Data.PostgreSql;
using Eolent.Kernel.Testing.Data.SqlServer;
using Eolent.Mail.Infrastructure;
using Eolent.Parties.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Invoicing.Tests;

// The data contract of the module (tests/Shared/InvoicingContract) on each tier 1 database, through the kernel's test packages: one server in Docker per run, a database per test whose schema
// is built from the module's model. Every class here carries the trait Category=Database, so the build job leaves them out, and the trait Database=<name>, which the data jobs select by.

/// <summary>The context that builds the schema of a test database: the kernel's context with the models of Parties (from its package) and Invoicing, the modules the contract's host installs. The application owns the migrations; the tests build the schema from the model.</summary>
public sealed class SchemaContext(DbContextOptions<SchemaContext> options, IEnumerable<IModuleModel> models)
    : EolentDbContext(options, new AmbientTenantContext(), null, models);

/// <summary>One PostgreSQL server for all tests of the collection.</summary>
public sealed class PostgreSqlFixture : IAsyncLifetime, IAsyncDisposable
{
    private readonly PostgreSqlTestServer _server = new();

    public Task InitializeAsync() => _server.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    ValueTask IAsyncDisposable.DisposeAsync() => _server.DisposeAsync();

    /// <summary>The connection string of a new database with nothing in it.</summary>
    public string EmptyConnectionString() => _server.EmptyDatabase(Guid.NewGuid().ToString("N"));

    /// <summary>The connection string of the database for <paramref name="name"/>; the database and the schema of the model are created on first use.</summary>
    public string ConnectionString(string name) => _server.Database(name, static connectionString =>
    {
        var builder = new DbContextOptionsBuilder<SchemaContext>();
        builder.UseEolentPostgreSql(connectionString);
        using var context = new SchemaContext(builder.Options, [new PartiesModel(), new InvoicingModel(), new MailModel(), new FilesModel(), new AuditModel()]);
        context.Database.EnsureCreated();
    });
}

/// <summary>
/// One SQL Server for all tests of the collection. It runs the Developer edition of the Microsoft image with <c>ACCEPT_EULA=Y</c>: running these tests accepts Microsoft's licence terms for that
/// image, on the machine or CI runner that runs them.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime, IAsyncDisposable
{
    private readonly SqlServerTestServer _server = new();

    public Task InitializeAsync() => _server.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    ValueTask IAsyncDisposable.DisposeAsync() => _server.DisposeAsync();

    /// <summary>The connection string of a new database with nothing in it.</summary>
    public string EmptyConnectionString() => _server.EmptyDatabase(Guid.NewGuid().ToString("N"));

    /// <summary>The connection string of the database for <paramref name="name"/>; the database and the schema of the model are created on first use.</summary>
    public string ConnectionString(string name) => _server.Database(name, static connectionString =>
    {
        var builder = new DbContextOptionsBuilder<SchemaContext>();
        builder.UseEolentSqlServer(connectionString);
        using var context = new SchemaContext(builder.Options, [new PartiesModel(), new InvoicingModel(), new MailModel(), new FilesModel(), new AuditModel()]);
        context.Database.EnsureCreated();
    });
}

[CollectionDefinition("postgresql")]
public sealed class PostgreSqlTestGroup : ICollectionFixture<PostgreSqlFixture>
{
}

[CollectionDefinition("sqlserver")]
public sealed class SqlServerTestGroup : ICollectionFixture<SqlServerFixture>
{
}

/// <summary>What the database does for the Invoicing module on a real PostgreSQL: gap-free numbers from the platform's sequence, unique numbers, the shape of a confirmed invoice.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
[Trait("Database", "postgresql")]
public sealed class PostgreSqlInvoicingTests(PostgreSqlFixture fixture) : InvoicingDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>What the database does for the Invoicing module on a real SQL Server: gap-free numbers from the platform's sequence, unique numbers, the shape of a confirmed invoice.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
[Trait("Database", "sqlserver")]
public sealed class SqlServerInvoicingTests(SqlServerFixture fixture) : InvoicingDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}

/// <summary>The import of products and prices on a real PostgreSql: it needs transactions and savepoints, which the in-memory provider has not.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
[Trait("Database", "postgresql")]
public sealed class PostgreSqlImportTests(PostgreSqlFixture fixture) : ImportContract
{
    protected override Action<DbContextOptionsBuilder> Database()
    {
        var connectionString = fixture.EmptyConnectionString();
        return builder => builder.UseEolentPostgreSql(connectionString);
    }
}

/// <summary>The import of products and prices on a real SqlServer: it needs transactions and savepoints, which the in-memory provider has not.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
[Trait("Database", "sqlserver")]
public sealed class SqlServerImportTests(SqlServerFixture fixture) : ImportContract
{
    protected override Action<DbContextOptionsBuilder> Database()
    {
        var connectionString = fixture.EmptyConnectionString();
        return builder => builder.UseEolentSqlServer(connectionString);
    }
}
