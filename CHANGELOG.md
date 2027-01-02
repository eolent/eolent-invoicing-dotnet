# Changelog

Every released version of the `Eolent.Invoicing*` packages, newest first. While the version is `0.x` a breaking change is allowed but must be recorded here (hub ADR 0004).

## Unreleased

**Issued documents keep their own copy** (PRD IS1 to IS6, hub ADR 0057): confirming writes into the `snapshot` of an invoice or credit note the language, print layout, currency decimals, accounting currency, corrected document number, the names of each line and the words of the page in that language (`labels`), and the invoice and credit note responses have `snapshot` (a list without the lines and the words). Print, PDF and e-mail read it, so a later change of the words does not change an issued document. Run `POST /api/v1/issued-documents/actions/complete` after a load: it also takes loaded documents with no stored PDF and copies the old system's own file, so that removing or replacing the file of the record later changes nothing. **With `Eolent.Invoicing.Pdf` an application now needs the files module** (`Eolent.Files`, which itself needs the audit module and `AddEolentAudit()`) and does not start without it: the PDF is stored once and served from there. A load takes the bank account of an old invoice and uses its old PDF where the record has one. New operation `POST /api/v1/issued-documents/actions/complete` with the new permission `Invoicing.IssuedDocuments.Complete`: **after the upgrade, grant it and call it until nothing remains.** Add an EF migration: a new table `invoicing_issued_file`. **For code that uses the module's types:** `InvoiceService`, `CreditNoteService` and `MigrationService` take `DocumentCopies` as a new last argument, and `LegacyInvoice` has `PrintedBank`.

**A customer erased between two load runs** (hub `spec/load.md` section 9.3): an old invoice of theirs is still loaded, with the printed customer the old system holds, names the record the erasure left and is marked `Invoicing.Legacy.CustomerErased`; its payments load too. It needs the kernel of the same release, whose application migration keeps that record with the tombstone.

**Import of products and prices** (hub `spec/import.md`, ADR 0041): `POST /api/v1/products/actions/import` (`Invoicing.Products.Import`) and `POST /api/v1/prices/actions/import` (`Invoicing.ProductPrices.Import`), each with `Invoicing.Catalog.Manage`. A row is the body of a create and is made by the same rules, also between two rows of one request; `dryRun` checks and writes nothing. A row names a unit as `unit` (its name), a price list as `priceList` (its name) and a product as `product` (its SKU). A product with an existing SKU and a price that exists for its list, product and currency are skipped: an import changes nothing. No migration. The application needs an audit trail (`AddEolentAudit`), which an import writes to. Code that implements `ICatalogStore` adds three lookups. The catalog's own refusals name their field as a JSON Pointer (`/name`, not `name`).

**Upgrade for credit notes:** add an EF migration in your application. `invoicing_invoice` gets `Reason` (1000 characters, nullable), `CreditedTotal` and `CreditedTotalAccounting` (`numeric(14,2)`, default 0), a foreign key from `CorrectsInvoiceId` with its index, and three check constraints (the document type with the corrected invoice; a confirmed credit note has a reason and a total below zero; a credited total is never above zero). `invoicing_invoice_line` gets `CorrectsLineId` (nullable), a unique key over `TenantId` and `Id` and the foreign key of the corrected line. Existing invoices keep the document type `invoice`, which the column has held since its start: no data has to be filled.

**Grant the new permissions** to whoever may issue credit notes: `Invoicing.CreditNotes.Read`, `.Create`, `.Update`, `.Delete` and `.Confirm`. No permission on invoices gives them. Each seller needs a credit note series before the first confirmation.

**Upgrade:** add an EF migration in your application: the invoice gets a nullable column `AccountingCurrency` (three characters) on `invoicing_invoice`. No data has to be filled: a confirmed invoice without it shows the seller's accounting currency, and keeps the old one when the seller's changes: the first such change after the upgrade writes the old currency to all of the seller's confirmed invoices without one, in one transaction, so do it at a quiet hour when there are very many. For a seller whose accounting currency was changed before the upgrade, the old one is not known any more and those invoices keep showing the current one. A **draft** in a foreign currency that was created before the upgrade has none either, so it cannot be confirmed until its `conversionRate` is sent again (`PATCH`, the same value is enough). Code that constructs `SellerService` or `CatalogService` itself, or implements `IInvoiceStore`, follows the new constructor arguments and the new member `ListConfirmedWithoutAccountingCurrencyAsync`.

