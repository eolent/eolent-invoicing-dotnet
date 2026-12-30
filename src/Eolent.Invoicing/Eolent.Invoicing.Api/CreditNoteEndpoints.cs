using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Invoicing.Api;

/// <summary>A line of a credit note as the API shows it: quantity and total are signed differences; <c>invoiceLineId</c> is set when it was credited by line.</summary>
public sealed record CreditNoteLineResponse(Guid Id, int Position, Guid? InvoiceLineId, Guid? ProductId, string Narration, decimal Quantity, decimal? UnitPrice, Guid TaxRateId, decimal TaxRatePercent, decimal LineTotal, decimal DiscountPercent);

/// <summary>
/// A credit note as the API shows it. Every amount and quantity is a signed difference: what reduces the invoice is negative (PRD CN8). A draft shows the totals and VAT rows a confirmation now would store; the list
/// shows neither them nor lines for a draft.
/// </summary>
public sealed record CreditNoteResponse(
    Guid Id,
    string Status,
    string? DocumentNumber,
    Guid CorrectedInvoiceId,
    string? CorrectedDocumentNumber,
    Guid SellerId,
    Guid CustomerCompanyId,
    string Currency,
    DateOnly IssueDate,
    DateOnly TaxPointDate,
    string? PrintLanguage,
    bool IsReverseCharge,
    string PaymentMethod,
    string? Reason,
    string? Note,
    decimal ConversionRate,
    decimal? TotalLines,
    decimal? GrandTotal,
    decimal? TotalLinesAccounting,
    decimal? GrandTotalAccounting,
    IReadOnlyList<CreditNoteLineResponse> Lines,
    IReadOnlyList<VatRowResponse> VatRows,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ConfirmedAt,
    decimal DiscountPercent,
    InvoiceSnapshot? Snapshot);

