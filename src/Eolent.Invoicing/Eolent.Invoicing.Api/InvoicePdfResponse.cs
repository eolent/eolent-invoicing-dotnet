using System;
using System.Linq;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.Api;

/// <summary>The answer of the PDF operations (PRD PD1) for a confirmed document: the file, never cached and never guessed to be anything else.</summary>
internal static class InvoicePdfResponse
{
    // Refused by a file system of Windows, macOS or Linux; control characters are refused too.
    private const string Refused = "/\\:*?\"<>|";

    internal static IResult Of(Invoice document, HttpContext context)
    {
        var pdf = Render(document, context.RequestServices);
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.CacheControl = "private, no-store";
        return Results.File(pdf, "application/pdf", FileName(document.DocumentNumber!));
    }

    /// <summary>The file of a confirmed document, with the refusals of PD1 and PD2.</summary>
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
