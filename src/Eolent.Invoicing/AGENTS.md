# AGENTS.md: the Invoicing module

Guidance for AI coding agents (and humans) working on this module. Read the repository's root `AGENTS.md` first (this module has a repository of its own, eolent-invoicing-dotnet, and uses the kernel and Parties as packages); this file only adds what is specific to the module.

## What the module is

A module of Eolent (ADR 0004 layout): sales invoices for the selling organisations of a tenant. It depends on Parties (a seller and a customer are Parties companies, held by id and read through `ICompanyLookup`) and offers confirmed invoices to other modules through `IInvoiceLookup`. The PRD is `docs/prd/invoicing.md` and the ERD `docs/erd/invoicing.md` in the hub; **the PRD and the ERD come first; the code follows them.**

Built so far: sellers with bank accounts and number series, tax rates, draft and confirmed invoices with lines, VAT per rate, numbers from the platform's sequence service, the snapshot of the parties, preview, duplicate, the lookup (PRD S1, S2, N1 to N3, T1, I1 to I10 except the catalog parts, X1 to X3, K1, K2). The payment method and paid-at-confirmation (I13, I14) are built; the payment state that another module sets (I15, K3, off unless the host grants it) and the seller lookup (K4) are too. The catalog (units, products, customer groups and settings, price lists, prices, and the price resolution of P4 and P5) is built. The migration side (`IInvoicingMigration`: load an old confirmed invoice with its stored figures and legacy number, check the differences, and `LegacyNumbers.FirstFreeCounter` for the first counter of the new series) is built too. The print page (I11) is built: an HTML page from the snapshot, in the language of the invoice, everything encoded. Credit notes (I3b, CN1 to CN12, K5, G5) are built: see below. Unpaid and overdue invoices (L1 to L4), invoices created for a record of another module (O1 to O6, `ISourcedInvoices`), discounts (DC1 to DC6), a customer's payment term and credit limit (CL1 to CL3) and payment in instalments (IP1 to IP5) are built too; the PDF made by the server (PD1, PD2, see below) and sending by e-mail (PD3 to PD5, see below) are built too. Every built requirement of the PRD has a test, and the `requirements` job of CI fails when one has none (`--module invoicing --fail-on-missing`). Every test names the requirement it proves with `[Trait("requirement", "I3")]`.

Rules worth knowing: money is `decimal` with two decimals and one rounding rule (`Rounding.Money`, half away from zero); VAT is per rate group (`InvoiceCalculator`); the document number is taken by the data layer inside the transaction that saves the confirmation (`Invoice.RequestNumber` / `AssignNumber`), and the sequence of a series and a year is created when first needed (`ISequenceAdmin.EnsureAsync`, idempotent on PostgreSQL and SQL Server); a confirmed invoice is final and every change of it is a `409 Invoicing.Invoice.NotDraft`. The confirmed event is published in a second commit because the number exists only after the first save.

## Layout

| Project | Holds | May use |
|---|---|---|
| `Eolent.Invoicing.Domain` | entities and their rules | the kernel |
| `Eolent.Invoicing.Contracts` | what other modules may use: lookups and events | nothing |
| `Eolent.Invoicing.Application` | use cases, validators, store interfaces | Domain, Contracts, the kernel |
| `Eolent.Invoicing.Infrastructure` | the EF Core model and stores | Application, Domain, Contracts |
| `Eolent.Invoicing.Api` | `module.json`, `InvoicingModule`, endpoints | Application, Infrastructure, Contracts |
| `Eolent.Invoicing` | the package that references the layers | |
| `Eolent.Invoicing.Pdf` | optional package an application adds: the PDF renderer (not a layer) | Contracts, SkiaSharp |

The architecture tests (`tests/Eolent.Invoicing.Tests/ArchitectureTests.cs`, the published `Eolent.Architecture` rules) and the banned-API analyzer fail a build that breaks these rules. Another module is used through its `Contracts` project only, and only if `module.json` lists it under `dependencies` (ADR 0009).

## How to add things (do it in this order)