### Added

- **A load brings units, products and what a line and an invoice had**: writers for `Invoicing.Unit` and `Invoicing.Product` (the old key kept, so a line can name its product); a loaded line may bring `product` and `unitPrice` beside its quantity, and an invoice its `instalments`. A line may also bring `discountPercent` and a document its own (`LoadInvoice.DiscountPercent`, `LegacyLine`, `LegacyInvoice` and `LegacyCreditNote` have `DiscountPercent`), checked against the stored figures by the rule of the module. No stored amount is computed again: a price that does not give the line total is kept and the document marked `Invoicing.Legacy.UnitPriceDiffers`; instalments that confirming would refuse are kept and marked `Invoicing.Legacy.InstalmentsDiffer`, and an old due date other than the last instalment's is marked `Invoicing.Legacy.DueDateDiffers`. `ICatalogStore` has `FindProductByLegacyIdAsync`; `LegacyLine` has `UnitPrice` and `ProductId`, `LegacyInvoice` has `Instalments`.
- **A loaded invoice can keep a tax number its party record does not have**: `SellerTaxNumber` and `CustomerTaxNumber` (of `LoadInvoice` without a printed name, and of `LegacyInvoice` and `LegacyCreditNote`) go into the document's own copy of the party of today, for a number that repeats another party's and so is not in the record. Nothing of it is taken for an erased company.
- **`load check` compares what a loaded document prints of the parties and the bank account, and its lines, VAT rows and instalments** by their number and sums.
- **Loading an old system** (hub `spec/load.md`): the new package `Eolent.Invoicing.Load` registers, in a load program, how sellers (with their number formats and a bank account), tax rates, invoices and credit notes are written (`services.AddInvoicingLoadWriters()`, after `AddEolentLoad()` and `AddPartiesLoadWriters()`), and adds the checks of the totals by seller, year and currency (`AddInvoiceSumCheck`, `AddCreditNoteSumCheck`). Old figures are never recalculated. A document shows the seller and the customer as the old system printed them; where it did not keep them, today's data is taken and the document is marked. The number series are raised above the loaded numbers. Where the old system says nothing about payments, a document has no payment state and is marked; one loaded before its payments is settled by the load that loads them. `IInvoicingMigration` can list the loaded invoices that wait for their first payment state. No route, no event and no migration of this module; the application needs the tables of the kernel's load. A plan of a load names the rows that would be refused for a value another row has (a seller's company, a tax rate or unit name, a SKU, a document number), compared as stored and with the code of the run.
- The migration side takes, on an invoice and a credit note, the printed parties (`PrintedSeller`, `PrintedCustomer`), the note, and on an invoice the payment method. A load may use it without a caller. `ITaxRateStore` has `FindByLegacyIdAsync`.
- **A draft saved with its lines in one request** (PRD I16): `POST /api/v1/invoices` takes `lines`, and `PATCH` takes `lines` as the whole set in order (a line with `id` is changed, one without is new, one left out is deleted; without the property the lines stay). All or nothing, every refusal of every line at once (`/lines/3/quantity`), at most 500 lines (`Invoicing:MaxLines`, up to 2,000). The operations on one line are unchanged.
- **A preview of unsaved input** (PRD I17): `POST /api/v1/invoices/actions/preview`, the body of a create with the `id` of a saved invoice, answers the totals and the values of each line as a save would store them, and writes nothing. No migration.
- **Sending by e-mail** (PRD PD3 to PD5): `POST .../actions/send` on a confirmed invoice or credit note (new permissions `Invoicing.Invoices.Send` and `Invoicing.CreditNotes.Send`, `Idempotency-Key` required) e-mails it with its PDF through the optional mail module (`409 Invoicing.Send.NotAvailable` without it). `GET .../sends` shows the traces with the status from the mail events; `GET /api/v1/invoice-sends?filter[recipient]=` and `.../actions/forget-recipients` (`Invoicing.Invoices.ForgetRecipients`) remove addresses, and erasing a customer in Parties does. The module now has an optional dependency on `mail`. Add an EF migration: a new table `invoicing_invoice_send`. Code that constructs `ErasedCompanySubscriber` itself passes the new `IInvoiceSendStore`.
- **A PDF made by the server** (PRD PD1, PD2): `GET /api/v1/invoices/{invoiceId}/pdf` and `GET /api/v1/credit-notes/{creditNoteId}/pdf`, with the permission to read the document. The new optional package `Eolent.Invoicing.Pdf` makes it (`services.AddEolentInvoicingPdf()`); without it the operations answer `409 Invoicing.Pdf.NotAvailable`. A character that no font has is refused (`Invoicing.Pdf.CharacterNotSupported`); font files are added by `Invoicing:Pdf:FontFiles`. Contracts has `IInvoicePdfRenderer` and the document it lays out. No migration.
- **Payment in instalments** (PRD IP1 to IP5): `PUT /api/v1/invoices/{invoiceId}/instalments` sets 2 to 60 dates and amounts on a draft; confirming asks that they add up to the grand total. An invoice shows `instalments`, `amountDue` and `nextDueDate` (of the day `asOf`), `filter[overdue]` counts what is due by then, `InvoiceInfo` has `Instalments`, the print lists them. Add an EF migration: a new table `invoicing_invoice_instalment`. Code that implements `IInvoiceStore` itself adds `AddInstalment` and `RemoveInstalment`.
- **A customer's payment term and credit limit** (PRD CL1 to CL3): the invoicing settings of a customer take `paymentTermDays`, `creditLimit` and `creditCurrency`; a new draft takes the customer's term before the seller's. `GET /api/v1/customers/{customerCompanyId}/credit-position` (with `draftId`) says what is open, what is unknown and whether the limit is exceeded; it is a warning, nothing is refused. In the settings `PUT` these three change only when the body names them. Add an EF migration: `invoicing_customer_settings` gets `PaymentTermDays`, `CreditLimit` (`numeric(14,2)`) and `CreditCurrency` (three characters), all nullable. Code that implements `IInvoiceStore` itself adds `GetCreditFiguresAsync`.
- **Discounts** (PRD DC1 to DC6): a line discount (`discountPercent` on a line with a unit price) and a document discount (`discountPercent` on the invoice), applied per tax rate. An invoice shows `subtotal`, a VAT row `discount`, a line `discountAmount`; credit notes copy both discounts, duplicates too, and the print shows them. Add an EF migration: `invoicing_invoice` and `invoicing_invoice_line` get `DiscountPercent` (`numeric(5,2)`, default 0), `invoicing_invoice_vat_row` gets `Discount` (`numeric(14,2)`, default 0). Existing invoices keep their figures.
- **Invoices created from another module** (PRD O1 to O6): `ISourcedInvoices` in Contracts creates a draft for a source (module, type, id, label) in the caller's unit of work, once per source, and finds it again. The host grants the creation with `new InvoicingModule { AcceptsSourcedInvoices = true }`. A price that differs from a price list is refused (`Invoicing.Line.PriceDiffers`) unless it is marked as agreed. An invoice has `source` and a line `agreedPrice`, in the API, and `InvoiceInfo` has `Source`. Add an EF migration: `invoicing_invoice` gets `SourceModule`, `SourceType`, `SourceId`, `SourceLabel`, `SourceKey` (a hash of the first three, unique per tenant), `invoicing_invoice_line` gets `AgreedPrice` (default false). Existing rows need nothing. Code that implements `IInvoiceStore` itself adds `FindBySourceAsync`.
- **Unpaid and overdue invoices** (PRD L1 to L4): the invoice list takes `filter[paymentState]` (any of `unpaid`, `partlyPaid`, `paid`, `unknown`), `filter[dueDate]` with `[lt]`, `[lte]`, `[gt]`, `[gte]`, `filter[unpaid]=true`, `filter[overdue]=true` with `asOf`, and `sort=dueDate` or `-dueDate`; these filters return confirmed invoices only. An invoice has `outstanding`: the grand total plus the credited total less the paid amount, never below zero, and null without a payment state. Add an EF migration for the index on the due date.
- **Credit notes** (PRD CN1 to CN11): a draft under `POST /api/v1/invoices/{invoiceId}/credit-notes`, and list, get, change, delete and confirm under `/api/v1/credit-notes`. A line credits a line of the invoice or an amount at one of its rates; never more than was invoiced, and an invoice credited in full or in parts nets to exactly zero. Confirming takes a number of the credit note series and lowers what the invoice charged. Events `invoicing.credit-note.created`, `.updated`, `.confirmed` and `.deleted`; a credit note publishes no event of an invoice, and no invoice operation or lookup returns one.
- **Loading old credit notes** (PRD G5): `IInvoicingMigration.ImportCreditNoteAsync` and `ResolveCreditNoteAsync`, after the invoice and with figures already signed. The check also lists invoices whose credit notes exceed what was invoiced (`creditLimit:<rate>`) and invoices with a negative total or VAT row (`negativeTotal`, `negativeVat:<rate>`).
- **The printed credit note** (PRD CN12): `GET /api/v1/credit-notes/{creditNoteId}/print` and `.../print-link`, with the number of the corrected invoice, the reason and the differences per rate. Its words are in all twelve tables; as for the invoice, only English and Czech are released for printing.
- **What was credited** (PRD CN9, K5): a confirmed invoice has `creditedTotal` and `creditedTotalAccounting`, in the API and in `InvoiceInfo`. `ICreditNoteLookup` in Contracts returns confirmed credit notes (by id, many, by number, by tax point date, by invoice). A module that adds up sales reads both lookups.
- **A credit note series** (PRD N1): a seller has one active number series per document type. `POST /api/v1/sellers/{sellerId}/series` takes `documentType` (`invoice`, the default, or `creditNote`) and retires only the active series of that type. No format is used twice by a seller, whatever the types.

### Changed

- **Breaking: the pointer of a refusal is a JSON Pointer.** The `pointer` of every refusal that the module's own rules send begins with a slash now, as the refusals of the validators and the [error format](https://github.com/eolent/eolent/blob/main/spec/error-format.md) do: `unitPrice` is `/unitPrice`, `lines[0].taxRateId` is `/lines/0/taxRateId`. A client that compares the old spelling must take the new one; the screens of `@eolent/invoicing-ui` read both.
- **No invoice charges less than nothing** (PRD I3b). Confirming is refused with `400 Invoicing.Invoice.NegativeRate` at `/lines` when the lines of any tax rate sum to less than zero, and therefore when the grand total would be below zero. A total of zero is allowed, and a draft may be negative while it is written. **A host that issued negative invoices as credit notes can no longer do so.** Invoices confirmed or loaded before the upgrade stay as they are.

### Fixed

- **A value too large to be stored is refused** (`Eolent.Validation.Invalid`) instead of failing with `500`: a price, an amount or a total above 999 999 999 999.99, a quantity above 9 999 999 999.9999, a conversion rate with more than 12 digits before the point, and a line total (`/lineTotal`) or a total at confirmation (`/lines`) that only the multiplication or the sum makes too large.
- **A refused value names its field.** The refusals of a bank account with neither an IBAN nor an account number and of `validTo` before `validFrom` of a tax rate had no `pointer`, so a form could not show them at the field.
- **A filter that takes one value refuses several.** `filter[sellerId]`, `filter[customerCompanyId]`, `filter[status]` and the day filters of the lists of invoices and credit notes answered as if the filter was not there when they got a list of values, so the answer held more than was asked for. They are `400` now, naming the parameter. An empty value stays `400`.
- **Two writes happen whole** (PRD S3): replacing the active number series, adding or choosing a default bank account and removing the default one are each one transaction. A failure in the middle no longer leaves a seller without an active series or without a default account.
- **Requests that race past a uniqueness check** (PRD X4) are answered with `409 Invoicing.Request.Conflict` instead of an unexpected error. Code of an application that catches `UniqueViolationException` around the use cases of this module catches `EolentException` with that code instead. Code that implements `ISellerStore` itself adds `WholeAsync`.
- **An invoice keeps the accounting currency its conversion rate was set for** (PRD I1, K1). A later change of the seller's accounting currency changes no issued invoice and nothing other modules read. An invoice loaded through `IInvoicingMigration` keeps the accounting currency the seller has at that moment: load invoices whose rates are to another one before the seller's is changed. A draft whose rate was set for another accounting currency gets the rate 1 at confirmation when it is in the seller's currency, and otherwise answers `400 Invoicing.Invoice.ConversionRateRequired`.
- **Prices are taken again** (PRD P4, I6) when the customer, the currency or the tax point date of a draft changes, and when an invoice is duplicated. A change of the currency is refused (`Invoicing.Line.PriceRequired` at `/currency`) while a line has a list price without one in the new currency. A price or a line total that a person typed keeps its number in the new currency, as before: whoever changes the currency checks the typed amounts. A copy of an invoice in a foreign currency with another tax point date needs its rate set again. After a change of the customer or of the date, a line to which no list price applies any more keeps its price as a typed one.
- **Confirming checks the lines** (PRD I3, P4): a tax rate that is not valid on the tax point date is `Invoicing.Line.TaxRateNotValid`, and a line with another price than the one that applies now is the new `Invoicing.Line.PriceChanged`, both at `/lines`.
- No invoice is created, duplicated or confirmed for a seller whose company in Parties is deactivated or erased (PRD S1, `Invoicing.Invoice.SellerNotActive`). Confirming for a seller whose company does not exist answers with the same code; it was `Invoicing.Invoice.SellerNotFound`.
- **Erased customers** (PRD C1): the module subscribes to `parties.company.erased` and removes the company's invoicing e-mail. Setting the settings of a customer now answers `404` for a company that does not exist and `400 Invoicing.Invoice.CustomerNotActive` for an erased one. E-mails of companies erased before the upgrade are not removed by it: the host clears them in the database.

## 0.2.0-alpha.19

**Upgrade from `0.2.0-alpha.18`:** this version needs the kernel and Parties `0.2.0-alpha.19` or later in the `0.2` minor. Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`), `Eolent.Parties` and `Eolent.Invoicing` to `0.2.0-alpha.19` in `Directory.Packages.props`, then restore. Behaviour change: invoices printed in the ten held languages (`de`, `es`, `fr`, `it`, `pt-BR`, `pl`, `nl`, `sk`, `ja`, `zh-Hans`) now print in English until they are released; English and Czech invoices are unchanged.

- Released with every kernel release at the kernel's version (hub ADR 0024): built on the kernel `0.2.0-alpha.19` and Parties `0.2.0-alpha.19`.

- The printed invoice knows the twelve languages of the platform (the languages plan, step L6). `InvoicePrintLabels` holds the words of every language: English and Czech as they have always been, ten machine drafts (`de`, `es`, `fr`, `it`, `pt-BR`, `pl`, `nl`, `sk`, `ja`, `zh-Hans`) that no native speaker or accountant has read. The print holds them back: only the languages in `InvoicePrintLabels.ReleasedCultures` print in their own words, every other language prints in English (and says `lang="en"`), because the invoice carries terms with a legal meaning. The print language of an invoice is now matched like a browser language (`pt` and `pt-PT` are `pt-BR`, `zh-CN` is `zh-Hans`, Traditional Chinese and anything else get English). A correction by a native speaker is one pull request that changes the table, the list and the column "Invoice print" of `docs/languages.md` of the hub from *held* to *reviewed*; CI compares the list with that column. Nothing changes for English and Czech invoices.

## 0.2.0-alpha.18

**Upgrade from `0.2.0-alpha.17`:** this version needs the kernel and Parties `0.2.0-alpha.18` or later in the `0.2` minor. Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`), `Eolent.Parties` and `Eolent.Invoicing` to `0.2.0-alpha.18` in `Directory.Packages.props`, then restore.

