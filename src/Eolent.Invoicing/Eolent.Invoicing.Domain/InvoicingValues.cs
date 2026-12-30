using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Eolent.Invoicing.Domain;

/// <summary>What another module says about the payment of an invoice (PRD I15); the same values as in Contracts, which the domain does not reference.</summary>
public static class PaymentStates
{
    /// <summary>Nothing is paid.</summary>
    public const string Unpaid = "unpaid";

    /// <summary>A part is paid.</summary>
    public const string PartlyPaid = "partlyPaid";

    /// <summary>All is paid.</summary>
    public const string Paid = "paid";

    /// <summary>Not a stored value: the list filter for a confirmed invoice without a state (PRD L1).</summary>
    public const string Unknown = "unknown";
}

/// <summary>The states of an invoice (PRD section 5).</summary>
public static class InvoiceStatuses
{
    /// <summary>Can be changed, has no number.</summary>
    public const string Draft = "draft";

    /// <summary>Final: has a number and its totals, and never changes.</summary>
    public const string Confirmed = "confirmed";
}

/// <summary>The document types (PRD N1, CN1): each has its own number series.</summary>
public static class DocumentTypes
{
    /// <summary>A sales invoice.</summary>
    public const string Invoice = "invoice";

    /// <summary>A credit note: it corrects one confirmed invoice.</summary>
    public const string CreditNote = "creditNote";
}

/// <summary>The states of a seller, a tax rate and the other master records.</summary>
public static class MasterStatuses
{
    /// <summary>In use.</summary>
    public const string Active = "active";

    /// <summary>Kept and still read, but not chosen for anything new.</summary>
    public const string Deactivated = "deactivated";
}

/// <summary>The states of a number series (PRD section 5).</summary>
public static class SeriesStatuses
{
    /// <summary>The one series a seller takes numbers from.</summary>
    public const string Active = "active";

    /// <summary>Replaced by a newer series; keeps its numbers.</summary>
    public const string Retired = "retired";
}

/// <summary>Where the snapshot of the parties came from (ERD, G4).</summary>
public static class SnapshotSources
{
    /// <summary>Taken when the invoice was confirmed.</summary>
    public const string Confirmation = "confirmation";

    /// <summary>Frozen from the current master data when the invoice was loaded from the old system.</summary>
    public const string Migration = "migration";
}

/// <summary>The rounding rule of the module (PRD design decision 1): half away from zero, on decimals, to the two decimals of the currency.</summary>
public static class Rounding
{
    /// <summary>The decimals of every currency in v1.</summary>
    public const int Decimals = 2;

    /// <summary>Rounds a monetary amount.</summary>
    public static decimal Money(decimal amount) => decimal.Round(amount, Decimals, MidpointRounding.AwayFromZero);
}

/// <summary>The largest values the columns hold (PRD design decision 2). A larger one is refused, not left to fail in the database.</summary>
public static class AmountLimits
{
    /// <summary>The largest price or amount of money, in either direction.</summary>
    public const decimal Amount = 999_999_999_999.99m;

    /// <summary>The largest quantity, in either direction.</summary>
    public const decimal Quantity = 9_999_999_999.9999m;

    /// <summary>The largest conversion rate.</summary>
    public const decimal ConversionRate = 999_999_999_999.999999m;

    /// <summary>The largest VAT rate in percent that a stored line or VAT row holds, in either direction.</summary>
    public const decimal RatePercent = 999.99m;

    /// <summary>Whether an amount is not too large.</summary>
    public static bool Holds(decimal amount) => Math.Abs(amount) <= Amount;

    /// <summary>
    /// Whether the totals of an invoice about to be confirmed are not too large. No rate is below zero then, so the grand totals are at least as large as every other total but the discounts.
    /// </summary>
    public static bool Holds(InvoiceTotals totals)
    {
        ArgumentNullException.ThrowIfNull(totals);
        return Holds(totals.GrandTotal) && Holds(totals.GrandTotalAccounting) && totals.Rows.All(static r => Holds(r.Discount));
    }
}

/// <summary>The format of a document number (PRD N1): fixed text, <c>{yyyy}</c> for the year of the issue date, and <c>{counter:0000}</c> for the counter padded with zeros to the width of the zeros.</summary>
public static partial class NumberFormat
{
    /// <summary>The longest format.</summary>
    public const int MaxLength = 100;

    [GeneratedRegex(@"\{counter:(0{1,12})\}")]
    private static partial Regex CounterToken();

    /// <summary>Whether a format is usable: it has exactly one counter token and no other braces.</summary>
    public static bool IsValid(string? format)
    {
        if (string.IsNullOrWhiteSpace(format) || format.Length > MaxLength || CounterToken().Count(format) != 1)
        {
            return false;
        }

        var rest = CounterToken().Replace(format, string.Empty).Replace("{yyyy}", string.Empty, StringComparison.Ordinal);
        return !rest.Contains('{', StringComparison.Ordinal) && !rest.Contains('}', StringComparison.Ordinal);
    }

