using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Application;

/// <summary>The language a document is printed in, for the tag it names: only reviewed languages are printed (PRD I11).</summary>
public interface IPrintLanguages
{
    /// <summary>The language of the print for <paramref name="tag"/>.</summary>
    string Printed(string? tag);

    /// <summary>The words of the page in <paramref name="language"/>, a language <see cref="Printed"/> answers, by key.</summary>
    IReadOnlyDictionary<string, string> Words(string language);
}

/// <summary>A line of a document as it was when the document was issued (PRD IS1): what its product and its tax rate were called.</summary>
/// <param name="LineId">The line.</param>
/// <param name="ProductCode">The SKU of the product, or null.</param>
/// <param name="ProductName">The name of the product, or null.</param>
/// <param name="Unit">The name of the unit of the product, or null.</param>
/// <param name="TaxRateName">The name of the tax rate.</param>
public sealed record LineSnapshot(Guid LineId, string? ProductCode, string? ProductName, string? Unit, string? TaxRateName);

/// <summary>Makes the copy a document keeps of everything it shows (PRD IS1, hub ADR 0057) and reads and writes its JSON.</summary>
public sealed class DocumentCopies(ICatalogStore catalog, ITaxRateStore rates, IPrintLanguages languages)
{
    /// <summary>The version of a snapshot that holds everything of IS1; one without a version is older.</summary>
    public const int Version = 2;

    /// <summary>The layout the print and the PDF have now. A change of what a print shows is a new one, and documents keep theirs.</summary>
    public const string Layout = "1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The snapshot stored in <paramref name="text"/>.</summary>
    public static InvoiceSnapshot Read(string text) => JsonSerializer.Deserialize<InvoiceSnapshot>(text, Json)!;

    /// <summary>The text stored for <paramref name="snapshot"/>.</summary>
    public static string Write(InvoiceSnapshot snapshot) => JsonSerializer.Serialize(snapshot, Json);

    /// <summary>
    /// <paramref name="snapshot"/> with what it lacks, from the records of today; a value it holds is kept. <paramref name="corrected"/> is the invoice of a credit note, whose lines the lines of the credit
    /// note correct and whose copy of them is taken where there is one.
    /// </summary>
    public async Task<InvoiceSnapshot> CompleteAsync(Invoice document, InvoiceSnapshot snapshot, Invoice? corrected, string? accountingCurrency, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(snapshot);
        var copied = corrected?.Snapshot is { } text ? Read(text).Lines ?? [] : [];
        var lines = new List<LineSnapshot>(snapshot.Lines ?? []);
        var known = lines.Select(static l => l.LineId).ToHashSet();
        foreach (var line in document.Lines.Where(l => !known.Contains(l.Id)).OrderBy(static l => l.Position).ThenBy(static l => l.Id))
        {
            var same = line.CorrectsLineId is { } correctedLine ? copied.FirstOrDefault(c => c.LineId == correctedLine) : null;
            lines.Add(same is null ? await LineAsync(line, cancellationToken).ConfigureAwait(false) : same with { LineId = line.Id });
        }

        var language = snapshot.Language ?? languages.Printed(document.PrintLanguage);
        return snapshot with
        {
            Version = Version,
            Language = language,
            Labels = snapshot.Labels ?? languages.Words(language),
            Layout = snapshot.Layout ?? Layout,
            CurrencyDecimals = snapshot.CurrencyDecimals ?? 2,
            AccountingCurrency = snapshot.AccountingCurrency ?? document.AccountingCurrency ?? accountingCurrency,
            CorrectedDocumentNumber = snapshot.CorrectedDocumentNumber ?? corrected?.DocumentNumber,
            Lines = lines,
        };
    }

    private async Task<LineSnapshot> LineAsync(InvoiceLine line, CancellationToken cancellationToken)
    {
        var product = line.ProductId is { } productId ? await catalog.GetProductAsync(productId, cancellationToken).ConfigureAwait(false) : null;
        var unit = product is null ? null : await catalog.GetUnitAsync(product.UnitId, cancellationToken).ConfigureAwait(false);
        var rate = await rates.GetAsync(line.TaxRateId, cancellationToken).ConfigureAwait(false);
        return new LineSnapshot(line.Id, product?.Sku, product?.Name, unit?.Name, rate?.Name);
    }
}