- Released with every kernel release at the kernel's version (hub ADR 0024): built on the kernel `0.2.0-alpha.18` and Parties `0.2.0-alpha.18`.
- The messages of the module in German, Spanish, French, Italian, Brazilian Portuguese, Polish, Dutch, Slovak, Japanese and Simplified Chinese (ten new files, machine drafts that are unreviewed); the `languages` job of CI expects all twelve languages.
- CI only, no change to the packages: a `registry` job checks the module's manifest against the hub's API path registry (step R4 of the API path registry plan).

## 0.2.0-alpha.17

**Upgrade from `0.2.0-alpha.15`:** this version needs the kernel and Parties `0.2.0-alpha.17` or later in the `0.2` minor. Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`), `Eolent.Parties` and `Eolent.Invoicing` to `0.2.0-alpha.17` in `Directory.Packages.props`, restore, and commit the `packages.lock.json` files it rewrites. Invoicing itself has no schema change in this release; read the changelogs of the kernel and Parties for theirs.

`0.2.0-alpha.16` was never released for this module: the previous version on nuget.org is `0.2.0-alpha.15`.

### Changed

- **Needs the kernel and Parties `0.2.0-alpha.17` or later** (the NuGet lower bound of the packages rises with it): an application still on an older alpha of either raises both before restoring.
- **Raised to the kernel's `0.2.0-alpha.17`** (`EolentKernelVersion`, `EolentPartiesVersion`), one version for all of Eolent (hub ADR 0024). The code of the module is unchanged. The kernel's people lookup moved from `GET /api/v1/people` to `GET /api/v1/user-lookup` in that release; Invoicing does not call either.

## 0.2.0-alpha.15

**Upgrade from `0.2.0-alpha.14`:** this version needs the kernel and Parties `0.2.0-alpha.15` or later in the `0.2` minor. Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`), `Eolent.Parties` and `Eolent.Invoicing` to `0.2.0-alpha.15` in `Directory.Packages.props`, restore, and commit the `packages.lock.json` files it rewrites. Invoicing itself has no schema change in this release; read the changelogs of the kernel and Parties for theirs.