    /// <summary>Whether the counter restarts every year: the format has <c>{yyyy}</c>.</summary>
    public static bool RestartsEveryYear(string format)
    {
        ArgumentNullException.ThrowIfNull(format);
        return format.Contains("{yyyy}", StringComparison.Ordinal);
    }

    /// <summary>The number text of a counter in a year.</summary>
    public static string Render(string format, int year, long counter)
    {
        ArgumentNullException.ThrowIfNull(format);
        if (!IsValid(format))
        {
            throw new ArgumentException("The number format is not valid.", nameof(format));
        }

        var padded = CounterToken().Replace(format, match => counter.ToString("D" + match.Groups[1].Value.Length.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
        return padded.Replace("{yyyy}", year.ToString("D4", CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>
    /// The key of the sequence that holds the counter of a series (PRD N2): one sequence per series, and per year when the format has <c>{yyyy}</c> (year 0000 otherwise). The series id is in the key, so a
    /// series that replaces another with the same format starts its own counter and never meets the numbers of the retired one. A key is lower-case letters, digits and a few characters; a <see cref="Guid"/> is written in lower case.
    /// </summary>
    public static string SequenceKey(Guid sellerId, Guid seriesId, string format, int year, string documentType = DocumentTypes.Invoice)
        => (documentType == DocumentTypes.CreditNote ? "invoicing.credit-note:" : "invoicing.invoice:") + sellerId.ToString("D") + ":" + seriesId.ToString("D") + ":" + (RestartsEveryYear(format) ? year.ToString("D4", CultureInfo.InvariantCulture) : "0000");
}

/// <summary>One row of the VAT summary an invoice has after confirmation.</summary>
/// <param name="RatePercent">The rate in percent.</param>
/// <param name="Base">The sum of the line totals of this rate.</param>
/// <param name="Vat">The VAT of the base.</param>
/// <param name="Total">Base plus VAT.</param>
/// <param name="BaseAccounting">The base in the accounting currency.</param>
/// <param name="VatAccounting">The VAT in the accounting currency.</param>
/// <param name="TotalAccounting">Base plus VAT in the accounting currency.</param>
public sealed record VatSummaryRow(decimal RatePercent, decimal Base, decimal Vat, decimal Total, decimal BaseAccounting, decimal VatAccounting, decimal TotalAccounting)
{
    /// <summary>The document discount of the rate (PRD DC2): the base plus this is the sum of the line totals.</summary>
    public decimal Discount { get; init; }
}

/// <summary>The totals of an invoice (PRD I3).</summary>
/// <param name="TotalLines">The sum of the line totals.</param>
/// <param name="Rows">The VAT rows, one per rate, by rate.</param>
/// <param name="GrandTotal">The total of the lines plus the sum of the VAT.</param>
/// <param name="TotalLinesAccounting">The total of the lines in the accounting currency.</param>
/// <param name="GrandTotalAccounting">The grand total in the accounting currency: the sum of its parts.</param>
public sealed record InvoiceTotals(decimal TotalLines, IReadOnlyList<VatSummaryRow> Rows, decimal GrandTotal, decimal TotalLinesAccounting, decimal GrandTotalAccounting);

/// <summary>How an invoice is paid (PRD I13). The same list is the method of a payment in the payments module.</summary>
public static class PaymentMethods
{
    /// <summary>A bank transfer; the default.</summary>
    public const string BankTransfer = "bankTransfer";

    /// <summary>A QR code payment.</summary>
    public const string QrPayment = "qrPayment";

    /// <summary>Cash.</summary>
    public const string Cash = "cash";

    /// <summary>A payment card.</summary>
    public const string Card = "card";

    /// <summary>Cash on delivery.</summary>
    public const string CashOnDelivery = "cashOnDelivery";

    /// <summary>A voucher.</summary>
    public const string Voucher = "voucher";

    /// <summary>A cheque.</summary>
    public const string Cheque = "cheque";

    /// <summary>A virtual asset.</summary>
    public const string VirtualAsset = "virtualAsset";

    /// <summary>An offset against another debt.</summary>
    public const string Offset = "offset";

    /// <summary>Anything else.</summary>
    public const string Other = "other";

    private static readonly HashSet<string> All = new(StringComparer.Ordinal) { BankTransfer, QrPayment, Cash, Card, CashOnDelivery, Voucher, Cheque, VirtualAsset, Offset, Other };

    /// <summary>Whether the text is one of the methods.</summary>
    public static bool IsValid(string? method) => method is not null && All.Contains(method);

    /// <summary>Whether the method can be paid in personal contact at the moment of confirmation (PRD I14).</summary>
    public static bool CanBePaidAtConfirmation(string method) => method is Cash or Card or QrPayment;
}