/// <summary>The envelope of a list of credit notes; the items carry no lines.</summary>
public sealed record CreditNoteListResponse(IReadOnlyList<CreditNoteResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The operations of credit notes (PRD CN11).</summary>
public static class CreditNoteEndpoints
{
    private const string CursorPurpose = "invoicing-credit-notes";

    private static readonly JsonSerializerOptions LineJson = new(JsonSerializerDefaults.Web);

    private static readonly string[] PatchNames = ["issueDate", "taxPointDate", "reason", "note"];

    private static readonly ListQuerySpec Spec = new()
    {
        Filterable =
        [
            new ListFilterSpec("correctedInvoiceId", ListFilterType.Uuid),
            new ListFilterSpec("sellerId", ListFilterType.Uuid),
            new ListFilterSpec("customerCompanyId", ListFilterType.Uuid),
            new ListFilterSpec("status"),
            new ListFilterSpec("issuedFrom"),
            new ListFilterSpec("issuedTo"),
            new ListFilterSpec("taxPointFrom"),
            new ListFilterSpec("taxPointTo"),
        ],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
        Searchable = true,
    };

    /// <summary>The body of a credit note change, for the OpenAPI description: <c>null</c> clears the reason and the note; <c>lines</c> replaces all lines.</summary>
    public sealed record CreditNotePatchBody(DateOnly? IssueDate, DateOnly? TaxPointDate, string? Reason, string? Note, IReadOnlyList<CreditNoteLineRequest>? Lines);

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/invoices/{invoiceId}/credit-notes", (Func<string, HttpContext, CreditNoteService, Task<IResult>>)CreateAsync)
            .RequirePermission("Invoicing.CreditNotes.Create")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCreditNotesCreate", Tenancy.TenantScoped, "Invoice", "Create a draft credit note for a confirmed invoice with a total above zero. Without lines it takes everything that remains. The totals and the number are not the client's.")
            .Idempotent()
            .Accepts<CreateCreditNote>("application/json")
            .EmitsETag()
            .Produces<CreditNoteResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/credit-notes", (Func<HttpContext, CreditNoteService, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequirePermission("Invoicing.CreditNotes.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCreditNotesList", Tenancy.TenantScoped, "Invoice", "The credit notes of the current tenant, newest first, without lines; filter[correctedInvoiceId], filter[sellerId], filter[customerCompanyId], filter[status] (draft or confirmed), filter[issuedFrom], filter[issuedTo], filter[taxPointFrom] and filter[taxPointTo] (yyyy-MM-dd); q finds a document number.")
            .EolentList(Spec)
            .Produces<CreditNoteListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/credit-notes/{creditNoteId}", (Func<string, HttpContext, CreditNoteService, Task<IResult>>)GetAsync)
            .RequirePermission("Invoicing.CreditNotes.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCreditNotesGet", Tenancy.TenantScoped, "Invoice", "One credit note with its lines and VAT rows. Amounts are signed differences; a draft shows what a confirmation now would store.")
            .EmitsETag()
            .Produces<CreditNoteResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/credit-notes/{creditNoteId}", (Func<string, HttpContext, CreditNoteService, Task<IResult>>)UpdateAsync)
            .RequirePermission("Invoicing.CreditNotes.Update")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCreditNotesUpdate", Tenancy.TenantScoped, "Invoice", "Change a draft credit note (JSON Merge Patch); lines replaces the whole set. A confirmed credit note is final: 409.")
            .Accepts<CreditNotePatchBody>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<CreditNoteResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/credit-notes/{creditNoteId}", (Func<string, HttpContext, CreditNoteService, Task<IResult>>)DeleteAsync)
            .RequirePermission("Invoicing.CreditNotes.Delete")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCreditNotesDelete", Tenancy.TenantScoped, "Invoice", "Delete a draft credit note with its lines. A confirmed one is never deleted.")
            .RequiresIfMatch()
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapPost("/api/v1/credit-notes/{creditNoteId}/confirm", (Func<string, HttpContext, CreditNoteService, Task<IResult>>)ConfirmAsync)
            .RequirePermission("Invoicing.CreditNotes.Confirm")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCreditNotesConfirm", Tenancy.TenantScoped, "Invoice", "Confirm a draft credit note: check the limits, compute the totals and the VAT rows, take the number of the credit note series and lower what the invoice charged. Final.")
            .Idempotent()
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<CreditNoteResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/credit-notes/{creditNoteId}/print", (Func<string, HttpContext, CreditNoteService, Task<IResult>>)PrintAsync)
            .RequirePermission("Invoicing.CreditNotes.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCreditNotesPrint", Tenancy.TenantScoped, "Invoice", "The printable credit note as an HTML page. A draft is not printed: 409.")
            .Produces(StatusCodes.Status200OK, contentType: "text/html");
        endpoints.MapGet("/api/v1/credit-notes/{creditNoteId}/pdf", (Func<string, HttpContext, CreditNoteService, Task<IResult>>)PdfAsync)
            .RequirePermission("Invoicing.CreditNotes.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCreditNotesPdf", Tenancy.TenantScoped, "Invoice", "The confirmed credit note as a PDF file made by the server, with the refusals of the PDF of an invoice.")
            .Produces(StatusCodes.Status200OK, contentType: "application/pdf")
            .ProducesProblem(StatusCodes.Status409Conflict);
        endpoints.MapPost("/api/v1/credit-notes/{creditNoteId}/print-link", (Func<string, HttpContext, CreditNoteService, PrintLinkService, Task<IResult>>)CreatePrintLinkAsync)
            .RequirePermission("Invoicing.CreditNotes.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCreditNotesPrintLinkCreate", Tenancy.TenantScoped, "Invoice", "A print link of a confirmed credit note: a URL on this API that opens the printable page once, within one minute, without any other credential. A draft is not printed: 409.")
            .Produces<PrintLinkResponse>(StatusCodes.Status201Created);
    }

    private static async Task<IResult> PrintAsync(string creditNoteId, HttpContext context, CreditNoteService service)
    {
        var note = await service.GetRequiredAsync(ParseId(creditNoteId), context.RequestAborted).ConfigureAwait(false);
        return note.IsDraft ? throw EolentException.Of("Invoicing.CreditNote.NotConfirmed", 409) : Results.Content(InvoicePrint.Render(note), "text/html; charset=utf-8");
    }

    private static async Task<IResult> PdfAsync(string creditNoteId, HttpContext context, CreditNoteService service)
    {
        var note = await service.GetRequiredAsync(ParseId(creditNoteId), context.RequestAborted).ConfigureAwait(false);
        return note.IsDraft ? throw EolentException.Of("Invoicing.CreditNote.NotConfirmed", 409) : await InvoicePdfResponse.OfAsync(note, context).ConfigureAwait(false);
    }

    private static async Task<IResult> CreatePrintLinkAsync(string creditNoteId, HttpContext context, CreditNoteService service, PrintLinkService links)
    {
        var note = await service.GetRequiredAsync(ParseId(creditNoteId), context.RequestAborted).ConfigureAwait(false);
        return await InvoicingEndpoints.PrintLinkAsync(note, context, links).ConfigureAwait(false);
    }

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();

    private static CreditNoteResponse Show(Invoice n, CreditCalculation? draft, bool withLines = true)
    {
        var lines = withLines ? n.Lines.OrderBy(static l => l.Position).ToList() : [];
        IReadOnlyList<VatRowResponse> rows = !withLines ? []
            : draft is null ? [.. n.VatRows.OrderBy(static r => r.RatePercent).Select(static r => new VatRowResponse(r.RatePercent, r.Base, r.Vat, r.Total, r.BaseAccounting, r.VatAccounting, r.TotalAccounting, r.Discount))]
            : [.. draft.Totals.Rows.Select(static r => new VatRowResponse(r.RatePercent, r.Base, r.Vat, r.Total, r.BaseAccounting, r.VatAccounting, r.TotalAccounting, r.Discount))];
        return new CreditNoteResponse(
            n.Id, n.Status, n.DocumentNumber, n.CorrectsInvoiceId!.Value, n.CorrectedDocumentNumber, n.SellerId, n.CustomerCompanyId, n.Currency, n.IssueDate, n.TaxPointDate, n.PrintLanguage, n.IsReverseCharge, n.PaymentMethod, n.Reason, n.Note, n.ConversionRate,
            draft?.Totals.TotalLines ?? n.TotalLines, draft?.Totals.GrandTotal ?? n.GrandTotal, draft?.Totals.TotalLinesAccounting ?? n.TotalLinesAccounting, draft?.Totals.GrandTotalAccounting ?? n.GrandTotalAccounting,
            [.. lines.Select((l, i) => new CreditNoteLineResponse(l.Id, l.Position, l.CorrectsLineId, l.ProductId, l.Narration, l.Quantity, l.UnitPrice, l.TaxRateId, l.TaxRatePercent, draft?.LineTotals[i] ?? l.LineTotal, l.DiscountPercent))],
            rows, n.Version, n.CreatedAt, n.UpdatedAt, n.ConfirmedAt, n.DiscountPercent, InvoicingEndpoints.CopyOf(n, withLines));
    }

    // A draft is shown with what a confirmation now would store (CN10).
    private static async Task<CreditNoteResponse> ShowAsync(Invoice note, CreditNoteService service, HttpContext context)
        => Show(note, note.IsDraft ? await service.CalculateAsync(note, context.RequestAborted).ConfigureAwait(false) : null);

    private static async Task<IResult> CreateAsync(string invoiceId, HttpContext context, CreditNoteService service)
    {
        var id = ParseId(invoiceId);
        var request = await context.Request.ReadFromJsonAsync<CreateCreditNote>(context.RequestAborted).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var note = await service.CreateAsync(id, request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(note);
        return Results.Created($"/api/v1/credit-notes/{note.Id}", await ShowAsync(note, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> GetAsync(string creditNoteId, HttpContext context, CreditNoteService service)
    {
        var note = await service.GetRequiredAsync(ParseId(creditNoteId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(note);
        return Results.Ok(await ShowAsync(note, service, context).ConfigureAwait(false));
    }

    private static async Task<IResult> UpdateAsync(string creditNoteId, HttpContext context, CreditNoteService service)
    {
        var note = await service.GetRequiredAsync(ParseId(creditNoteId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(note);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        var patch = Patch.Read(body, PatchNames);
        await service.UpdateAsync(note, new CreditNotePatch(patch, Lines(body)), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(note);
        return Results.Ok(await ShowAsync(note, service, context).ConfigureAwait(false));
    }

    // The lines of a change replace all lines: an array of line objects; an absent property leaves them.
    private static List<CreditNoteLineRequest>? Lines(JsonElement body)
    {
        if (!body.TryGetProperty("lines", out var lines))
        {
            return null;
        }

        if (lines.ValueKind == JsonValueKind.Array)
        {
            try
            {
                return lines.Deserialize<List<CreditNoteLineRequest>>(LineJson);
            }
            catch (JsonException)
            {
                // The error below names the property; the parser's message is not for the client.
            }
        }

        throw new EolentValidationException([ValidationItem.Invalid("/lines")]);
    }

    private static async Task<IResult> DeleteAsync(string creditNoteId, HttpContext context, CreditNoteService service)
    {
        var note = await service.GetRequiredAsync(ParseId(creditNoteId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(note);
        await service.DeleteDraftAsync(note, context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> ConfirmAsync(string creditNoteId, HttpContext context, CreditNoteService service)
    {
        var note = await service.GetRequiredAsync(ParseId(creditNoteId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(note);
        await service.ConfirmAsync(note, context.RequestAborted).ConfigureAwait(false);
        await InvoicePdfResponse.KeepAsync(note, context).ConfigureAwait(false);
        context.Response.SetETag(note);
        return Results.Ok(Show(note, null));
    }

    private static async Task<IResult> ListAsync(HttpContext context, CreditNoteService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt" || !sort.Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        // Several values are refused, never left out without a word.
        object? Single(string name) => !request.Equal.TryGetValue(name, out var values) ? null
            : values.Count == 1 ? values[0] : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[" + name + "]")]);
        Guid? One(string name) => (Guid?)Single(name);
        string? Text(string name) => Single(name) is { } value ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
        DateOnly? Day(string name) => Text(name) is { } text
            ? DateOnly.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[" + name + "]")])
            : null;
        var status = Text("status");
        if (status is not (null or InvoiceStatuses.Draft or InvoiceStatuses.Confirmed))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[status]")]);
        }

        var filter = new InvoiceFilter(One("sellerId"), One("customerCompanyId"), status, Day("issuedFrom"), Day("issuedTo"), request.Search)
        {
            CorrectsInvoiceId = One("correctedInvoiceId"),
            TaxPointFrom = Day("taxPointFrom"),
            TaxPointTo = Day("taxPointTo"),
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
        }

        int? total = request.IncludeTotal ? await service.CountAsync(filter, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(request.Limit, after, filter, context.RequestAborted).ConfigureAwait(false);
        string? next = null;
        if (page.HasMore)
        {
            var last = page.Items[^1];
            next = codec.Encode(CursorPurpose, request, [last.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), last.Id.ToString()]);
        }

        return Results.Json(new CreditNoteListResponse([.. page.Items.Select(static n => Show(n, null, false))], next, total));
    }
}
