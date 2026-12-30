using System;
using System.Collections.Generic;

namespace Eolent.Invoicing.Contracts;

/// <summary>
/// Makes the PDF of an issued invoice or credit note (PRD PD1, PD2). The module decides what the document says (the same facts as its printable page, from the same snapshot, in the same language) and hands them over
/// as a <see cref="PrintedDocument"/>; an implementation only lays them out. <c>Eolent.Invoicing.Pdf</c> is the implementation the add-on ships; an application without one answers <c>409 Invoicing.Pdf.NotAvailable</c>.
/// </summary>
public interface IInvoicePdfRenderer
{
    /// <summary>The bytes of the PDF.</summary>
    /// <exception cref="PdfCharacterNotSupportedException">A text of the document has a character that no font of the implementation has.</exception>
    byte[] Render(PrintedDocument document);
}

/// <summary>A document to print: a title and blocks in reading order. Every text is already formatted and in the language of the document.</summary>
/// <param name="Language">The language tag of the words.</param>
/// <param name="Title">The title with the document number.</param>
/// <param name="Blocks">What the document shows, from top to bottom.</param>
public sealed record PrintedDocument(string Language, string Title, IReadOnlyList<PrintedBlock> Blocks);

/// <summary>A part of a printed document.</summary>
public abstract record PrintedBlock;

/// <summary>The parties, side by side.</summary>
/// <param name="Parties">The seller and the customer.</param>
public sealed record PrintedParties(IReadOnlyList<PrintedParty> Parties) : PrintedBlock;

/// <summary>One party.</summary>
/// <param name="Caption">What the party is (seller, customer).</param>
/// <param name="Name">The name.</param>
/// <param name="Lines">The address and the numbers, a line each.</param>
public sealed record PrintedParty(string Caption, string Name, IReadOnlyList<string> Lines);

/// <summary>Labelled values, a line each.</summary>
/// <param name="Facts">The values.</param>
public sealed record PrintedFacts(IReadOnlyList<PrintedFact> Facts) : PrintedBlock;

/// <summary>A labelled value.</summary>
/// <param name="Label">The label.</param>
/// <param name="Value">The value.</param>
public sealed record PrintedFact(string Label, string Value);

/// <summary>A table. A long one continues on further pages with its column titles repeated.</summary>
/// <param name="Columns">The columns.</param>
/// <param name="Rows">The rows, a text per column.</param>
public sealed record PrintedTable(IReadOnlyList<PrintedColumn> Columns, IReadOnlyList<IReadOnlyList<string>> Rows) : PrintedBlock;

/// <summary>A column of a table.</summary>
/// <param name="Title">Its title.</param>
/// <param name="IsNumber">Whether it holds numbers, which are set to the right.</param>
/// <param name="Grows">Whether it takes the width the other columns do not need, and wraps its text.</param>
public sealed record PrintedColumn(string Title, bool IsNumber = false, bool Grows = false);

/// <summary>A line or a paragraph of text.</summary>
/// <param name="Text">The text; a line break in it is kept.</param>
/// <param name="Style">How it stands out.</param>
public sealed record PrintedText(string Text, PrintedTextStyle Style = PrintedTextStyle.Normal) : PrintedBlock;

/// <summary>How a text of a printed document stands out.</summary>
public enum PrintedTextStyle
{
    /// <summary>Plain text.</summary>
    Normal,

    /// <summary>Text to notice.</summary>
    Strong,

    /// <summary>The heading of what follows.</summary>
    Heading,

    /// <summary>The total of the document.</summary>
    Total,
}

/// <summary>A text of the document has a character that no configured font has: the document is refused rather than printed with gaps (PRD PD2).</summary>
public sealed class PdfCharacterNotSupportedException : Exception
{
    /// <summary>Creates the exception for a code point.</summary>
    public PdfCharacterNotSupportedException(int codePoint)
        : base($"No configured font can print the character U+{codePoint:X4}.") => CodePoint = codePoint;

    /// <summary>Creates the exception.</summary>
    public PdfCharacterNotSupportedException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public PdfCharacterNotSupportedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and a cause.</summary>
    public PdfCharacterNotSupportedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The character, as a Unicode code point.</summary>
    public int CodePoint { get; }
}
