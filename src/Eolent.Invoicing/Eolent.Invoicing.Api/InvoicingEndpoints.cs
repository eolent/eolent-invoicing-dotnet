using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Eolent.Invoicing.Api;

/// <summary>A line as the API shows it.</summary>
public sealed record InvoiceLineResponse(Guid Id, int Position, Guid? ProductId, string Narration, decimal Quantity, decimal? UnitPrice, Guid TaxRateId, decimal TaxRatePercent, decimal LineTotal, bool AgreedPrice, decimal DiscountPercent, decimal DiscountAmount);

/// <summary>A VAT row as the API shows it.</summary>
public sealed record VatRowResponse(decimal RatePercent, decimal Base, decimal Vat, decimal Total, decimal BaseAccounting, decimal VatAccounting, decimal TotalAccounting, decimal Discount);

/// <summary>A print link: the URL to open and when it stops being valid (one minute after it was made).</summary>
/// <param name="Url">The URL; the secret is in it and is never shown again.</param>
/// <param name="ExpiresAt">When the link expires.</param>
public sealed record PrintLinkResponse(string Url, DateTimeOffset ExpiresAt);

/// <summary>
/// An invoice as the API shows it: <c>id</c>, <c>createdAt</c> and <c>updatedAt</c> are on every persisted resource (spec/api-conventions.md section 4); <c>version</c> is the concurrency token, also sent as the <c>ETag</c>.
/// The totals and the VAT rows are null and empty for a draft; the legacy identifier is never shown (PRD G1). <c>creditedTotal</c> is what confirmed credit notes took off (zero or negative, PRD CN9), null for a draft.
/// </summary>
public sealed record InvoiceResponse(
    Guid Id,
    string Status,
    string? DocumentNumber,
    Guid SellerId,
    Guid CustomerCompanyId,
    string Currency,
    DateOnly IssueDate,
    DateOnly TaxPointDate,
    DateOnly DueDate,
    int PaymentTermDays,
    string? PrintLanguage,
    bool IsReverseCharge,
    Guid? BankAccountId,
    string? Note,
    decimal ConversionRate,
    decimal? TotalLines,
    decimal? GrandTotal,
    decimal? TotalLinesAccounting,
    decimal? GrandTotalAccounting,
    IReadOnlyList<InvoiceLineResponse> Lines,
    IReadOnlyList<VatRowResponse> VatRows,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ConfirmedAt,
    string PaymentMethod,
    bool PaidAtConfirmation,
    string? PaymentState,
    decimal? PaidAmount,
    long? PaymentStateVersion,
    DateTimeOffset? PaymentStateAsOf,
    decimal? CreditedTotal,
    decimal? CreditedTotalAccounting,
    decimal? Outstanding,
    InvoiceSourceResponse? Source,
    decimal DiscountPercent,
    decimal? Subtotal,
    IReadOnlyList<InstalmentResponse> Instalments,
    decimal? AmountDue,
    DateOnly? NextDueDate,
    InvoiceSnapshot? Snapshot);

/// <summary>One instalment (PRD IP1).</summary>
/// <param name="DueDate">The day it is due.</param>
/// <param name="Amount">The amount in the invoice currency.</param>
public sealed record InstalmentResponse(DateOnly DueDate, decimal Amount);

/// <summary>The body that sets the instalments of a draft as a whole.</summary>
/// <param name="Instalments">Two to sixty instalments with rising dates; empty removes them.</param>
public sealed record InstalmentsBody(IReadOnlyList<InstalmentRequest>? Instalments);

/// <summary>Where an invoice came from (PRD O5).</summary>
/// <param name="Module">The module.</param>
/// <param name="Type">The kind of the record.</param>
/// <param name="Id">The identifier of the record.</param>
/// <param name="Label">What a user reads of it.</param>
public sealed record InvoiceSourceResponse(string Module, string Type, string Id, string? Label);