1. **A property of an entity**: Domain (the property), Infrastructure (`InvoicingModel`: type, length, index), Application (the validator and the DTOs), Api (the response record and the endpoint). Update the PRD requirement and the ERD first.
2. **A new entity**: copy the pattern of `Invoice` (entity, store interface and EF store, service, validator, endpoints, manifest entity and permissions). The entity name in `module.json` must match the class name; a tenant-scoped entity must implement `ITenantScoped`.
3. **An operation**: declare it once with `EolentOperation` in `InvoicingEndpoints`, add its permission to `module.json`, then run the module's tests with `EOLENT_UPDATE_MANIFESTS=1` (they rewrite `operations`), build, and run them again.
4. **An event**: add it to `module.json` (`events`, direction `publishes`, with `entity`), and create it through `IOutbox.Publish` inside the use case so it is saved with the change.
5. **A permission or feature**: only in `module.json`, with the module's PascalCase prefix; check it with `RequirePermission` on the endpoint.

## Rules that are easy to break

- Never use `Guid.NewGuid()` for an entity or an event; use `IIdGenerator`.
- Never write `TenantId` yourself, and never use `IgnoreQueryFilters()` outside tests (the Infrastructure layer bans it).
- Never set `Version` yourself; the data layer does. A change endpoint must call `CheckIfMatch` before it looks at the body.
- Do not reference another module's tables, entities or Infrastructure. Use its `Contracts` lookups, and keep only its ids in your tables.
- A document that must not change after it is issued takes a snapshot of what it needs from other modules (ADR 0009, rule 4).
- The module ships no migrations: the application owns them (`docs/data-layer.md` of eolent-dotnet).

## What the platform does for you (so you do not write it again)

- **Idempotency**: `.Idempotent()` on an endpoint makes the platform read the `Idempotency-Key`, replay the stored response for a repeat, and refuse a reused key with another body. The claim is saved in the same transaction as the work, which is why a use case must save through `IUnitOfWork.CommitAsync`: an idempotent endpoint whose use case saves any other way is not protected (the platform logs a warning).
- **Concurrency**: `.RequiresIfMatch()` and `.EmitsETag()` declare the contract; the endpoint calls `CheckIfMatch` and `SetETag`, the data layer sets `Version`.
- **Tenant isolation, audit and the outbox** come from the data layer and the unit of work.

## Tests

`dotnet test tests/Eolent.Invoicing.Tests`. Write the rules as tests of the use cases with the store replaced by a list in memory (see `InvoiceServiceTests`); add a test on a real database for anything the database enforces (unique indexes, constraints) in `tests/Shared/InvoicingContract`, which `DatabaseTests` runs on PostgreSQL and SQL Server. Name each test after the PRD requirement it checks.

The store tests of the template run on the in-memory provider: they do not check how a query is translated or how the database compares text and ids. Text search (`Contains`) follows the database collation: on SQL Server it is usually case-insensitive and on PostgreSQL case-sensitive, so decide the rule you want and normalise in the store. The kernel's data tests check the patterns the template uses (paging by sort value and id) on a real PostgreSQL and SQL Server (`KeysetPagingContract` in eolent-dotnet); add a test to `InvoicingDataContract` for any other query shape you introduce.

## Import

`CatalogImports` (Api) declares what a row of an imported product or price is (hub `spec/import.md`); the kernel does the rest. A row goes through the create use case of `CatalogService`, so a new rule of a create holds for imports without a change there. A check that needs no data also runs for a skipped row (`CheckProductText`, `CheckPriceValues`): a new one is added to both. The keys that skip are the SKU of a product and the list, product and currency of a price. A create that gets an effect outside the unit of work (a message, a file, a call, a gap-free number) may not stay importable. The import needs real transactions, so its tests (`ImportContract`) run on PostgreSQL and SQL Server only.

## Rules of the later parts

- A use case saves with `CommitCheckedAsync`, so that a lost uniqueness race is `409 Invoicing.Request.Conflict` (X4), and saves in one transaction (S3). `SourcedInvoiceService` never commits: the caller does.
- What the list filters say (`EfInvoiceStore`) is what `Invoice.IsUnpaid`, `IsOverdue` and `Outstanding` say: change both together.
- The document discount is per rate (`InvoiceCalculator`); on credit notes it is rounded on everything credited by line so far (`CreditNoteCalculator`), which is what makes parts add up.

## Credit notes (PRD CN1 to CN12)