### Changed

- **Needs the kernel and Parties `0.2.0-alpha.15` or later** (the NuGet lower bound of the packages rises with it): an application still on an older alpha of either raises both before restoring.
- **Built on the kernel and Parties `0.2.0-alpha.15`** (`EolentKernelVersion`, `EolentPartiesVersion`), one version for all of Eolent (hub ADR 0024). The code of the module is unchanged.

## 0.2.0-alpha.14

**Upgrade from `0.2.0-alpha.13`:** this version needs the kernel and Parties `0.2.0-alpha.14` or later in the `0.2` minor. Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`), `Eolent.Parties` and `Eolent.Invoicing` to `0.2.0-alpha.14` in `Directory.Packages.props`, restore, and commit the `packages.lock.json` files it rewrites. Invoicing itself has no schema change in this release; read the changelogs of the kernel and Parties for theirs.

### Changed

- **Needs the kernel and Parties `0.2.0-alpha.14` or later** (the NuGet lower bound of the packages rises with it): an application still on an older alpha of either raises both before restoring.
- **Built on the kernel and Parties `0.2.0-alpha.14`** (`EolentKernelVersion`, `EolentPartiesVersion`), one version for all of Eolent (hub ADR 0024). The code of the module is unchanged.

## 0.2.0-alpha.13

**Upgrade from `0.2.0-alpha.9`:** this version needs the kernel and Parties `0.2.0-alpha.13` or later in the `0.2` minor. Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`), `Eolent.Parties` and `Eolent.Invoicing` to `0.2.0-alpha.13` in `Directory.Packages.props`, restore, and commit the `packages.lock.json` files it rewrites. Invoicing itself has no schema change in this release; read the changelogs of the kernel and Parties for theirs (alpha.10 to alpha.13).