/// <summary>The envelope of a list of invoices (spec/api-conventions.md section 5); the items carry no lines.</summary>
public sealed record InvoiceListResponse(IReadOnlyList<InvoiceResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>What a preview answers (PRD I7): the totals and the VAT rows, saved nowhere.</summary>
public sealed record InvoicePreviewResponse(decimal TotalLines, decimal GrandTotal, decimal TotalLinesAccounting, decimal GrandTotalAccounting, IReadOnlyList<VatRowResponse> VatRows, decimal Subtotal);

/// <summary>A bank account as the API shows it.</summary>
public sealed record BankAccountResponse(Guid Id, string Name, string? Iban, string? Swift, string? AccountNumber, bool IsDefault);

/// <summary>A number series as the API shows it.</summary>
public sealed record SeriesResponse(Guid Id, string DocumentType, string Format, long FirstCounter, string Status);

/// <summary>A seller as the API shows it.</summary>
public sealed record SellerResponse(
    Guid Id,
    Guid CompanyId,
    string DefaultCurrency,
    string AccountingCurrency,
    int DefaultPaymentTermDays,
    string? DefaultPrintLanguage,
    string Status,
    IReadOnlyList<BankAccountResponse> BankAccounts,
    IReadOnlyList<SeriesResponse> Series,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string DefaultPaymentMethod);

/// <summary>The list of sellers: a tenant has a handful, so it is one page.</summary>
public sealed record SellerListResponse(IReadOnlyList<SellerResponse> Items);

/// <summary>A tax rate as the API shows it.</summary>
public sealed record TaxRateResponse(Guid Id, string Name, decimal RatePercent, DateOnly? ValidFrom, DateOnly? ValidTo, bool IsStandard, string Status, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>The list of tax rates: a tenant has a handful, so it is one page.</summary>
public sealed record TaxRateListResponse(IReadOnlyList<TaxRateResponse> Items);

/// <summary>
/// The operations of the module. Each is declared once, with <c>EolentOperation</c>: the OpenAPI description and the manifest <c>operations</c> are generated from these declarations
/// (run the module's tests with <c>EOLENT_UPDATE_MANIFESTS=1</c> to rewrite <c>module.json</c>, then build and run them again to check).
/// </summary>
public static class InvoicingEndpoints
{
    /// <summary>The module's manifest name.</summary>
    public const string Module = "invoicing";

    private const string CursorPurpose = "invoicing-invoices";

    private static readonly ListQuerySpec InvoiceSpec = new()
    {
        Filterable =
        [
            new ListFilterSpec("sellerId", ListFilterType.Uuid),
            new ListFilterSpec("customerCompanyId", ListFilterType.Uuid),
            new ListFilterSpec("status"),
            new ListFilterSpec("issuedFrom"),
            new ListFilterSpec("issuedTo"),
            new ListFilterSpec("paymentState"),
            new ListFilterSpec("dueDate", ListFilterType.Text, true),
            new ListFilterSpec("unpaid"),
            new ListFilterSpec("overdue"),
        ],
        Sortable = ["createdAt", "dueDate"],
        DefaultSort = new ListSort("createdAt", Descending: true),
        Searchable = true,
    };

    /// <summary>Maps the operations of the module.</summary>
    public static IEndpointRouteBuilder MapEolentInvoicing(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        MapInvoices(endpoints);
        CreditNoteEndpoints.Map(endpoints);
        SendEndpoints.Map(endpoints);
        MapSellers(endpoints);
        MapTaxRates(endpoints);
        CatalogEndpoints.Map(endpoints);
        return endpoints;
    }

    private static void MapInvoices(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/invoices", (Func<HttpContext, InvoiceService, ListCursorCodec, Task<IResult>>)ListInvoicesAsync)
            .RequirePermission("Invoicing.Invoices.Read")
            .EolentOperation(Module, "invoicingInvoicesList", Tenancy.TenantScoped, "Invoice", "The invoices of the current tenant, newest first, without lines; filter[sellerId], filter[customerCompanyId], filter[status] (draft or confirmed), filter[issuedFrom] and filter[issuedTo] (yyyy-MM-dd); q finds a document number. Of confirmed invoices only: filter[paymentState] (any of unpaid, partlyPaid, paid, unknown), filter[dueDate] with [lt], [lte], [gt] or [gte], filter[unpaid]=true and filter[overdue]=true (due before asOf, today in UTC without it). sort=dueDate or -dueDate sorts by the due date.")
            .EolentList(InvoiceSpec)
            .WithQueryParameter("asOf", "string", "The day filter[overdue] asks about (yyyy-MM-dd), usually the date of the user; today in UTC without it.", format: "date")
            .Produces<InvoiceListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/invoices", (Func<HttpContext, InvoiceService, Task<IResult>>)CreateInvoiceAsync)
            .RequirePermission("Invoicing.Invoices.Create")
            .EolentOperation(Module, "invoicingInvoicesCreate", Tenancy.TenantScoped, "Invoice", "Create a draft invoice, with its lines when lines is given: all or nothing. The totals and the document number are not the client's.")
            .Idempotent()
            .Accepts<CreateInvoice>("application/json")
            .EmitsETag()
            .Produces<InvoiceResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/invoices/{invoiceId}", (Func<string, HttpContext, InvoiceService, Task<IResult>>)GetInvoiceAsync)
            .RequirePermission("Invoicing.Invoices.Read")
            .EolentOperation(Module, "invoicingInvoicesGet", Tenancy.TenantScoped, "Invoice", "One invoice with its lines, its instalments and, once confirmed, its VAT rows. amountDue and nextDueDate of an invoice in instalments are of the day asOf.")
            .WithQueryParameter("asOf", "string", "The day amountDue and nextDueDate are of (yyyy-MM-dd), usually the date of the user; today in UTC without it.", format: "date")
            .EmitsETag()
            .Produces<InvoiceResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/invoices/{invoiceId}", (Func<string, HttpContext, InvoiceService, Task<IResult>>)UpdateInvoiceAsync)
            .RequirePermission("Invoicing.Invoices.Update")
            .EolentOperation(Module, "invoicingInvoicesUpdate", Tenancy.TenantScoped, "Invoice", "Change a draft (JSON Merge Patch). lines, when present, is the whole set of lines, in order: a line with an id is changed, one without is new, one left out is deleted; all or nothing. A confirmed invoice is final: 409.")
            .Accepts<InvoicePatchBody>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<InvoiceResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/invoices/{invoiceId}", (Func<string, HttpContext, InvoiceService, Task<IResult>>)DeleteInvoiceAsync)
            .RequirePermission("Invoicing.Invoices.Delete")
            .EolentOperation(Module, "invoicingInvoicesDelete", Tenancy.TenantScoped, "Invoice", "Delete a draft with its lines. A confirmed invoice is never deleted.")
            .RequiresIfMatch()
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapPost("/api/v1/invoices/{invoiceId}/confirm", (Func<string, HttpContext, InvoiceService, Task<IResult>>)ConfirmAsync)
            .RequirePermission("Invoicing.Invoices.Confirm")
            .EolentOperation(Module, "invoicingInvoicesConfirm", Tenancy.TenantScoped, "Invoice", "Confirm a draft: compute the totals and the VAT rows, take the document number, freeze the parties as they are now. Final.")
            .Idempotent()
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<InvoiceResponse>(StatusCodes.Status200OK);
        endpoints.MapPut("/api/v1/invoices/{invoiceId}/instalments", (Func<string, HttpContext, InvoiceService, Task<IResult>>)SetInstalmentsAsync)
            .RequirePermission("Invoicing.Invoices.Update")
            .EolentOperation(Module, "invoicingInvoiceInstalmentsSet", Tenancy.TenantScoped, "Invoice", "Set the instalments of a draft as a whole: two to sixty with rising dates from the issue date on, or an empty list to remove them. The due date is the last of them; confirming asks that they add up to the grand total.")
            .Accepts<InstalmentsBody>("application/json").RequiresIfMatch().EmitsETag().Produces<InvoiceResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/invoices/{invoiceId}/preview", (Func<string, HttpContext, InvoiceService, Task<IResult>>)PreviewAsync)
            .RequirePermission("Invoicing.Invoices.Read")
            .EolentOperation(Module, "invoicingInvoicesPreview", Tenancy.TenantScoped, "Invoice", "The totals and VAT rows of the invoice as its lines are now, saved nowhere, with no number taken.")
            .Produces<InvoicePreviewResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/invoices/actions/preview", (Func<HttpContext, InvoiceService, Task<IResult>>)PreviewUnsavedAsync)
            .RequirePermission("Invoicing.Invoices.Read")
            .EolentOperation(Module, "invoicingInvoicesPreviewUnsaved", Tenancy.TenantScoped, "Invoice", "The computed values of a draft as typed, before it is saved: the body of a create, with the id of the invoice for a saved one. Computed as a save computes them; unfinished lines have no amount. Nothing is saved and no number is taken.")
            .Accepts<InvoicePreviewBody>("application/json")
            .Produces<DraftPreview>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/customers/{customerCompanyId}/credit-position", (Func<string, HttpContext, InvoiceService, Task<IResult>>)CreditPositionAsync)
            .RequirePermission("Invoicing.Invoices.Read")
            .EolentOperation(Module, "invoicingCustomerCreditPosition", Tenancy.TenantScoped, "Invoice", "What a customer owes against the credit limit: the limit, the open amount of unpaid and partly paid invoices in its currency, the amount of invoices without a payment state, and whether the open amount plus the draft of draftId is above the limit. A warning only: nothing is refused because of it.")
            .WithQueryParameter("draftId", "string", "A draft of this customer whose total is counted too.", format: "uuid")
            .Produces<CreditPosition>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/issued-documents/actions/complete", (Func<HttpContext, IssuedDocumentService, Task<IResult>>)CompleteIssuedAsync)
            .RequirePermission("Invoicing.IssuedDocuments.Complete")
            .EolentOperation(Module, "invoicingIssuedDocumentsComplete", Tenancy.TenantScoped, "Invoice", "Complete documents issued before they kept their own copy, at most 100 a call: add what a snapshot lacks and, with the PDF package, store the missing PDF. Repeat until nothing remains.")
            .Produces<CompletedDocuments>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/invoices/{invoiceId}/print", (Func<string, HttpContext, InvoiceService, Task<IResult>>)PrintAsync)
            .RequirePermission("Invoicing.Invoices.Read")
            .EolentOperation(Module, "invoicingInvoicesPrint", Tenancy.TenantScoped, "Invoice", "The printable invoice as an HTML page (print it to PDF from the browser), from the snapshot of the parties taken at confirmation. A draft is not printed: 409.")
            .Produces(StatusCodes.Status200OK, contentType: "text/html");
        endpoints.MapGet("/api/v1/invoices/{invoiceId}/pdf", (Func<string, HttpContext, InvoiceService, Task<IResult>>)PdfAsync)
            .RequirePermission("Invoicing.Invoices.Read")
            .EolentOperation(Module, "invoicingInvoicesPdf", Tenancy.TenantScoped, "Invoice", "The confirmed invoice as a PDF file made by the server, with what the printable page shows. A draft is refused (409); so is a character no font has (Invoicing.Pdf.CharacterNotSupported), and an application without the PDF package answers Invoicing.Pdf.NotAvailable (409).")
            .Produces(StatusCodes.Status200OK, contentType: "application/pdf")
            .ProducesProblem(StatusCodes.Status409Conflict);
        endpoints.MapPost("/api/v1/invoices/{invoiceId}/print-link", (Func<string, HttpContext, InvoiceService, PrintLinkService, Task<IResult>>)CreatePrintLinkAsync)
            .RequirePermission("Invoicing.Invoices.Read")
            .EolentOperation(Module, "invoicingInvoicesPrintLinkCreate", Tenancy.TenantScoped, "Invoice", "A print link: a URL on this API that opens the printable page of a confirmed invoice once, within one minute, without any other credential. A draft is not printed: 409.")
            .Produces<PrintLinkResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/print/{token}", (Func<string, HttpContext, PrintLinkService, Task<IResult>>)OpenPrintLinkAsync)
            .EolentOperation(Module, "invoicingPrintLinksOpen", Tenancy.None, null, "The printable invoice or credit note of a print link, as an HTML page with a strict Content-Security-Policy. The link is the only credential; it is consumed by the first request, and a repeat, an expired or an unknown link is 410.")
            .Produces(StatusCodes.Status200OK, contentType: "text/html")
            .ProducesProblem(StatusCodes.Status410Gone);
        endpoints.MapPost("/api/v1/invoices/{invoiceId}/duplicate", (Func<string, HttpContext, InvoiceService, Task<IResult>>)DuplicateAsync)
            .RequirePermission("Invoicing.Invoices.Create")
            .EolentOperation(Module, "invoicingInvoicesDuplicate", Tenancy.TenantScoped, "Invoice", "Copy an invoice into a new draft: the header with today's dates and the lines, no number.")
            .Idempotent()
            .EmitsETag()
            .Produces<InvoiceResponse>(StatusCodes.Status201Created);
        endpoints.MapPost("/api/v1/invoices/{invoiceId}/lines", (Func<string, HttpContext, InvoiceService, Task<IResult>>)AddLineAsync)
            .RequirePermission("Invoicing.Invoices.Update")
            .EolentOperation(Module, "invoicingInvoiceLinesCreate", Tenancy.TenantScoped, "Invoice", "Add a line to a draft: a unit price (the total is quantity times it) or a typed total. Answers with the invoice.")
            .Idempotent()
            .Accepts<CreateLine>("application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<InvoiceResponse>(StatusCodes.Status201Created);
        endpoints.MapPatch("/api/v1/invoices/{invoiceId}/lines/{lineId}", (Func<string, string, HttpContext, InvoiceService, Task<IResult>>)UpdateLineAsync)
            .RequirePermission("Invoicing.Invoices.Update")
            .EolentOperation(Module, "invoicingInvoiceLinesUpdate", Tenancy.TenantScoped, "Invoice", "Change a line of a draft (JSON Merge Patch). Answers with the invoice.")
            .Accepts<LinePatchBody>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<InvoiceResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/invoices/{invoiceId}/lines/{lineId}", (Func<string, string, HttpContext, InvoiceService, Task<IResult>>)DeleteLineAsync)
            .RequirePermission("Invoicing.Invoices.Update")
            .EolentOperation(Module, "invoicingInvoiceLinesDelete", Tenancy.TenantScoped, "Invoice", "Remove a line of a draft. Answers with the invoice.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<InvoiceResponse>(StatusCodes.Status200OK);
    }

    private static void MapSellers(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/sellers", (Func<HttpContext, SellerService, Task<IResult>>)ListSellersAsync)
            .RequirePermission("Invoicing.Catalog.Read")
            .EolentOperation(Module, "invoicingSellersList", Tenancy.TenantScoped, "Seller", "The sellers of the tenant with their bank accounts and series; includeDeactivated=true adds the deactivated ones.")
            .WithQueryParameter("includeDeactivated", "boolean", "true adds the deactivated records to the answer.").Produces<SellerListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/sellers", (Func<HttpContext, SellerService, Task<IResult>>)CreateSellerAsync)
            .RequirePermission("Invoicing.Sellers.Manage")
            .EolentOperation(Module, "invoicingSellersCreate", Tenancy.TenantScoped, "Seller", "Register a Parties company as a seller.")
            .Idempotent()
            .Accepts<CreateSeller>("application/json")
            .EmitsETag()
            .Produces<SellerResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/sellers/{sellerId}", (Func<string, HttpContext, SellerService, Task<IResult>>)GetSellerAsync)
            .RequirePermission("Invoicing.Catalog.Read")
            .EolentOperation(Module, "invoicingSellersGet", Tenancy.TenantScoped, "Seller", "One seller with its bank accounts and series.")
            .EmitsETag()
            .Produces<SellerResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/sellers/{sellerId}", (Func<string, HttpContext, SellerService, Task<IResult>>)UpdateSellerAsync)
            .RequirePermission("Invoicing.Sellers.Manage")
            .EolentOperation(Module, "invoicingSellersUpdate", Tenancy.TenantScoped, "Seller", "Change the defaults of a seller (JSON Merge Patch).")
            .Accepts<SellerPatchBody>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<SellerResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/sellers/{sellerId}/deactivate", (Func<string, HttpContext, SellerService, Task<IResult>>)DeactivateSellerAsync)
            .RequirePermission("Invoicing.Sellers.Manage")
            .EolentOperation(Module, "invoicingSellersDeactivate", Tenancy.TenantScoped, "Seller", "Deactivate a seller: no new invoice, the old ones stay.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<SellerResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/sellers/{sellerId}/reactivate", (Func<string, HttpContext, SellerService, Task<IResult>>)ReactivateSellerAsync)
            .RequirePermission("Invoicing.Sellers.Manage")
            .EolentOperation(Module, "invoicingSellersReactivate", Tenancy.TenantScoped, "Seller", "Reactivate a seller.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<SellerResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/sellers/{sellerId}/bank-accounts", (Func<string, HttpContext, SellerService, Task<IResult>>)AddBankAccountAsync)
            .RequirePermission("Invoicing.Sellers.Manage")
            .EolentOperation(Module, "invoicingSellerBankAccountsCreate", Tenancy.TenantScoped, "Seller", "Add a bank account to a seller; the first is the default. Answers with the seller.")
            .Idempotent()
            .Accepts<CreateBankAccount>("application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<SellerResponse>(StatusCodes.Status201Created);
        endpoints.MapPost("/api/v1/sellers/{sellerId}/bank-accounts/{accountId}/make-default", (Func<string, string, HttpContext, SellerService, Task<IResult>>)MakeDefaultAsync)
            .RequirePermission("Invoicing.Sellers.Manage")
            .EolentOperation(Module, "invoicingSellerBankAccountsMakeDefault", Tenancy.TenantScoped, "Seller", "Make a bank account the default one. Answers with the seller.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<SellerResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/sellers/{sellerId}/series", (Func<string, HttpContext, SellerService, Task<IResult>>)AddSeriesAsync)
            .RequirePermission("Invoicing.Sellers.Manage")
            .EolentOperation(Module, "invoicingSellerSeriesCreate", Tenancy.TenantScoped, "Seller", "Start a number series for a seller's invoices or credit notes (documentType) and retire the active one of that type. Answers with the seller.")
            .Idempotent()
            .Accepts<CreateSeries>("application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<SellerResponse>(StatusCodes.Status201Created);
    }

    private static void MapTaxRates(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/tax-rates", (Func<HttpContext, TaxRateService, Task<IResult>>)ListRatesAsync)
            .RequirePermission("Invoicing.Catalog.Read")
            .EolentOperation(Module, "invoicingTaxRatesList", Tenancy.TenantScoped, "TaxRate", "The tax rates by percent; includeDeactivated=true adds the deactivated ones.")
            .WithQueryParameter("includeDeactivated", "boolean", "true adds the deactivated records to the answer.").Produces<TaxRateListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/tax-rates", (Func<HttpContext, TaxRateService, Task<IResult>>)CreateRateAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(Module, "invoicingTaxRatesCreate", Tenancy.TenantScoped, "TaxRate", "Create a tax rate.")
            .Idempotent()
            .Accepts<CreateTaxRate>("application/json")
            .EmitsETag()
            .Produces<TaxRateResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/tax-rates/{taxRateId}", (Func<string, HttpContext, TaxRateService, Task<IResult>>)GetRateAsync)
            .RequirePermission("Invoicing.Catalog.Read")
            .EolentOperation(Module, "invoicingTaxRatesGet", Tenancy.TenantScoped, "TaxRate", "One tax rate.")
            .EmitsETag()
            .Produces<TaxRateResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/tax-rates/{taxRateId}", (Func<string, HttpContext, TaxRateService, Task<IResult>>)UpdateRateAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(Module, "invoicingTaxRatesUpdate", Tenancy.TenantScoped, "TaxRate", "Change a tax rate (JSON Merge Patch). Lines keep the percent they were written with.")
            .Accepts<TaxRatePatchBody>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<TaxRateResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/tax-rates/{taxRateId}/deactivate", (Func<string, HttpContext, TaxRateService, Task<IResult>>)DeactivateRateAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(Module, "invoicingTaxRatesDeactivate", Tenancy.TenantScoped, "TaxRate", "Deactivate a tax rate: no new line uses it.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<TaxRateResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/tax-rates/{taxRateId}/reactivate", (Func<string, HttpContext, TaxRateService, Task<IResult>>)ReactivateRateAsync)
            .RequirePermission("Invoicing.Catalog.Manage")
            .EolentOperation(Module, "invoicingTaxRatesReactivate", Tenancy.TenantScoped, "TaxRate", "Reactivate a tax rate.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<TaxRateResponse>(StatusCodes.Status200OK);
    }

    /// <summary>The body of an invoice change, for the OpenAPI description: <c>null</c> clears the optional properties.</summary>
    public sealed record InvoicePatchBody(Guid? CustomerCompanyId, string? Currency, DateOnly? IssueDate, DateOnly? TaxPointDate, DateOnly? DueDate, int? PaymentTermDays, string? PrintLanguage, bool? IsReverseCharge, Guid? BankAccountId, string? Note, decimal? ConversionRate, string? PaymentMethod, bool? PaidAtConfirmation, decimal? DiscountPercent, IReadOnlyList<InvoiceLineBody>? Lines = null);

    /// <summary>The body of a preview of unsaved input (PRD I17), for the OpenAPI description: the body of a create with the <c>id</c> of a saved invoice.</summary>
    public sealed record InvoicePreviewBody(Guid? Id, Guid? SellerId, Guid? CustomerCompanyId, DateOnly? IssueDate, string? Currency, DateOnly? TaxPointDate, decimal? DiscountPercent, decimal? ConversionRate, IReadOnlyList<InvoiceLineBody>? Lines);

    /// <summary>The body of a line change, for the OpenAPI description.</summary>
    public sealed record LinePatchBody(string? Narration, decimal? Quantity, decimal? UnitPrice, decimal? LineTotal, Guid? TaxRateId, Guid? ProductId, decimal? DiscountPercent);

    /// <summary>The body of a seller change, for the OpenAPI description.</summary>
    public sealed record SellerPatchBody(string? DefaultCurrency, string? AccountingCurrency, int? DefaultPaymentTermDays, string? DefaultPrintLanguage, string? DefaultPaymentMethod);

    /// <summary>The body of a tax rate change, for the OpenAPI description.</summary>
    public sealed record TaxRatePatchBody(string? Name, decimal? RatePercent, DateOnly? ValidFrom, DateOnly? ValidTo, bool? IsStandard);

    private static readonly string[] InvoicePatchNames = ["customerCompanyId", "currency", "issueDate", "taxPointDate", "dueDate", "paymentTermDays", "printLanguage", "isReverseCharge", "bankAccountId", "note", "conversionRate", "paymentMethod", "paidAtConfirmation", "discountPercent"];
    private static readonly string[] InvoicePatchNumbers = ["paymentTermDays", "conversionRate", "discountPercent"];
    private static readonly string[] InvoicePatchBooleans = ["isReverseCharge", "paidAtConfirmation"];
    private static readonly string[] LinePatchNames = ["narration", "quantity", "unitPrice", "lineTotal", "taxRateId", "productId", "discountPercent"];
    private static readonly string[] LinePatchNumbers = ["quantity", "unitPrice", "lineTotal", "discountPercent"];
    private static readonly string[] SellerPatchNames = ["defaultCurrency", "accountingCurrency", "defaultPaymentTermDays", "defaultPrintLanguage", "defaultPaymentMethod"];
    private static readonly string[] SellerPatchNumbers = ["defaultPaymentTermDays"];
    private static readonly string[] TaxRatePatchNumbers = ["ratePercent"];

    private static VatRowResponse Show(InvoiceVatRow r) => new(r.RatePercent, r.Base, r.Vat, r.Total, r.BaseAccounting, r.VatAccounting, r.TotalAccounting, r.Discount);

    private static InvoiceResponse Show(Invoice i, DateOnly asOf, bool withLines = true) => new(
        i.Id, i.Status, i.DocumentNumber, i.SellerId, i.CustomerCompanyId, i.Currency, i.IssueDate, i.TaxPointDate, i.DueDate, i.PaymentTermDays, i.PrintLanguage, i.IsReverseCharge, i.BankAccountId, i.Note, i.ConversionRate,
        i.TotalLines, i.GrandTotal, i.TotalLinesAccounting, i.GrandTotalAccounting,
        withLines ? [.. i.Lines.OrderBy(static l => l.Position).Select(static l => new InvoiceLineResponse(l.Id, l.Position, l.ProductId, l.Narration, l.Quantity, l.UnitPrice, l.TaxRateId, l.TaxRatePercent, l.LineTotal, l.AgreedPrice, l.DiscountPercent, l.UnitPrice is { } unit ? InvoiceCalculator.LineTotal(l.Quantity, unit) - l.LineTotal : 0m))] : [],
        withLines ? [.. i.VatRows.OrderBy(static r => r.RatePercent).Select(Show)] : [],
        i.Version, i.CreatedAt, i.UpdatedAt, i.ConfirmedAt, i.PaymentMethod, i.PaidAtConfirmation, i.PaymentState, i.PaidAmount, i.PaymentStateVersion, i.PaymentStateAsOf,
        i.IsDraft ? null : i.CreditedTotal, i.IsDraft ? null : i.CreditedTotalAccounting, i.Outstanding, i.SourceModule is null ? null : new InvoiceSourceResponse(i.SourceModule, i.SourceType!, i.SourceId!, i.SourceLabel), i.DiscountPercent, i.TotalLines is { } sum ? sum + i.VatRows.Sum(static r => r.Discount) : null,
        [.. i.Instalments.OrderBy(static r => r.DueDate).Select(static r => new InstalmentResponse(r.DueDate, r.Amount))], i.AmountDue(asOf), i.NextDueDate(asOf), CopyOf(i, withLines));

    /// <summary>The copy a confirmed document keeps (PRD IS2); a list carries it without the lines and the words.</summary>
    internal static InvoiceSnapshot? CopyOf(Invoice i, bool withLines)
    {
        if (i.IsDraft || i.Snapshot is null)
        {
            return null;
        }

        var copy = DocumentCopies.Read(i.Snapshot);
        return withLines ? copy : copy with { Lines = null, Labels = null };
    }

    private static SellerResponse Show(Seller s) => new(
        s.Id, s.CompanyId, s.DefaultCurrency, s.AccountingCurrency, s.DefaultPaymentTermDays, s.DefaultPrintLanguage, s.Status,
        [.. s.BankAccounts.OrderBy(static a => a.CreatedAt).ThenBy(static a => a.Id).Select(static a => new BankAccountResponse(a.Id, a.Name, a.Iban, a.Swift, a.AccountNumber, a.IsDefault))],
        [.. s.Series.OrderBy(static x => x.CreatedAt).ThenBy(static x => x.Id).Select(static x => new SeriesResponse(x.Id, x.DocumentType, x.Format, x.FirstCounter, x.Status))],
        s.Version, s.CreatedAt, s.UpdatedAt, s.DefaultPaymentMethod);

    private static TaxRateResponse Show(TaxRate r) => new(r.Id, r.Name, r.RatePercent, r.ValidFrom, r.ValidTo, r.IsStandard, r.Status, r.Version, r.CreatedAt, r.UpdatedAt);

    private static async Task<T> ReadBodyAsync<T>(HttpContext context)
        => await context.Request.ReadFromJsonAsync<T>(context.RequestAborted).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);

    private static async Task<JsonElement> ReadPatchAsync(HttpContext context)
        => await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();

    private static async Task<IResult> CreateInvoiceAsync(HttpContext context, InvoiceService service)
    {
        var asOf = AsOf(context);
        var body = await ReadPatchAsync(context).ConfigureAwait(false);
        // The header of a create is read whatever the casing of its names, so are its lines: none is left out without a word.
        var lines = ReadLines(body, nullIsEmpty: true, StringComparison.OrdinalIgnoreCase);
        var request = ReadCreate(context, body);
        var invoice = lines is null
            ? await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false)
            : await service.CreateWithLinesAsync(request, lines, MaxLines(context), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(invoice);
        return Results.Created($"/api/v1/invoices/{invoice.Id}", Show(invoice, asOf));
    }

    // The header of a create; the lines are read on their own, so that a wrong value in one is refused with its place.
    private static CreateInvoice ReadCreate(HttpContext context, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        var header = JsonObject.Create(body)!;
        foreach (var name in header.Select(static p => p.Key).Where(static k => k.Equals("lines", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            header.Remove(name);
        }

        var options = context.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        return header.Deserialize<CreateInvoice>(options)!;
    }

    // The lines of a body, null when it has none. In a change, null is refused, so that a client that writes it by mistake removes nothing.
    private static List<JsonElement>? ReadLines(JsonElement body, bool nullIsEmpty, StringComparison casing = StringComparison.Ordinal)
    {
        var found = body.ValueKind == JsonValueKind.Object ? body.EnumerateObject().Where(p => p.Name.Equals("lines", casing)).Select(static p => (JsonElement?)p.Value).LastOrDefault() : null;
        if (found is not { } lines || (nullIsEmpty && lines.ValueKind == JsonValueKind.Null))
        {
            return null;
        }

        return lines.ValueKind == JsonValueKind.Array ? [.. lines.EnumerateArray()] : throw new EolentValidationException([ValidationItem.Invalid("/lines")]);
    }

    // The most lines of a whole save: Invoicing:MaxLines of the configuration, up to 2,000.
    private static int MaxLines(HttpContext context)
        => int.TryParse(context.RequestServices.GetService<IConfiguration>()?["Invoicing:MaxLines"], NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit > 0
            ? limit
            : InvoiceService.DefaultMaxLines;

    private static async Task<IResult> PreviewUnsavedAsync(HttpContext context, InvoiceService service)
        => Results.Ok(await service.PreviewDraftAsync(await ReadPatchAsync(context).ConfigureAwait(false), MaxLines(context), context.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> GetInvoiceAsync(string invoiceId, HttpContext context, InvoiceService service)
    {
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(invoice);
        return Results.Ok(Show(invoice, AsOf(context)));
    }

    private static async Task<IResult> UpdateInvoiceAsync(string invoiceId, HttpContext context, InvoiceService service)
    {
        var asOf = AsOf(context);
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);

        // The precondition comes before the body is looked at: a stale or missing If-Match is 412 or 428 whatever the body says.
        context.Request.CheckIfMatch(invoice);
        var body = await ReadPatchAsync(context).ConfigureAwait(false);
        var patch = Patch.Read(body, InvoicePatchNames, InvoicePatchBooleans, InvoicePatchNumbers);
        if (ReadLines(body, nullIsEmpty: false) is { } lines)
        {
            await service.UpdateWithLinesAsync(invoice, patch, lines, MaxLines(context), context.RequestAborted).ConfigureAwait(false);
        }
        else
        {
            await service.UpdateAsync(invoice, patch, context.RequestAborted).ConfigureAwait(false);
        }
        context.Response.SetETag(invoice);
        return Results.Ok(Show(invoice, asOf));
    }

    private static async Task<IResult> DeleteInvoiceAsync(string invoiceId, HttpContext context, InvoiceService service)
    {
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(invoice);
        await service.DeleteDraftAsync(invoice, context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> ConfirmAsync(string invoiceId, HttpContext context, InvoiceService service)
    {
        var asOf = AsOf(context);
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(invoice);
        await service.ConfirmAsync(invoice, context.RequestAborted).ConfigureAwait(false);
        await InvoicePdfResponse.KeepAsync(invoice, context).ConfigureAwait(false);
        context.Response.SetETag(invoice);
        return Results.Ok(Show(invoice, asOf));
    }

    private static async Task<IResult> SetInstalmentsAsync(string invoiceId, HttpContext context, InvoiceService service)
    {
        var asOf = AsOf(context);
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(invoice);
        InstalmentsBody? body;
        try
        {
            body = await context.Request.ReadFromJsonAsync<InstalmentsBody>(context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        await service.SetInstalmentsAsync(invoice, body?.Instalments ?? throw new EolentValidationException([ValidationItem.Required("/instalments")]), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(invoice);
        return Results.Ok(Show(invoice, asOf));
    }

    private static async Task<IResult> PreviewAsync(string invoiceId, HttpContext context, InvoiceService service)
    {
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        var totals = InvoiceService.Preview(invoice);
        return Results.Ok(new InvoicePreviewResponse(totals.TotalLines, totals.GrandTotal, totals.TotalLinesAccounting, totals.GrandTotalAccounting,
            [.. totals.Rows.Select(static r => new VatRowResponse(r.RatePercent, r.Base, r.Vat, r.Total, r.BaseAccounting, r.VatAccounting, r.TotalAccounting, r.Discount))], totals.TotalLines + totals.Rows.Sum(static r => r.Discount)));
    }

    private static async Task<IResult> CreditPositionAsync(string customerCompanyId, HttpContext context, InvoiceService service)
    {
        var id = ParseId(customerCompanyId);
        var text = context.Request.Query["draftId"];
        Guid? draft = text.Count == 0 ? null : text.Count == 1 && Guid.TryParse(text[0], out var parsed) ? parsed : throw new EolentValidationException([ValidationItem.InvalidParameter("draftId")]);
        return Results.Ok(await service.GetCreditPositionAsync(id, draft, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> PrintAsync(string invoiceId, HttpContext context, InvoiceService service)
    {
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        return invoice.IsDraft ? throw EolentException.Of("Invoicing.Invoice.NotConfirmed", 409) : Results.Content(InvoicePrint.Render(invoice), "text/html; charset=utf-8");
    }

    private static async Task<IResult> PdfAsync(string invoiceId, HttpContext context, InvoiceService service)
    {
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        return invoice.IsDraft ? throw EolentException.Of("Invoicing.Invoice.NotConfirmed", 409) : await InvoicePdfResponse.OfAsync(invoice, context).ConfigureAwait(false);
    }

    private static async Task<IResult> CompleteIssuedAsync(HttpContext context, IssuedDocumentService service)
        => Results.Ok(await service.CompleteAsync(
            document => InvoicePdfResponse.Render(document, context.RequestServices),
            static document => InvoicePdfResponse.FileName(document.DocumentNumber!),
            context.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> CreatePrintLinkAsync(string invoiceId, HttpContext context, InvoiceService invoices, PrintLinkService links)
    {
        var invoice = await invoices.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        return await PrintLinkAsync(invoice, context, links).ConfigureAwait(false);
    }

    internal static async Task<IResult> PrintLinkAsync(Invoice document, HttpContext context, PrintLinkService links)
    {
        var link = await links.CreateAsync(document, context.RequestAborted).ConfigureAwait(false);
        // The public address of the API: configured (Invoicing:PublicBaseUrl) behind a proxy that does not forward the host reliably, otherwise the address the request came to.
        var configured = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<Microsoft.Extensions.Configuration.IConfiguration>(context.RequestServices)?["Invoicing:PublicBaseUrl"];
        var origin = string.IsNullOrWhiteSpace(configured) ? $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}" : configured.TrimEnd('/');
        var url = $"{origin}/api/v1/print/{link.Token}";
        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(new PrintLinkResponse(url, link.ExpiresAt), statusCode: StatusCodes.Status201Created);
    }

    // The page of a print link (PRD I12): no credential but the link, no script, no frames, no outside resources, never cached, no referrer. Nothing here logs the link.
    private static async Task<IResult> OpenPrintLinkAsync(string token, HttpContext context, PrintLinkService links)
    {
        var invoice = await links.OpenAsync(token, context.RequestAborted).ConfigureAwait(false) ?? throw EolentException.Of("Invoicing.PrintLink.Gone", 410);
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-store";
        return Results.Content(InvoicePrint.Render(invoice), "text/html; charset=utf-8");
    }

    private static async Task<IResult> DuplicateAsync(string invoiceId, HttpContext context, InvoiceService service)
    {
        var asOf = AsOf(context);
        var source = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        var copy = await service.DuplicateAsync(source, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(copy);
        return Results.Created($"/api/v1/invoices/{copy.Id}", Show(copy, asOf));
    }

    private static async Task<IResult> AddLineAsync(string invoiceId, HttpContext context, InvoiceService service)
    {
        var asOf = AsOf(context);
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(invoice);
        var line = await service.AddLineAsync(invoice, await ReadBodyAsync<CreateLine>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(invoice);
        return Results.Created($"/api/v1/invoices/{invoice.Id}/lines/{line.Id}", Show(invoice, asOf));
    }

    private static async Task<IResult> UpdateLineAsync(string invoiceId, string lineId, HttpContext context, InvoiceService service)
    {
        var asOf = AsOf(context);
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(invoice);
        var patch = Patch.Read(await ReadPatchAsync(context).ConfigureAwait(false), LinePatchNames, null, LinePatchNumbers);
        await service.UpdateLineAsync(invoice, ParseId(lineId), patch, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(invoice);
        return Results.Ok(Show(invoice, asOf));
    }

    private static async Task<IResult> DeleteLineAsync(string invoiceId, string lineId, HttpContext context, InvoiceService service)
    {
        var asOf = AsOf(context);
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(invoice);
        await service.RemoveLineAsync(invoice, ParseId(lineId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(invoice);
        return Results.Ok(Show(invoice, asOf));
    }

    private static async Task<IResult> ListInvoicesAsync(HttpContext context, InvoiceService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, InvoiceSpec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort is not ({ Property: "createdAt", Descending: true } or { Property: "dueDate" }))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var order = sort.Property == "createdAt" ? InvoiceOrder.Newest : sort.Descending ? InvoiceOrder.DueDateDescending : InvoiceOrder.DueDate;
        var asOf = AsOf(context);
        // Several values are refused, never left out without a word.
        object? Single(string name) => !request.Equal.TryGetValue(name, out var values) ? null
            : values.Count == 1 ? values[0] : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[" + name + "]")]);
        Guid? One(string name) => (Guid?)Single(name);
        string? Text(string name) => Single(name) is { } value ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
        DateOnly? Day(string name) => !request.Equal.ContainsKey(name)
            ? null
            : DateOnly.TryParseExact(Text(name), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[" + name + "]")]);
        var status = Text("status");
        if (status is not (null or InvoiceStatuses.Draft or InvoiceStatuses.Confirmed))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[status]")]);
        }

        var states = request.Equal.TryGetValue("paymentState", out var given) ? given.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture)!).Distinct().ToList() : [];
        if (states.Any(static s => s is not (PaymentStates.Unpaid or PaymentStates.PartlyPaid or PaymentStates.Paid or PaymentStates.Unknown)))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[paymentState]")]);
        }

        // A view is either asked for or not: there is no list of what is not unpaid or not overdue.
        bool Asked(string name) => request.Equal.ContainsKey(name)
            && (Text(name) == "true" ? true : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[" + name + "]")]));
        var (dueFrom, dueTo) = DueRange(request.Ranges, Day("dueDate"));
        var filter = new InvoiceFilter(One("sellerId"), One("customerCompanyId"), status, Day("issuedFrom"), Day("issuedTo"), request.Search)
        {
            PaymentStates = states,
            DueFrom = dueFrom,
            DueTo = dueTo,
            Unpaid = Asked("unpaid"),
            OverdueOn = Asked("overdue") ? asOf : null,
            Order = order,
        };
        InvoicePosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new InvoicePosition(created, id);
            if (order != InvoiceOrder.Newest)
            {
                // The cursor of this order carries the due date where the other carries the time of creation.
                after = after with { DueDate = DateOnly.FromDateTime(created.UtcDateTime) };
            }
        }

        int? total = request.IncludeTotal ? await service.CountAsync(filter, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(request.Limit, after, filter, context.RequestAborted).ConfigureAwait(false);
        string? next = null;
        if (page.HasMore)
        {
            var last = page.Items[^1];
            var key = order == InvoiceOrder.Newest ? last.CreatedAt.UtcDateTime : last.DueDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            next = codec.Encode(CursorPurpose, request, [key.ToString("O", CultureInfo.InvariantCulture), last.Id.ToString()]);
        }

        return Results.Json(new InvoiceListResponse([.. page.Items.Select(i => Show(i, asOf, false))], next, total));
    }

    // The day a question about overdue or due amounts is asked about (PRD L3): the client's, or today in UTC. A write reads it first, so that a wrong one is refused before anything is saved.
    private static DateOnly AsOf(HttpContext context)
    {
        var text = context.Request.Query["asOf"];
        if (text.Count == 0)
        {
            var time = context.RequestServices.GetService(typeof(TimeProvider)) as TimeProvider ?? TimeProvider.System;
            return DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        }

        return text.Count == 1 && DateOnly.TryParseExact(text[0], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : throw new EolentValidationException([ValidationItem.InvalidParameter("asOf")]);
    }

    // filter[dueDate] and its bounds as one range of days, both ends included; several bounds on one side narrow it.
    private static (DateOnly? From, DateOnly? To) DueRange(IEnumerable<ListRange> ranges, DateOnly? equal)
    {
        var from = equal;
        var to = equal;
        foreach (var range in ranges.Where(static r => r.Property == "dueDate"))
        {
            if (!DateOnly.TryParseExact(Convert.ToString(range.Value, CultureInfo.InvariantCulture), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("filter[dueDate]")]);
            }

            // A strict bound at the edge of the calendar leaves no day: a range that ends before it starts.
            if ((range.Operator == "gt" && day == DateOnly.MaxValue) || (range.Operator == "lt" && day == DateOnly.MinValue))
            {
                return (DateOnly.MaxValue, DateOnly.MinValue);
            }

            if (range.Operator is "gt" or "gte")
            {
                var bound = range.Operator == "gt" ? day.AddDays(1) : day;
                from = from is { } f && f > bound ? f : bound;
            }
            else
            {
                var bound = range.Operator == "lt" ? day.AddDays(-1) : day;
                to = to is { } t && t < bound ? t : bound;
            }
        }

        return (from, to);
    }

    private static async Task<IResult> ListSellersAsync(HttpContext context, SellerService service)
    {
        var all = bool.TryParse(context.Request.Query["includeDeactivated"], out var includeDeactivated) && includeDeactivated;
        return Results.Json(new SellerListResponse([.. (await service.ListAsync(all, context.RequestAborted).ConfigureAwait(false)).Select(Show)]));
    }

    private static async Task<IResult> CreateSellerAsync(HttpContext context, SellerService service)
    {
        var seller = await service.CreateAsync(await ReadBodyAsync<CreateSeller>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(seller);
        return Results.Created($"/api/v1/sellers/{seller.Id}", Show(seller));
    }

    private static async Task<IResult> GetSellerAsync(string sellerId, HttpContext context, SellerService service)
    {
        var seller = await service.GetRequiredAsync(ParseId(sellerId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(seller);
        return Results.Ok(Show(seller));
    }

    private static async Task<IResult> UpdateSellerAsync(string sellerId, HttpContext context, SellerService service)
    {
        var seller = await service.GetRequiredAsync(ParseId(sellerId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(seller);
        var patch = Patch.Read(await ReadPatchAsync(context).ConfigureAwait(false), SellerPatchNames, null, SellerPatchNumbers);
        await service.UpdateAsync(seller, patch, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(seller);
        return Results.Ok(Show(seller));
    }

    private static async Task<IResult> DeactivateSellerAsync(string sellerId, HttpContext context, SellerService service)
    {
        var seller = await service.GetRequiredAsync(ParseId(sellerId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(seller);
        await service.DeactivateAsync(seller, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(seller);
        return Results.Ok(Show(seller));
    }

    private static async Task<IResult> ReactivateSellerAsync(string sellerId, HttpContext context, SellerService service)
    {
        var seller = await service.GetRequiredAsync(ParseId(sellerId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(seller);
        await service.ReactivateAsync(seller, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(seller);
        return Results.Ok(Show(seller));
    }

    private static async Task<IResult> AddBankAccountAsync(string sellerId, HttpContext context, SellerService service)
    {
        var seller = await service.GetRequiredAsync(ParseId(sellerId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(seller);
        var account = await service.AddBankAccountAsync(seller, await ReadBodyAsync<CreateBankAccount>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(seller);
        return Results.Created($"/api/v1/sellers/{seller.Id}/bank-accounts/{account.Id}", Show(seller));
    }

    private static async Task<IResult> MakeDefaultAsync(string sellerId, string accountId, HttpContext context, SellerService service)
    {
        var seller = await service.GetRequiredAsync(ParseId(sellerId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(seller);
        await service.MakeDefaultAsync(seller, ParseId(accountId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(seller);
        return Results.Ok(Show(seller));
    }

    private static async Task<IResult> AddSeriesAsync(string sellerId, HttpContext context, SellerService service)
    {
        var seller = await service.GetRequiredAsync(ParseId(sellerId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(seller);
        var series = await service.AddSeriesAsync(seller, await ReadBodyAsync<CreateSeries>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(seller);
        return Results.Created($"/api/v1/sellers/{seller.Id}/series/{series.Id}", Show(seller));
    }

    private static async Task<IResult> ListRatesAsync(HttpContext context, TaxRateService service)
    {
        var all = bool.TryParse(context.Request.Query["includeDeactivated"], out var includeDeactivated) && includeDeactivated;
        return Results.Json(new TaxRateListResponse([.. (await service.ListAsync(all, context.RequestAborted).ConfigureAwait(false)).Select(Show)]));
    }

    private static async Task<IResult> CreateRateAsync(HttpContext context, TaxRateService service)
    {
        var rate = await service.CreateAsync(await ReadBodyAsync<CreateTaxRate>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(rate);
        return Results.Created($"/api/v1/tax-rates/{rate.Id}", Show(rate));
    }

    private static async Task<IResult> GetRateAsync(string taxRateId, HttpContext context, TaxRateService service)
    {
        var rate = await service.GetRequiredAsync(ParseId(taxRateId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(rate);
        return Results.Ok(Show(rate));
    }

    private static async Task<IResult> UpdateRateAsync(string taxRateId, HttpContext context, TaxRateService service)
    {
        var rate = await service.GetRequiredAsync(ParseId(taxRateId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(rate);
        var patch = Patch.Read(await ReadPatchAsync(context).ConfigureAwait(false), TaxRateDraft.PatchNames, TaxRateDraft.PatchBooleans, TaxRatePatchNumbers);
        await service.UpdateAsync(rate, patch, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(rate);
        return Results.Ok(Show(rate));
    }

    private static async Task<IResult> DeactivateRateAsync(string taxRateId, HttpContext context, TaxRateService service)
    {
        var rate = await service.GetRequiredAsync(ParseId(taxRateId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(rate);
        await service.DeactivateAsync(rate, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(rate);
        return Results.Ok(Show(rate));
    }

    private static async Task<IResult> ReactivateRateAsync(string taxRateId, HttpContext context, TaxRateService service)
    {
        var rate = await service.GetRequiredAsync(ParseId(taxRateId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(rate);
        await service.ReactivateAsync(rate, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(rate);
        return Results.Ok(Show(rate));
    }
}
