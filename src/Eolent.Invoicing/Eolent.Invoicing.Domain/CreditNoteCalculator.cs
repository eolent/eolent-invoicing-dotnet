using System;
using System.Collections.Generic;
using System.Linq;

namespace Eolent.Invoicing.Domain;

/// <summary>Why a set of credit note lines cannot stand (PRD CN3, CN5).</summary>
public enum CreditProblem
{
    /// <summary>Nothing is wrong.</summary>
    None,

    /// <summary>A line names a line the invoice does not have.</summary>
    LineNotOnInvoice,

    /// <summary>A line credits more of an invoice line than remains, or with the other sign than the invoice line's quantity.</summary>
    LineExceeded,

    /// <summary>A line with a typed total is credited in part.</summary>
    TypedLineOnlyWhole,

    /// <summary>A rate would be credited beyond what remains of the invoice's VAT row.</summary>
    RateExceeded,

    /// <summary>More would be credited in all than the invoice charged: only possible on an invoice with a negative VAT row, from before PRD I3b.</summary>
    TotalExceeded,
}

/// <summary>What a credit note amounts to: the total of every line, the VAT rows and the totals, all as signed differences (PRD CN8).</summary>
/// <param name="LineTotals">The total of each line, in the order the lines were given.</param>
/// <param name="Totals">The VAT rows and the totals.</param>
/// <param name="Problem">The first rule the lines break, or <see cref="CreditProblem.None"/>. The figures of a set that breaks one are for reading only.</param>
public sealed record CreditCalculation(IReadOnlyList<decimal> LineTotals, InvoiceTotals Totals, CreditProblem Problem);

/// <summary>
/// The arithmetic of a credit note (PRD CN3, CN5, CN6, CN8). Pure: it reads the invoice, the confirmed credit notes of that invoice and the lines of the credit note, and reads no price, tax rate or conversion rate of
/// today. An invoice credited in full, at once or in parts, nets to exactly zero in every figure, in both currencies.
/// </summary>
public static class CreditNoteCalculator
{
    private sealed record Remaining(decimal Base, decimal Vat, decimal BaseAccounting, decimal VatAccounting);

    /// <summary>
    /// Computes a credit note's lines against what remains of the invoice. A line with <see cref="InvoiceLine.CorrectsLineId"/> gets its total from its (signed, already negated) quantity; a line without one (by
    /// rate) keeps its total. <paramref name="invoice"/> needs its lines and VAT rows, and so does every one of <paramref name="confirmed"/>.
    /// </summary>
    public static CreditCalculation Calculate(Invoice invoice, IReadOnlyCollection<Invoice> confirmed, IReadOnlyList<InvoiceLine> lines)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(confirmed);
        ArgumentNullException.ThrowIfNull(lines);
        var problem = CreditProblem.None;
        void Refuse(CreditProblem found) => problem = problem == CreditProblem.None ? found : problem;

        var original = invoice.Lines.ToDictionary(static l => l.Id);
        var left = LeftOfLines(invoice, confirmed);
        var totals = new List<decimal>(lines.Count);
        foreach (var line in lines)
        {
            if (line.CorrectsLineId is not { } id)
            {
                totals.Add(line.LineTotal);
                continue;
            }

            if (!original.TryGetValue(id, out var source))
            {
                Refuse(CreditProblem.LineNotOnInvoice);
                totals.Add(0m);
                continue;
            }

            var (quantityLeft, totalLeft) = left[id];
            var quantity = -line.Quantity;
            if (quantity != quantityLeft && (Math.Sign(quantity) != Math.Sign(source.Quantity) || Math.Abs(quantity) > Math.Abs(quantityLeft)))
            {
                Refuse(CreditProblem.LineExceeded);
            }
            else if (quantity == quantityLeft && quantityLeft == 0m && source.Quantity != 0m)
            {
                Refuse(CreditProblem.LineExceeded);
            }

            if (source.UnitPrice is null && !(quantity == source.Quantity && quantityLeft == source.Quantity))
            {
                Refuse(CreditProblem.TypedLineOnlyWhole);
            }

            // The last of a line takes exactly the rest of its total; a part takes quantity times price, never more than the rest.
            var amount = quantity == quantityLeft || source.UnitPrice is not { } price
                ? totalLeft
                : Within(InvoiceCalculator.LineTotal(quantity, price, source.DiscountPercent), totalLeft);
            totals.Add(-amount);
            left[id] = (quantityLeft - quantity, totalLeft - amount);
        }