`0.2.0-alpha.10`, `0.2.0-alpha.11` and `0.2.0-alpha.12` were never released for this module: the previous version on nuget.org is `0.2.0-alpha.9`, and the React implementation (`@eolent/invoicing`) goes from `0.2.0-alpha.8` to `0.2.0-alpha.13` (there was no npm `0.2.0-alpha.9`).

### Changed

- **Needs the kernel and Parties `0.2.0-alpha.13` or later** (the NuGet lower bound of the packages rises with it): an application still on an older alpha of either raises both before restoring.
- **Built on the kernel and Parties `0.2.0-alpha.13`** (`EolentKernelVersion`, `EolentPartiesVersion`), one version for all of Eolent (hub ADR 0024). The code of the module is unchanged.

## 0.2.0-alpha.9

**Upgrade from `0.2.0-alpha.8`:** this version needs the kernel and Parties `0.2.0-alpha.9` or later in the `0.2` minor. Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`), `Eolent.Parties` and `Eolent.Invoicing` to `0.2.0-alpha.9` in `Directory.Packages.props`, restore, and commit the `packages.lock.json` files it rewrites. Invoicing itself has no schema change in this release; **Parties has one** (`Person.NameKey` is widened to 255): add the migration its changelog names.

### Changed

- **Needs the kernel and Parties `0.2.0-alpha.9` or later** (the NuGet lower bound of the packages rises with it): an application still on alpha.8 of either raises both before restoring.
- **Built on the kernel and Parties `0.2.0-alpha.9`** (`EolentKernelVersion`, `EolentPartiesVersion`), one version for all of Eolent (hub ADR 0024). The code of the module is unchanged.

## 0.2.0-alpha.8

**Upgrade from `0.2.0-alpha.7`:** this version needs the kernel and Parties `0.2.0-alpha.8` or later in the `0.2` minor. Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`), `Eolent.Parties` and `Eolent.Invoicing` to `0.2.0-alpha.8` in `Directory.Packages.props`, then restore.