A credit note is a row of the invoice table (`Invoice.DocumentType`), with `CorrectsInvoiceId`, a `Reason` and lines that may name a line of the invoice (`CorrectsLineId`). It has its own service (`CreditNoteService`), endpoints, permissions, events, series and lookup (`ICreditNoteLookup`). The arithmetic (limits, the rounding remainder, signs) is all in `CreditNoteCalculator`, which is pure.

- `IInvoiceStore.GetAsync`, the list and the invoice lookups see invoices only. Keep it so: no invoice operation returns or changes a credit note, and a credit note publishes no `invoicing.invoice.*` event.
- Confirming reads the invoice **before** the confirmed credit notes and writes its credited totals in the same transaction: the invoice's row version is what stops two confirmations from passing the limit together. A change of that order breaks it.
- A credit note reads nothing anew: no company, price, tax rate or conversion rate.
- Every amount and quantity of a credit note is a signed difference; only a request gives the quantity with the invoice line's sign and a by-rate amount as positive.

## A draft saved whole (PRD I16, I17)

`InvoiceService.Lines.cs` saves a header with its lines through the same line rules as the operations on one line (`BuildLineAsync`, `ChangeLineAsync`); `InvoiceService.Preview.cs` computes unsaved input. **A change of how a line is priced or totalled goes into both**, and `LinesHttpTests` compares the preview with what the save stores. The lines are not a `linesOf` entity of the hub's lines contract: the operations on one line stay, so only its rules for saving and preview apply.

## The PDF (PRD PD1, PD2)

The module says what the document says and the package lays it out. `InvoicePdfContent` (Api) turns a confirmed invoice or credit note into a `PrintedDocument` (Contracts), with the facts, words and number formats of the print page; `IInvoicePdfRenderer` is the only thing `Eolent.Invoicing.Pdf` implements, and no SkiaSharp type leaves it. **A fact added to `InvoicePrint` is added to `InvoicePdfContent` too**; no test compares the two completely.

- SkiaSharp's native library has no font subsetter (it is built without HarfBuzz), so `TrueTypeSubset` cuts each font to the characters of the document. Check the size of a PDF after raising SkiaSharp.
- There is no text shaping: scripts that need it are refused in `PdfText` like a missing character.
- The bundled fonts are Noto Sans 2.015 (hinted TTF) under the OFL; `Fonts/OFL.txt` and `THIRD-PARTY-NOTICES.md` travel in the package. Raising SkiaSharp means checking its native notices again (hub ADR 0005).

## Sending by e-mail (PRD PD3 to PD5)

`InvoiceSendService` writes the trace (`InvoiceSend`) and queues the message with the kernel's `IMailSender` in one unit of work; `InvoiceMail` (Api) composes it, with its words in the tables of `InvoicePrintLabels` (keys `mail.*`, so the print's release rule applies). The mail module is an **optional** dependency: never require it, and never open a connection here (hub ADR 0027). Its events `mail.message.sent` and `.failed` come back to `MailOutcomeSubscriber`, which knows its own by the key `invoicing:send:<id>`. Addresses are never in an event, the audit log or a log line. The data contract (`Sends.cs`) runs the real mail module with a recording transport.

## The print link (PRD I12)

`POST /api/v1/invoices/{id}/print-link` makes a one-minute, single-use URL (`/api/v1/print/{token}`) that opens the printable page of a confirmed invoice without a bearer header; the page has a strict Content-Security-Policy, `Referrer-Policy: no-referrer` and `Cache-Control: no-store`. Only the SHA-256 of the secret is stored (`invoicing_print_link`, no tenant filter: the link names its tenant), and consuming is one conditional `UPDATE`. The module never logs the link. **The host must keep the request path out of its logs**: the framework's request logging writes it, so set the level of `Microsoft.AspNetCore.Hosting.Diagnostics` to Warning (the sample host does; the HTTP tests of the module do).

The link is consumed by a `GET`, so anything that fetches the URL before the user does (a link preview, an e-mail scanner, a browser prefetch) uses it up: the user then gets `410` with a message that says the link was used or expired and asks for a new one, which costs one request. The URL of a new link is built from `Invoicing:PublicBaseUrl` when that is configured (use it behind a proxy that does not forward the host reliably), otherwise from the address the request came to. The page is loaded before the link is consumed, so a failed read leaves the link usable.
