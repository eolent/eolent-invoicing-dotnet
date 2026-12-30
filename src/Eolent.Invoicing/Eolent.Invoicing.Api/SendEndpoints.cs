using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Invoicing.Api;

/// <summary>The trace of a send as the API shows it (PRD PD4). <c>recipients</c> is null once they were removed; <c>sent</c> means the relay accepted the message, not that it arrived.</summary>
public sealed record InvoiceSendResponse(Guid Id, Guid InvoiceId, DateTimeOffset SentAt, Guid SentBy, IReadOnlyList<string>? Recipients, string PdfSha256, string Status, string? FailureReason);

/// <summary>The envelope of a list of sends, newest first.</summary>
public sealed record InvoiceSendListResponse(IReadOnlyList<InvoiceSendResponse> Items, string? NextCursor);

/// <summary>Sending documents by e-mail and its traces (PRD PD3 to PD5).</summary>
internal static class SendEndpoints
{
    private const string CursorPurpose = "invoicing-sends";

    private const string IdempotencyKey = "Idempotency-Key";

    private static readonly ListQuerySpec DocumentSpec = new()
    {
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    private static readonly ListQuerySpec RecipientSpec = new()
    {
        Filterable = [new ListFilterSpec("recipient")],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        const string Send = "E-mail the confirmed document with its PDF, from the platform's sender, to one to ten recipients (the customer's invoicing e-mail when none are given), with an optional message of at most 2000 characters. The Idempotency-Key header is required. A draft is refused (409); without the mail module the answer is Invoicing.Send.NotAvailable (409), and the refusals of the PDF apply.";
        endpoints.MapPost("/api/v1/invoices/{invoiceId}/actions/send", (Func<string, HttpContext, InvoiceService, InvoiceSendService, Task<IResult>>)SendInvoiceAsync)
            .RequirePermission("Invoicing.Invoices.Send")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingInvoicesSend", Tenancy.TenantScoped, "Invoice", Send)
            .Idempotent()
            .Accepts<SendDocument>("application/json")
            .Produces<InvoiceSendResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status409Conflict);
        endpoints.MapPost("/api/v1/credit-notes/{creditNoteId}/actions/send", (Func<string, HttpContext, CreditNoteService, InvoiceSendService, Task<IResult>>)SendCreditNoteAsync)
            .RequirePermission("Invoicing.CreditNotes.Send")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCreditNotesSend", Tenancy.TenantScoped, "Invoice", Send)
            .Idempotent()
            .Accepts<SendDocument>("application/json")
            .Produces<InvoiceSendResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status409Conflict);
        endpoints.MapGet("/api/v1/invoices/{invoiceId}/sends", (Func<string, HttpContext, InvoiceService, InvoiceSendService, ListCursorCodec, Task<IResult>>)ListInvoiceAsync)
            .RequirePermission("Invoicing.Invoices.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingInvoicesSendsList", Tenancy.TenantScoped, "Invoice", "When, by whom and to whom the invoice was sent, newest first, with the SHA-256 of the file and the status queued, sent or failed.")
            .EolentList(DocumentSpec)
            .Produces<InvoiceSendListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/credit-notes/{creditNoteId}/sends", (Func<string, HttpContext, CreditNoteService, InvoiceSendService, ListCursorCodec, Task<IResult>>)ListCreditNoteAsync)
            .RequirePermission("Invoicing.CreditNotes.Read")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingCreditNotesSendsList", Tenancy.TenantScoped, "Invoice", "When, by whom and to whom the credit note was sent, as for an invoice.")
            .EolentList(DocumentSpec)
            .Produces<InvoiceSendListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/invoice-sends", (Func<HttpContext, InvoiceSendService, ListCursorCodec, Task<IResult>>)FindAsync)
            .RequirePermission("Invoicing.Invoices.ForgetRecipients")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingInvoiceSendsList", Tenancy.TenantScoped, "InvoiceSend", "The sends of invoices and credit notes to one address: filter[recipient] is required and matches a whole address without regard to case.")
            .EolentList(RecipientSpec)
            .Produces<InvoiceSendListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/invoice-sends/{sendId}/actions/forget-recipients", (Func<string, HttpContext, InvoiceSendService, Task<IResult>>)ForgetAsync)
            .RequirePermission("Invoicing.Invoices.ForgetRecipients")
            .EolentOperation(InvoicingEndpoints.Module, "invoicingInvoiceSendsForgetRecipients", Tenancy.TenantScoped, "InvoiceSend", "Remove the addresses from the trace of a send; the date, the status and the hash stay. A repeat changes nothing.")
            .Produces<InvoiceSendResponse>(StatusCodes.Status200OK);
    }

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();

    private static async Task<IResult> SendInvoiceAsync(string invoiceId, HttpContext context, InvoiceService service, InvoiceSendService sends)
    {
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        return invoice.IsDraft ? throw EolentException.Of("Invoicing.Invoice.NotConfirmed", 409) : await SendAsync(invoice, context, sends).ConfigureAwait(false);
    }

    private static async Task<IResult> SendCreditNoteAsync(string creditNoteId, HttpContext context, CreditNoteService service, InvoiceSendService sends)
    {
        var note = await service.GetRequiredAsync(ParseId(creditNoteId), context.RequestAborted).ConfigureAwait(false);
        return note.IsDraft ? throw EolentException.Of("Invoicing.CreditNote.NotConfirmed", 409) : await SendAsync(note, context, sends).ConfigureAwait(false);
    }

    private static async Task<IResult> SendAsync(Invoice document, HttpContext context, InvoiceSendService sends)
    {
        // The kernel makes the key optional; a repeated e-mail cannot be taken back, so here it is required.
        if (!context.Request.Headers.ContainsKey(IdempotencyKey))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter(IdempotencyKey)]);
        }

        var request = context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false || context.Request.ContentLength == 0
            ? new SendDocument()
            : await context.Request.ReadFromJsonAsync<SendDocument>(context.RequestAborted).ConfigureAwait(false) ?? new SendDocument();
        var sentBy = Guid.TryParse(context.User.FindFirst(EolentClaims.Subject)?.Value, out var subject) ? subject : Guid.Empty;
        var send = await sends.SendAsync(document, request, () => InvoiceMail.ComposeAsync(document, context.RequestServices, context.RequestAborted), sentBy, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(Show(send), statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> ForgetAsync(string sendId, HttpContext context, InvoiceSendService sends)
        => Results.Json(Show(await sends.ForgetRecipientsAsync(ParseId(sendId), context.RequestAborted).ConfigureAwait(false)));

    private static InvoiceSendResponse Show(InvoiceSend s)
        => new(s.Id, s.InvoiceId, s.CreatedAt, s.SentBy, s.RecipientList(), Convert.ToHexStringLower(s.PdfSha256), s.Status, s.FailureReason);

    private static async Task<IResult> ListInvoiceAsync(string invoiceId, HttpContext context, InvoiceService service, InvoiceSendService sends, ListCursorCodec codec)
    {
        var invoice = await service.GetRequiredAsync(ParseId(invoiceId), context.RequestAborted).ConfigureAwait(false);
        return await ListAsync(context, sends, codec, ListQueryParser.Parse(context.Request, DocumentSpec), invoice.Id, null).ConfigureAwait(false);
    }

    private static async Task<IResult> ListCreditNoteAsync(string creditNoteId, HttpContext context, CreditNoteService service, InvoiceSendService sends, ListCursorCodec codec)
    {
        var note = await service.GetRequiredAsync(ParseId(creditNoteId), context.RequestAborted).ConfigureAwait(false);
        return await ListAsync(context, sends, codec, ListQueryParser.Parse(context.Request, DocumentSpec), note.Id, null).ConfigureAwait(false);
    }

    private static async Task<IResult> FindAsync(HttpContext context, InvoiceSendService sends, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, RecipientSpec);
        var recipient = request.Equal.TryGetValue("recipient", out var values) && values.Count == 1 ? Convert.ToString(values[0], CultureInfo.InvariantCulture)?.Trim() : null;
        return MailLimits.IsAddress(recipient)
            ? await ListAsync(context, sends, codec, request, null, recipient).ConfigureAwait(false)
            : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[recipient]")]);
    }

    private static async Task<IResult> ListAsync(HttpContext context, InvoiceSendService sends, ListCursorCodec codec, ListRequest request, Guid? invoiceId, string? recipient)
    {
        if (request.Sort.Count > 1 || request.Sort[0] is not { Property: "createdAt", Descending: true })
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        // A cursor belongs to the list it came from: the purpose names the document.
        var purpose = CursorPurpose + ":" + invoiceId;
        SendPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(purpose, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new SendPosition(created, id);
        }

        var page = await sends.ListAsync(invoiceId, recipient, request.Limit, after, context.RequestAborted).ConfigureAwait(false);
        var next = page.HasMore ? codec.Encode(purpose, request, [page.Items[^1].CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), page.Items[^1].Id.ToString()]) : null;
        return Results.Json(new InvoiceSendListResponse([.. page.Items.Select(Show)], next));
    }
}
