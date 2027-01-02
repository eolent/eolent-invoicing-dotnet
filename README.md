# Eolent.Invoicing

The **Invoicing** add-on module of [Eolent](https://github.com/eolent/eolent): sales invoices with sellers, bank accounts and number series, tax rates and VAT per rate, gap-free numbers from the platform's sequence, a frozen snapshot of the parties on a confirmed invoice, credit notes that never take back more than was invoiced, discounts, payment in instalments, unpaid and overdue views, a customer's payment term and credit limit, draft invoices for records of other modules, a catalog with price lists, a print page, a PDF made by the server, sending by e-mail, and a migration path for invoices from an older system.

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

## PDF of invoices and credit notes

`GET /api/v1/invoices/{invoiceId}/pdf` and `GET /api/v1/credit-notes/{creditNoteId}/pdf` answer a PDF made by the server, with what the print page shows, in the same language. It needs the optional package (without it the operations answer `409 Invoicing.Pdf.NotAvailable`):

```csharp
// PackageReference Eolent.Invoicing.Pdf
using Eolent.Invoicing.Pdf;

builder.Services.AddEolentInvoicingPdf();
```

**The package requires the files module** ([`Eolent.Files`](https://github.com/eolent/eolent-dotnet)), because the PDF of a confirmed document is stored: add it (and the audit module, which it needs, with `AddEolentAudit()`), or the application does not start. An application without this package needs neither.

```csharp
modules.AddModule(new FilesModule(builder.Configuration)).AddModule(new AuditModule());   // inside AddEolent
builder.Services.AddEolentAudit();
```

- **The stored file.** The PDF is made at confirmation, stored with its SHA-256, and every download and e-mail serves that file. A document whose file could not be stored then gets it at its first download or send. Erasing a customer leaves it as it is: an issued document keeps what it says.
- **What a confirmed document keeps.** Its `snapshot` holds the parties, the bank account, the language, the print layout and the names of its lines, so a later change of a company, product, unit, tax rate or seller does not change what it shows.
- **Documents issued before this.** Add the EF migration, grant `Invoicing.IssuedDocuments.Complete` and call `POST /api/v1/issued-documents/actions/complete` until `remaining` is zero. What is missing is taken from today's data and marked `completedLater`; nothing already kept is changed.

- **Fonts.** Noto Sans (Latin, Greek, Cyrillic) is in the package and embedded as a subset. A document with a character that no font has is refused (`409 Invoicing.Pdf.CharacterNotSupported`, naming the code point). Add font files for other characters, for example Japanese or Chinese, by configuration or in code (`options.FontFiles`); they are used in this order:

  ```json
  { "Invoicing": { "Pdf": { "FontFiles": [ "fonts/MyFont-Regular.ttf" ] } } }
  ```

  A TrueType font (`.ttf` with TrueType outlines) is embedded as a subset. An OpenType font with CFF outlines or a collection (`.ttc`) is embedded as SkiaSharp embeds it, which can make each PDF as large as the font.
- **No text shaping.** Right-to-left scripts and scripts whose letters change their form or order (for example Arabic, Hebrew, the Indic scripts, Thai) are refused like a missing character, also with a font that has them.
- **Linux.** The package brings `SkiaSharp.NativeAssets.Linux.NoDependencies`: `libSkiaSharp.so` for glibc and musl (x64, arm64 and others), which needs no system library such as fontconfig. Publish for your runtime as usual. Do not also reference `SkiaSharp.NativeAssets.Linux`: both ship a file of the same name.
- **Notices.** The package's `THIRD-PARTY-NOTICES.md` lists what you redistribute with it, and the two acknowledgements (FreeType, Independent JPEG Group) that an application's documentation gives.

## Sending by e-mail

`POST /api/v1/invoices/{invoiceId}/actions/send` and `POST /api/v1/credit-notes/{creditNoteId}/actions/send` e-mail a confirmed document with its PDF. They need the **mail module** (`Eolent.Mail`, optional) and the PDF package; without one the answer is `409 Invoicing.Send.NotAvailable` or `409 Invoicing.Pdf.NotAvailable`.

```csharp
modules.AddModule(new PartiesModule()).AddModule(new InvoicingModule()).AddModule(new MailModule());   // inside AddEolent
builder.Services.AddEolentInvoicingPdf();
```

Set the mail module up as its guide says (the relay `Mail.Smtp.*` and `Mail.Sender.Address`), and add a migration: it brings `eolent_mail_messages`, and Invoicing brings `invoicing_invoice_send`.

- **The request** needs an `Idempotency-Key` header. The body is optional: `recipients` (one to ten addresses; without it the customer's invoicing e-mail) and `message` (at most 2000 characters, put before the standard text). The answer is `202` with the trace.
- **The e-mail** has a subject and a standard text in the print language of the document (today English and Czech, as for print), replies go to the general e-mail of the seller's company as it was at confirmation, and the sender is the one of the mail settings.
- **Traces.** `GET .../sends` shows when, by whom, to whom, the SHA-256 of the attached file and the status `queued`, `sent` (the relay accepted it, which is not proof of delivery) or `failed` with the reason. Whoever may read the document sees the recipients too (PRD PD4): the trace answers the question to whom it went. Only finding and removing addresses across documents needs a permission of its own.
- **Addresses.** Erasing the customer in Parties removes them from the traces of its documents. For an address of another person: `GET /api/v1/invoice-sends?filter[recipient]=` and `POST /api/v1/invoice-sends/{sendId}/actions/forget-recipients` (`Invoicing.Invoices.ForgetRecipients`). Neither removes a message that the mail module still holds to send, nor the stored answer of an `Idempotency-Key`, which lives 24 hours.
- **Permissions** to grant: `Invoicing.Invoices.Send`, `Invoicing.CreditNotes.Send` and `Invoicing.Invoices.ForgetRecipients`. Whoever may send chooses the recipients: any address, also their own, so the permission lets a person read the documents too. Grant it as you grant reading.

## Packages

| Package | Holds |
|---|---|
| `Eolent.Invoicing` | the module: references the layers below; an application installs this one |
| `Eolent.Invoicing.Contracts` | what other modules may use: the lookups, the events, the migration contract and the interface of the PDF renderer |
| `Eolent.Invoicing.Pdf` | optional: the PDF of invoices and credit notes (below) |
| `Eolent.Invoicing.Domain`, `.Application`, `.Infrastructure`, `.Api` | the layers (hub ADR 0004) |
| `Eolent.Invoicing.Load` | the writers and checks that load an old system's records (hub `spec/load.md`); a load program references it, a web host does not |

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
