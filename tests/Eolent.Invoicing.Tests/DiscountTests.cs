using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Tests;

/// <summary>The money of line and document discounts (PRD DC1 to DC5) over many amounts, rates, discounts and conversion rates.</summary>
public sealed class DiscountTests
{
    private static readonly decimal[] Rates = [0m, 10m, 12m, 15m, 21m];
    private static readonly decimal[] ConversionRates = [1m, 24.335m, 25m, 0.043217m, 3.999999m];

    private static decimal Percent(Random random) => random.Next(6) switch { 0 => 0m, 1 => 100m, 2 => 50m, 3 => 33.33m, _ => random.Next(0, 10001) / 100m };

    private static InvoiceVatRow Row(VatSummaryRow r) => new() { RatePercent = r.RatePercent, Base = r.Base, Vat = r.Vat, Total = r.Total, BaseAccounting = r.BaseAccounting, VatAccounting = r.VatAccounting, TotalAccounting = r.TotalAccounting, Discount = r.Discount };

    // A confirmed invoice with random lines; some with a line discount, some with a typed total.
    private static Invoice Issued(Random random, decimal document, bool negative)
    {
        var invoice = new Invoice { Id = Guid.NewGuid(), ConversionRate = ConversionRates[random.Next(ConversionRates.Length)], DiscountPercent = document };
        var lines = random.Next(1, 6);
        for (var i = 0; i < lines; i++)
        {
            var quantity = random.Next(1, 200000) / 10000m;
            var price = random.Next(1, 500000) / 100m;
            var discount = random.Next(2) == 0 ? 0m : Percent(random);
            var typed = random.Next(6) == 0;
            var sign = negative && i > 0 && random.Next(4) == 0 ? -1m : 1m;
            invoice.Lines.Add(new InvoiceLine
            {
                Id = Guid.NewGuid(),
                Position = i + 1,
                Quantity = quantity * sign,
                UnitPrice = typed ? null : price,
                DiscountPercent = typed ? 0m : discount,
                TaxRatePercent = Rates[random.Next(Rates.Length)],
                LineTotal = typed ? sign * price : InvoiceCalculator.LineTotal(quantity * sign, price, discount),
            });
        }

        var totals = invoice.Calculate();
        invoice.VatRows.AddRange(totals.Rows.Select(Row));
        (invoice.TotalLines, invoice.GrandTotal) = (totals.TotalLines, totals.GrandTotal);
        return invoice;
    }

    private static Invoice Note(CreditCalculation calculation, IReadOnlyList<InvoiceLine> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            lines[i].LineTotal = calculation.LineTotals[i];
        }

