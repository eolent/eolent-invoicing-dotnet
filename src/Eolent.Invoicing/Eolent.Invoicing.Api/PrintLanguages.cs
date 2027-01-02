using System.Collections.Generic;
using Eolent.Invoicing.Application;

namespace Eolent.Invoicing.Api;

/// <summary>The released languages of the print, as <see cref="InvoicePrintLabels"/> has them.</summary>
public sealed class PrintLanguages : IPrintLanguages
{
    /// <inheritdoc />
    public string Printed(string? tag) => InvoicePrintLabels.ForTag(tag).Code;

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> Words(string language) => InvoicePrintLabels.ForTag(language).Labels;
}