**Schema change:** the module ships no migrations, so the application adds one in its own project for `PaymentMethod`, `PaidAtConfirmation`, `PaymentState`, `PaidAmount`, `PaymentStateVersion` and `PaymentStateAsOf` of `invoicing_invoice` and `DefaultPaymentMethod` of `invoicing_seller`. Existing rows get `bankTransfer` and `false`.

### Added

- **A payment method on the invoice** (PRD I13), with a default on the seller, printed on the invoice.
- **Paid at confirmation** (PRD I14) for cash, card and QR payment.
- **A payment state** on a confirmed invoice (PRD I15), set by another module through `IInvoicePaymentState` (K3) only when the host adds `InvoicingModule` with `AcceptsPaymentState = true`; a new event `invoicing.invoice.payment-state-changed`.
- `ISellerLookup` (PRD K4).
- `invoicing.invoice.confirmed` also carries the confirmation time, the accounting currency, rate and total, the payment method and `paidAtConfirmation` (PRD K2). `InvoiceInfo` carries the last two. Both records get new positional parameters, which breaks code that constructs or deconstructs `InvoiceInfo` or the event's data record (a test fake, a subscriber). The new parameters come last: `InvoiceInfo(…, PaymentMethod, PaidAtConfirmation)`; the event data is `(InvoiceId, SellerId, CustomerCompanyId, DocumentNumber, GrandTotal, Currency, ConfirmedAt, AccountingCurrency, ConversionRate, AccountingGrandTotal, PaymentMethod, PaidAtConfirmation)`, in JSON in camel case.