        var note = new Invoice();
        note.Lines.AddRange(lines);
        note.VatRows.AddRange(calculation.Totals.Rows.Select(Row));
        return note;
    }

    private static void AssertNothingLeft(Invoice invoice, IEnumerable<Invoice> notes, int seed)
    {
        var rows = invoice.VatRows.Concat(notes.SelectMany(static n => n.VatRows)).GroupBy(static r => r.RatePercent);
        foreach (var rate in rows)
        {
            var left = (rate.Sum(static r => r.Base), rate.Sum(static r => r.Vat), rate.Sum(static r => r.Total), rate.Sum(static r => r.BaseAccounting), rate.Sum(static r => r.VatAccounting), rate.Sum(static r => r.TotalAccounting));
            Assert.True(left == (0m, 0m, 0m, 0m, 0m, 0m), $"seed {seed}, rate {rate.Key}: {left} is left");
        }
    }

    [Fact]
    [Trait("requirement", "DC1")]
    public void A_line_discount_is_rounded_once()
    {
        var random = new Random(1);
        for (var i = 0; i < 50000; i++)
        {
            var quantity = random.Next(-100000, 100001) / 10000m;
            var price = random.Next(0, 10_000_000) / 100m;
            var percent = Percent(random);
            var total = InvoiceCalculator.LineTotal(quantity, price, percent);
            Assert.Equal(Rounding.Money(quantity * price * (1m - (percent / 100m))), total);
            Assert.Equal(Rounding.Money(quantity * price), InvoiceCalculator.LineTotal(quantity, price));
            if (percent == 100m)
            {
                Assert.Equal(0m, total);
            }
        }
    }

    [Fact]
    [Trait("requirement", "DC2")]
    [Trait("requirement", "DC3")]
    public void Per_rate_the_base_is_the_sum_less_the_rounded_discount_and_the_totals_are_the_sums_of_the_rows()
    {
        for (var seed = 0; seed < 5000; seed++)
        {
            var random = new Random(seed);
            var invoice = Issued(random, Percent(random), true);
            var totals = invoice.Calculate();
            foreach (var row in totals.Rows)
            {
                var sum = invoice.Lines.Where(l => l.TaxRatePercent == row.RatePercent).Sum(static l => l.LineTotal);
                Assert.Equal(Rounding.Money(sum * invoice.DiscountPercent / 100m), row.Discount);
                Assert.Equal(sum, row.Base + row.Discount);
                Assert.Equal(Rounding.Money(row.Base * row.RatePercent / 100m), row.Vat);
                Assert.Equal(row.Base + row.Vat, row.Total);
                Assert.Equal(Rounding.Money(row.Base * invoice.ConversionRate), row.BaseAccounting);
                Assert.Equal(row.BaseAccounting + row.VatAccounting, row.TotalAccounting);
                Assert.False(sum >= 0m && row.Base < 0m, "a discount took a rate below zero");
            }

            Assert.Equal(totals.Rows.Sum(static r => r.Base), totals.TotalLines);
            Assert.Equal(totals.Rows.Sum(static r => r.Total), totals.GrandTotal);
            Assert.Equal(totals.Rows.Sum(static r => r.TotalAccounting), totals.GrandTotalAccounting);
        }
    }

    [Fact]
    [Trait("requirement", "DC5")]
    [Trait("requirement", "CN6")]
    public void A_full_credit_of_a_discounted_invoice_nets_to_exactly_zero()
    {
        for (var seed = 0; seed < 5000; seed++)
        {
            var random = new Random(seed);
            var invoice = Issued(random, Percent(random), false);
            if (invoice.GrandTotal is not > 0m)
            {
                continue;
            }

            var lines = CreditNoteCalculator.Everything(invoice, []);
            var calculation = CreditNoteCalculator.Calculate(invoice, [], lines);
            Assert.True(calculation.Problem == CreditProblem.None, $"seed {seed}: {calculation.Problem}");
            Assert.Equal(-invoice.GrandTotal, calculation.Totals.GrandTotal);
            foreach (var row in calculation.Totals.Rows)
            {
                Assert.Equal(-invoice.VatRows.Single(r => r.RatePercent == row.RatePercent).Discount, row.Discount);
            }

            AssertNothingLeft(invoice, [Note(calculation, lines)], seed);
        }
    }

    [Fact]
    [Trait("requirement", "DC5")]
    [Trait("requirement", "CN5")]
    public void A_discounted_invoice_credited_in_parts_stays_within_its_figures_and_ends_at_exactly_zero()
    {
        for (var seed = 0; seed < 5000; seed++)
        {
            var random = new Random(seed);
            var invoice = Issued(random, Percent(random), false);
            if (invoice.GrandTotal is not > 0m)
            {
                continue;
            }

            var confirmed = new List<Invoice>();

            // Every line by line, in up to three parts, one part per credit note.
            foreach (var line in invoice.Lines.OrderBy(_ => random.Next()).ToList())
            {
                for (var part = 0; part < 3; part++)
                {
                    var left = CreditNoteCalculator.LeftOfLines(invoice, confirmed)[line.Id].Quantity;
                    if (left == 0m)
                    {
                        break;
                    }

                    var quantity = part == 2 || line.UnitPrice is null || random.Next(3) == 0 ? left : Math.Truncate(left * random.Next(1, 100) / 100m * 10000m) / 10000m;
                    if (quantity == 0m)
                    {
                        continue;
                    }

                    var lines = new[] { CreditNoteCalculator.ByLine(line, quantity, 1) };
                    var calculation = CreditNoteCalculator.Calculate(invoice, confirmed, lines);
                    Assert.True(calculation.Problem == CreditProblem.None, $"seed {seed}: {calculation.Problem}");
                    confirmed.Add(Note(calculation, lines));
                }

                foreach (var row in invoice.VatRows)
                {
                    var left = row.Base + confirmed.SelectMany(static n => n.VatRows).Where(r => r.RatePercent == row.RatePercent).Sum(static r => r.Base);
                    Assert.True(left >= 0m && left <= row.Base, $"seed {seed}: base {left} of {row.Base}");
                }
            }

            AssertNothingLeft(invoice, confirmed, seed);
        }
    }

    [Fact]
    [Trait("requirement", "DC5")]
    public void Amounts_credited_by_rate_get_no_document_discount_and_the_rest_still_nets_to_zero()
    {
        for (var seed = 0; seed < 3000; seed++)
        {
            var random = new Random(seed);
            var invoice = Issued(random, Percent(random), false);
            if (invoice.VatRows.FirstOrDefault(static r => r.Base > 0.01m) is not { } row)
            {
                continue;
            }

            var amount = random.Next(1, (int)(row.Base * 100m)) / 100m;
            var lines = new[] { CreditNoteCalculator.ByRate(invoice, row.RatePercent, "Allowance", amount, 1) };
            var calculation = CreditNoteCalculator.Calculate(invoice, [], lines);
            Assert.Equal(CreditProblem.None, calculation.Problem);
            var credited = Assert.Single(calculation.Totals.Rows);
            Assert.Equal((-amount, 0m), (credited.Base, credited.Discount));
            var confirmed = new List<Invoice> { Note(calculation, lines) };

            var rest = CreditNoteCalculator.Everything(invoice, confirmed);
            if (rest.Count > 0)
            {
                var remaining = CreditNoteCalculator.Calculate(invoice, confirmed, rest);
                Assert.True(remaining.Problem == CreditProblem.None, $"seed {seed}: {remaining.Problem}");
                confirmed.Add(Note(remaining, rest));
            }

            AssertNothingLeft(invoice, confirmed, seed);
        }
    }
}
