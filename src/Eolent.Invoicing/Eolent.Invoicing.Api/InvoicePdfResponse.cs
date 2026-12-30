using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Invoicing.Api;

/// <summary>The answer of the PDF operations (PRD PD1) for a confirmed document: the file, never cached and never guessed to be anything else.</summary>
internal static partial class InvoicePdfResponse
{
    // Refused by a file system of Windows, macOS or Linux; control characters are refused too.
    private const string Refused = "/\\:*?\"<>|";

    internal static async Task<IResult> OfAsync(Invoice document, HttpContext context)
    {
        var pdf = await ContentAsync(document, context.RequestServices, context.RequestAborted).ConfigureAwait(false);
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.CacheControl = "private, no-store";
        return Results.File(pdf, "application/pdf", FileName(document.DocumentNumber!));
    }

    /// <summary>The file of a confirmed document: the stored one (PRD IS3), stored now when it is not yet.</summary>
    internal static Task<byte[]> ContentAsync(Invoice document, IServiceProvider services, CancellationToken cancellationToken)
        => services.GetRequiredService<IssuedFiles>().ContentAsync(document, () => Render(document, services), FileName(document.DocumentNumber!), cancellationToken);

    /// <summary>Stores the file of a document that was just confirmed. The confirmation stands when that fails: the first download or send stores it.</summary>
    internal static async Task KeepAsync(Invoice document, HttpContext context)
    {
        var services = context.RequestServices;
        if (!services.GetRequiredService<IssuedFiles>().Active)
        {
            return;
        }

        try
        {
            await ContentAsync(document, services, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            NotStored(services.GetRequiredService<ILoggerFactory>().CreateLogger("Eolent.Invoicing.IssuedFiles"), e, document.Id);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The PDF of document {DocumentId} was not stored at its confirmation.")]
    private static partial void NotStored(ILogger logger, Exception exception, Guid documentId);

    /// <summary>The PDF of a confirmed document as made now, with the refusals of PD1 and PD2.</summary>
    internal static byte[] Render(Invoice document, IServiceProvider services)
    {
        var renderer = services.GetService<IInvoicePdfRenderer>() ?? throw EolentException.Of("Invoicing.Pdf.NotAvailable", 409);
        try
        {
            return renderer.Render(InvoicePdfContent.Of(document));
        }
        catch (PdfCharacterNotSupportedException e)
        {
            throw EolentException.Of("Invoicing.Pdf.CharacterNotSupported", 409, ("character", $"U+{e.CodePoint:X4}"));
        }
    }

    /// <summary>The document number with what a file system refuses replaced by a dash, and <c>.pdf</c>.</summary>
    internal static string FileName(string documentNumber)
    {
        var name = string.Concat(documentNumber.Select(static c => char.IsControl(c) || Refused.Contains(c, StringComparison.Ordinal) ? '-' : c)).Trim().TrimEnd('.');
        return (name.Length == 0 ? "document" : name) + ".pdf";
    }
}
