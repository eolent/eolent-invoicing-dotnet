# Eolent.Invoicing

The **Invoicing** add-on module of [Eolent](https://github.com/eolent/eolent): sales invoices with sellers, bank accounts and number series, tax rates and VAT per rate, gap-free numbers from the platform's sequence, a frozen snapshot of the parties on a confirmed invoice, credit notes that never take back more than was invoiced, discounts, payment in instalments, unpaid and overdue views, a customer's payment term and credit limit, draft invoices for records of other modules, a catalog with price lists, a print page, and a migration path for invoices from an older system.

It is an add-on, not part of the kernel: it lives in its own repository, has the version of the kernel it is released with, and is built on the released packages of the kernel (`Eolent.Kernel*`, from [eolent-dotnet](https://github.com/eolent/eolent-dotnet)) and of [Parties](https://github.com/eolent/eolent-parties-dotnet), whose companies are the sellers and customers (hub ADR 0013). It uses Parties only through `Eolent.Parties.Contracts` (hub ADR 0009).

## Use it in an application

In an application made with `dotnet new eolent-saas` (or `eolent new`), with the kernel and Parties at the same minor version:

```xml
<!-- Directory.Packages.props -->
<PackageVersion Include="Eolent.Parties" Version="0.2.0-alpha.19" />
<PackageVersion Include="Eolent.Invoicing" Version="0.2.0-alpha.19" />

<!-- the host project -->
<PackageReference Include="Eolent.Parties" />
<PackageReference Include="Eolent.Invoicing" />
```

Then, in the host:

```csharp
using Eolent.Invoicing.Api;
using Eolent.Parties.Api;

modules.AddModule(new PartiesModule()).AddModule(new InvoicingModule());   // inside AddEolent; Invoicing depends on Parties
app.MapEolentParties();
app.MapEolentInvoicing();
```

The modules register their own models, and the application's context takes them from the container (`IEnumerable<IModuleModel>`, as the `HostContext` of `dotnet new eolent-app` does), so there is nothing to pass by hand. A host made from the template already calls `AddEolentListQueries()`, which the list operations need for their cursors; add it to a host that is not. Add a migration (`eolent migrations add AddInvoicing`): the modules ship no migrations, the application owns them. See the [Parties README](https://github.com/eolent/eolent-parties-dotnet#readme) for its own setting. The permissions, settings and operations of Invoicing are in its manifest, [`module.json`](src/Eolent.Invoicing/Eolent.Invoicing.Api/module.json).

| Version of `Eolent.Invoicing` | Kernel (`Eolent.Kernel*`) | Parties (`Eolent.Parties*`) |
|---|---|---|
| `0.2.0-alpha.19` | `>=0.2.0-alpha.19 <0.3.0` | `>=0.2.0-alpha.19 <0.3.0` |
| `0.2.0-alpha.18` | `>=0.2.0-alpha.18 <0.3.0` | `>=0.2.0-alpha.18 <0.3.0` |
| `0.2.0-alpha.17` | `>=0.2.0-alpha.17 <0.3.0` | `>=0.2.0-alpha.17 <0.3.0` |
| `0.2.0-alpha.15` | `>=0.2.0-alpha.15 <0.3.0` | `>=0.2.0-alpha.15 <0.3.0` |
| `0.2.0-alpha.14` | `>=0.2.0-alpha.14 <0.3.0` | `>=0.2.0-alpha.14 <0.3.0` |
| `0.2.0-alpha.13` | `>=0.2.0-alpha.13 <0.3.0` | `>=0.2.0-alpha.13 <0.3.0` |
| `0.2.0-alpha.9` | `>=0.2.0-alpha.9 <0.3.0` | `>=0.2.0-alpha.9 <0.3.0` |
| `0.2.0-alpha.8` | `>=0.2.0-alpha.8 <0.3.0` | `>=0.2.0-alpha.8 <0.3.0` |
| `0.2.0-alpha.7` | `>=0.2.0-alpha.7 <0.3.0` | `>=0.2.0-alpha.7 <0.3.0` |
| `0.2.0-alpha.6` | `>=0.2.0-alpha.6 <0.3.0` | `>=0.2.0-alpha.6 <0.3.0` |
| `0.2.0-alpha.2` | `>=0.2.0-alpha.2 <0.3.0` | `>=0.2.0-alpha.1 <0.3.0` |
| `0.2.0-alpha.1` | `>=0.2.0-alpha.1 <0.3.0` | `>=0.2.0-alpha.1 <0.3.0` |
| `0.1.0-alpha.1` | `0.1.0-alpha.1`, `0.1.0-alpha.2` (published from eolent-dotnet, before the split) | `0.1.0-alpha.1` |

## Packages

| Package | Holds |
|---|---|
| `Eolent.Invoicing` | the module: references the layers below; an application installs this one |
| `Eolent.Invoicing.Contracts` | what other modules may use: the lookups, the events and the migration contract |
| `Eolent.Invoicing.Domain`, `.Application`, `.Infrastructure`, `.Api` | the layers (hub ADR 0004) |

## The contract

The specification of the module is in the hub: the PRD [`docs/prd/invoicing.md`](https://github.com/eolent/eolent/blob/main/docs/prd/invoicing.md) and the ERD [`docs/erd/invoicing.md`](https://github.com/eolent/eolent/blob/main/docs/erd/invoicing.md). They come first and the code follows them; every requirement has a test that names it.

## Work on it

```bash
dotnet build                                          # warnings are errors
dotnet test --filter "Category!=Database"             # the module's tests and the architecture rules
dotnet test --filter "Database=postgresql"            # the data contract on a real PostgreSQL (Docker)
dotnet test --filter "Database=sqlserver"             # and on SQL Server (Docker; accepts Microsoft's image licence)
```

See [`AGENTS.md`](AGENTS.md) for the repository and [`src/Eolent.Invoicing/AGENTS.md`](src/Eolent.Invoicing/AGENTS.md) for the module. Licence: Apache-2.0.