### Changed

- **Needs the kernel and Parties `0.2.0-alpha.8` or later** (the NuGet lower bound of the packages rises with it): an application still on alpha.7 of either raises both before restoring.
- **Built on the kernel and Parties `0.2.0-alpha.8`** (`EolentKernelVersion`, `EolentPartiesVersion`), one version for all of Eolent (hub ADR 0024).

### Security

- **No change in exposure for these packages:** they have held `Microsoft.Bcl.Cryptography` at 10.0.16 since `0.2.0-alpha.7` (see below), which already fixes [GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg). What `0.2.0-alpha.8` changes is the kernel: its own dependency graph now resolves to the fixed version, so an application no longer needs this pin to be safe.

## 0.2.0-alpha.7

**Upgrade from `0.2.0-alpha.6`:** this version needs the kernel and Parties `0.2.0-alpha.7` or later in the `0.2` minor. Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`), `Eolent.Parties` and `Eolent.Invoicing` to `0.2.0-alpha.7` in `Directory.Packages.props`, then restore. The module has no schema change.

### Changed

- **Built on the kernel and Parties `0.2.0-alpha.7`** (`EolentKernelVersion`, `EolentPartiesVersion`), one version for all of Eolent (hub ADR 0024). The module's code and its description (`openapi/invoicing.v1.json`) did not change.
- **New transitive packages** from the kernel `0.2.0-alpha.7`: `Cronos` 0.13.0 and `PublicHoliday` 4.0.2.

### Security

- **`Microsoft.Bcl.Cryptography` is held at 10.0.16** (was 10.0.2, transitive), which fixes the high severity vulnerability [GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg). The packages now depend on it, so an application that installs `Eolent.Invoicing` gets 10.0.16.

## 0.2.0-alpha.6

**The version jumps from `0.2.0-alpha.2` to `0.2.0-alpha.6`:** from this release on, the whole of Eolent has one version (hub ADR 0024), so this module takes the version of the kernel it is released with. Versions `0.2.0-alpha.3` to `0.2.0-alpha.5` of these packages were never tagged or published.

**Upgrade from `0.2.0-alpha.2`:** this version needs the kernel `0.2.0-alpha.6` or later in the `0.2` minor. Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`), `Eolent.Parties` and `Eolent.Invoicing` to `0.2.0-alpha.6` in `Directory.Packages.props`, then restore. The packages now need `Eolent.Parties.Contracts` `0.2.0-alpha.6` or later (NuGet's lower bound), so Parties moves with Invoicing.

### Changed

- **Built on the kernel `0.2.0-alpha.6` and Parties `0.2.0-alpha.6`** (`EolentKernelVersion`, `EolentPartiesVersion`; Parties was `0.2.0-alpha.1`). The module's code did not change.
- **Transitive packages at 11.0.0**, from the kernel `0.2.0-alpha.6`: `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.DependencyInjection.Abstractions` and `Microsoft.Extensions.Logging.Abstractions` (were 10.0.15), and `System.Diagnostics.DiagnosticSource` (was 1.3.2). An application that pins `Microsoft.Extensions.*` at 10.x in its `Directory.Packages.props` moves those pins to 11.0.0.

## 0.2.0-alpha.2

**Upgrade from `0.2.0-alpha.1`:** this version needs the kernel `0.2.0-alpha.2` or later in the `0.2` minor, and works with Parties `0.2.0-alpha.1` or later in the `0.2` minor, so Parties does not have to move. In the application's `Directory.Packages.props` raise the kernel version (`EolentVersion` in an application made with `dotnet new eolent-saas`, which sets the `Eolent.Kernel*` packages) to `0.2.0-alpha.2` if it is lower, and `Eolent.Invoicing` to `0.2.0-alpha.2`, then restore. Taking Parties `0.2.0-alpha.2` as well is optional, once it is on nuget.org. There is no schema change; the endpoints behave as before, and a client generated from the description may now send a partial `application/json` PATCH body and handle the print link's `410`.

### Added

- **The OpenAPI description as a golden file**, `openapi/invoicing.v1.json`: `OpenApiTests` serves the description of a host with Invoicing and Parties (the kernel's `MapEolentOpenApi`, which also checks the manifests' operations) and fails when it differs from the file. The whole Parties surface is in it on purpose, not only the company search the screens of Invoicing call: the file is exactly what an application with both modules serves, so it is generated, not hand-trimmed. The React implementation, eolent-invoicing-react, generates its types from it. After changing an endpoint run the tests with `EOLENT_UPDATE_OPENAPI=1` and commit the file.

### Changed

- **Built on the kernel `0.2.0-alpha.2`** (`EolentKernelVersion`; Parties stays at `0.2.0-alpha.1`). Its OpenAPI generation no longer lists required properties in any body of a PATCH, because a PATCH reads every content type it accepts as a JSON Merge Patch: `openapi/invoicing.v1.json` loses the `required` lists of the fourteen `application/json` PATCH bodies (Invoicing and Parties), so a client generated from it may send a partial body with either content type. The kernel's release also pins old transitive packages to supported versions, which changes the lock files.
- **The print link declares its `410`**: `invoicingPrintLinksOpen` (`GET /api/v1/print/{token}`) answers a used, expired or unknown link with `410 Invoicing.PrintLink.Gone`, which the description now lists as a problem response (`.ProducesProblem(410)`, new in the kernel `0.2.0-alpha.2`), so a generated client can handle it. The behaviour did not change.

## 0.2.0-alpha.1 (the first release from this repository)

The Invoicing module leaves the kernel repository and becomes an add-on with a repository of its own (hub [ADR 0013](https://github.com/eolent/eolent/blob/main/docs/adr/0013-add-on-modules.md)). The package ids do not change: `0.1.0-alpha.1` was published from [eolent-dotnet](https://github.com/eolent/eolent-dotnet), with the kernel, and this is the next version. The history of the module's code came along (`git filter-repo`), so `git log` and `git blame` go back to its first commit. The module itself and its HTTP contract are unchanged since `0.1.0-alpha.1`.

**Upgrade from `0.1.0-alpha.1`:** this version needs the `0.2` kernel and Parties `0.2`. Move all three together, in one change: `EolentVersion`, `Eolent.Parties` and `Eolent.Invoicing` to `0.2.0-alpha.1` in `Directory.Packages.props`, then restore. There is no schema change.

### Changed

- **The manifest states the range of Parties it works with**: the dependency on `parties` in `module.json` has `versionRange` `>=0.2.0-alpha.1 <0.3.0`, so the kernel refuses at start an application whose Parties is outside it. CI checks that the Parties version the packages are built against is inside the range.

### Added

- The repository: CI (build, the module's tests, the architecture rules through the published `Eolent.Architecture` package, the data contract on a real PostgreSQL and SQL Server through the kernel's test packages, packages, licences, every PRD requirement has a test, the Parties range), the release workflow, and a nightly build against the kernel's `main` branch.