        var remaining = LeftOfRates(invoice, confirmed);
        var rate = invoice.ConversionRate;
        var rows = new List<VatSummaryRow>();
        var creditedByLine = confirmed.SelectMany(static c => c.Lines).Where(static l => l.CorrectsLineId is not null).ToLookup(static l => l.TaxRatePercent, static l => l.LineTotal);
        foreach (var group in lines.Select((line, index) => (line.TaxRatePercent, ByLine: line.CorrectsLineId is not null, Total: totals[index])).GroupBy(static l => l.TaxRatePercent).OrderBy(static g => g.Key))
        {
            var percent = group.Key;

            // The document discount of the invoice is on what is credited by line, not on an amount credited by rate, which is a base already (PRD DC5). It is rounded on everything credited by line so far, less
            // what the earlier credit notes took of it, so that parts add up to the discount of the invoice and nothing of a rate is left over.
            var earlier = creditedByLine[percent].Sum();
            var now = group.Where(static l => l.ByLine).Sum(static l => l.Total);
            var discount = InvoiceCalculator.Discount(earlier + now, invoice.DiscountPercent) - InvoiceCalculator.Discount(earlier, invoice.DiscountPercent);
            var baseAmount = group.Sum(static l => l.Total) - discount;
            var invoiced = invoice.VatRows.FirstOrDefault(r => r.RatePercent == percent);
            var rest = remaining.GetValueOrDefault(percent) ?? new Remaining(0m, 0m, 0m, 0m);
            var (low, high) = (Math.Min(0m, invoiced?.Base ?? 0m), Math.Max(0m, invoiced?.Base ?? 0m));
            var after = rest.Base + baseAmount;
            if (baseAmount != 0m && (after < low || after > high))
            {
                Refuse(CreditProblem.RateExceeded);
            }

            decimal vat, baseAccounting, vatAccounting;
            if (after == 0m)
            {
                // The row that brings the base of the rate to zero takes exactly what remains, so that nothing of a rate is left over by rounding.
                (vat, baseAccounting, vatAccounting) = (-rest.Vat, -rest.BaseAccounting, -rest.VatAccounting);
            }
            else
            {
                vat = Keep(Rounding.Money(baseAmount * percent / 100m), rest.Vat, invoiced?.Vat ?? 0m);
                baseAccounting = Keep(Rounding.Money(baseAmount * rate), rest.BaseAccounting, invoiced?.BaseAccounting ?? 0m);
                vatAccounting = Keep(Rounding.Money(vat * rate), rest.VatAccounting, invoiced?.VatAccounting ?? 0m);
            }

            rows.Add(new VatSummaryRow(percent, baseAmount, vat, baseAmount + vat, baseAccounting, vatAccounting, baseAccounting + vatAccounting) { Discount = discount });
        }

        var totalLines = rows.Sum(static r => r.Base);

        // The credited total never exceeds the grand total (CN5). The limits of the rates give that, unless a row is negative: then the other rates alone could credit more than was charged.
        if (invoice.VatRows.Any(static r => r.Base < 0m) && invoice.VatRows.Sum(static r => r.Total) + confirmed.SelectMany(static c => c.VatRows).Sum(static r => r.Total) + rows.Sum(static r => r.Total) < 0m)
        {
            Refuse(CreditProblem.TotalExceeded);
        }

