using System;
using System.Collections.Generic;
using System.Linq;

namespace Eolent.Invoicing.Domain;

/// <summary>
/// The arithmetic of an invoice (PRD I2, I3): one rounding rule (half away from zero), VAT per rate group and never per line, and the accounting amounts converted part by part so that they add up.
/// Pure: the same lines give the same totals whether the invoice is previewed or confirmed.
/// </summary>
public static class InvoiceCalculator
{
    /// <summary>The total of a line: quantity times the unit price less the line discount in percent, rounded once to the decimals of the currency (PRD I2, DC1).</summary>
    public static decimal LineTotal(decimal quantity, decimal unitPrice, decimal discountPercent = 0m) => Rounding.Money(quantity * unitPrice * (100m - discountPercent) / 100m);

    /// <summary>The amount of the document discount of one rate (PRD DC2): the sum of the line totals of the rate times the percent, rounded.</summary>
    public static decimal Discount(decimal sum, decimal discountPercent) => Rounding.Money(sum * discountPercent / 100m);

    /// <summary>Computes the totals of lines given as (line total, rate in percent), with the rate that converts to the accounting currency and the document discount in percent (PRD DC2).</summary>
    public static InvoiceTotals Calculate(IEnumerable<(decimal LineTotal, decimal RatePercent)> lines, decimal conversionRate, decimal discountPercent = 0m)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(conversionRate);
        var rows = lines
            .GroupBy(static l => l.RatePercent)
            .OrderBy(static g => g.Key)
            .Select(g =>
            {
                var rate = g.Key;
                var sum = Rounding.Money(g.Sum(static l => l.LineTotal));
                var discount = Discount(sum, discountPercent);
                var baseAmount = sum - discount;
                var vat = Rounding.Money(baseAmount * rate / 100m);
                var baseAccounting = Rounding.Money(baseAmount * conversionRate);
                var vatAccounting = Rounding.Money(vat * conversionRate);
                return new VatSummaryRow(rate, baseAmount, vat, baseAmount + vat, baseAccounting, vatAccounting, baseAccounting + vatAccounting) { Discount = discount };
            })
            .ToList();
        var totalLines = rows.Sum(static r => r.Base);
        return new InvoiceTotals(totalLines, rows, totalLines + rows.Sum(static r => r.Vat), rows.Sum(static r => r.BaseAccounting), rows.Sum(static r => r.TotalAccounting));
    }
}