        return new CreditCalculation(
            totals,
            new InvoiceTotals(totalLines, rows, totalLines + rows.Sum(static r => r.Vat), rows.Sum(static r => r.BaseAccounting), rows.Sum(static r => r.TotalAccounting)),
            problem);
    }

    /// <summary>
    /// The lines of a draft created without any (PRD CN3): everything that remains. These are the invoice's lines when nothing was credited yet and they add up to its VAT rows, and otherwise one by-rate line per
    /// rate with what remains of it. The new lines have no identifier, invoice or creation time yet.
    /// </summary>
    public static IReadOnlyList<InvoiceLine> Everything(Invoice invoice, IReadOnlyCollection<Invoice> confirmed)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(confirmed);
        if (confirmed.Count == 0 && AddsUp(invoice))
        {
            return [.. invoice.Lines.OrderBy(static l => l.Position).Select(static (l, index) => ByLine(l, l.Quantity, index + 1))];
        }

        return
        [
            .. LeftOfRates(invoice, confirmed)
                .Where(static r => r.Value.Base != 0m)
                .OrderBy(static r => r.Key)
                .Select((r, index) => ByRate(invoice, r.Key, (invoice.DocumentNumber ?? string.Empty) + " (" + r.Key.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " %)", r.Value.Base, index + 1)),
        ];
    }

    /// <summary>A line that credits <paramref name="quantity"/> (with the sign of the invoice line's quantity) of a line of the invoice; its total is computed by <see cref="Calculate"/>.</summary>
    public static InvoiceLine ByLine(InvoiceLine source, decimal quantity, int position)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new InvoiceLine
        {
            Position = position,
            CorrectsLineId = source.Id,
            ProductId = source.ProductId,
            Narration = source.Narration,
            Quantity = -quantity,
            UnitPrice = source.UnitPrice,
            DiscountPercent = source.DiscountPercent,
            TaxRateId = source.TaxRateId,
            TaxRatePercent = source.TaxRatePercent,
        };
    }

    /// <summary>
    /// A line that credits an amount without VAT at a rate of the invoice: no price, the quantity -1. The tax rate is that of a line of the invoice with this percent (a loaded invoice may have a VAT row without
    /// such a line: then that of its first line; the percent is what counts).
    /// </summary>
    public static InvoiceLine ByRate(Invoice invoice, decimal ratePercent, string narration, decimal amount, int position)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var source = invoice.Lines.OrderBy(static l => l.Position).FirstOrDefault(l => l.TaxRatePercent == ratePercent) ?? invoice.Lines.OrderBy(static l => l.Position).FirstOrDefault();
        return new InvoiceLine
        {
            Position = position,
            Narration = narration,
            Quantity = -1m,
            TaxRateId = source?.TaxRateId ?? Guid.Empty,
            TaxRatePercent = ratePercent,
            LineTotal = -amount,
        };
    }

    /// <summary>What remains of each line of the invoice: the quantity and the total.</summary>
    public static Dictionary<Guid, (decimal Quantity, decimal Total)> LeftOfLines(Invoice invoice, IReadOnlyCollection<Invoice> confirmed)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(confirmed);
        var credited = confirmed.SelectMany(static c => c.Lines).Where(static l => l.CorrectsLineId is not null).ToLookup(static l => l.CorrectsLineId!.Value);
        return invoice.Lines.ToDictionary(static l => l.Id, l => (l.Quantity + credited[l.Id].Sum(static c => c.Quantity), l.LineTotal + credited[l.Id].Sum(static c => c.LineTotal)));
    }

    private static Dictionary<decimal, Remaining> LeftOfRates(Invoice invoice, IReadOnlyCollection<Invoice> confirmed)
        => invoice.VatRows.Concat(confirmed.SelectMany(static c => c.VatRows))
            .GroupBy(static r => r.RatePercent)
            .ToDictionary(static g => g.Key, static g => new Remaining(g.Sum(static r => r.Base), g.Sum(static r => r.Vat), g.Sum(static r => r.BaseAccounting), g.Sum(static r => r.VatAccounting)));

    private static bool AddsUp(Invoice invoice)
    {
        var sums = invoice.Lines.GroupBy(static l => l.TaxRatePercent).ToDictionary(static g => g.Key, static g => g.Sum(static l => l.LineTotal));
        return invoice.Lines.Count > 0
            && sums.All(s => invoice.VatRows.Any(r => r.RatePercent == s.Key && r.Base == s.Value - InvoiceCalculator.Discount(s.Value, invoice.DiscountPercent)))
            && invoice.VatRows.All(r => sums.ContainsKey(r.RatePercent) || r.Base == 0m);
    }

    // The amount, no larger than what is left and never of the other sign.
    private static decimal Within(decimal amount, decimal left) => Math.Sign(amount) != Math.Sign(left) ? 0m : Math.Abs(amount) > Math.Abs(left) ? left : amount;

    // A difference that keeps what remains between zero and the invoice's figure: never past zero, never above the row, never turned round.
    private static decimal Keep(decimal difference, decimal remaining, decimal invoiced)
    {
        var kept = Math.Clamp(remaining + difference, Math.Min(0m, invoiced), Math.Max(0m, invoiced)) - remaining;
        return Math.Sign(kept) == Math.Sign(difference) ? kept : 0m;
    }
}
