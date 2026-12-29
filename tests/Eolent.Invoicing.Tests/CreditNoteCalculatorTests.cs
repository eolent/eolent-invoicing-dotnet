using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Tests;

/// <summary>The arithmetic of a credit note (PRD CN3, CN5, CN6, CN8): the limits, the rounding remainder and the sign.</summary>
public sealed class CreditNoteCalculatorTests
{
    private static readonly decimal[] Percents = [0m, 0.5m, 10m, 12m, 15m, 21m];

    private static Invoice Issued(decimal conversionRate, params (decimal Quantity, decimal? UnitPrice, decimal Total, decimal Percent)[] lines)
    {
        var invoice = new Invoice { Id = Guid.CreateVersion7(), ConversionRate = conversionRate, DocumentNumber = "20260001", Status = InvoiceStatuses.Confirmed };
        var position = 0;
        foreach (var (quantity, price, total, percent) in lines)
        {
            invoice.Lines.Add(new InvoiceLine
            {
                Id = Guid.CreateVersion7(),
                Position = ++position,
                Narration = "Line " + position.ToString(CultureInfo.InvariantCulture),
                Quantity = quantity,
                UnitPrice = price,
                LineTotal = price is { } unit ? InvoiceCalculator.LineTotal(quantity, unit) : total,
                TaxRatePercent = percent,
                TaxRateId = Guid.CreateVersion7(),
            });
        }

        var totals = invoice.Calculate();
        invoice.VatRows.AddRange(totals.Rows.Select(Row));
        invoice.TotalLines = totals.TotalLines;
        invoice.GrandTotal = totals.GrandTotal;
        invoice.TotalLinesAccounting = totals.TotalLinesAccounting;
        invoice.GrandTotalAccounting = totals.GrandTotalAccounting;
        return invoice;
    }

    private static InvoiceVatRow Row(VatSummaryRow r) => new() { RatePercent = r.RatePercent, Base = r.Base, Vat = r.Vat, Total = r.Total, BaseAccounting = r.BaseAccounting, VatAccounting = r.VatAccounting, TotalAccounting = r.TotalAccounting };

    // What confirming stores, without the use case.
    private static Invoice Confirm(List<Invoice> confirmed, CreditCalculation calculation, InvoiceLine[] lines)
    {
        var note = new Invoice { Id = Guid.CreateVersion7(), DocumentType = DocumentTypes.CreditNote };
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i].LineTotal = calculation.LineTotals[i];
            note.Lines.Add(lines[i]);
        }

        note.VatRows.AddRange(calculation.Totals.Rows.Select(Row));
        confirmed.Add(note);
        return note;
    }

    private static (CreditCalculation Calculation, Invoice? Note) Credit(Invoice invoice, List<Invoice> confirmed, params InvoiceLine[] lines)
    {
        var calculation = CreditNoteCalculator.Calculate(invoice, confirmed, lines);
        return (calculation, calculation.Problem == CreditProblem.None && calculation.Totals.GrandTotal < 0m ? Confirm(confirmed, calculation, lines) : null);
    }

    private static InvoiceLine ByLine(Invoice invoice, int position, decimal quantity) => CreditNoteCalculator.ByLine(invoice.Lines[position - 1], quantity, 1);

    private static InvoiceLine ByRate(Invoice invoice, decimal percent, decimal amount) => CreditNoteCalculator.ByRate(invoice, percent, "Discount", amount, 1);

    private static void AssertWithinTheInvoice(Invoice invoice, IReadOnlyCollection<Invoice> confirmed, int seed)
    {
        foreach (var row in invoice.VatRows)
        {
            var credited = confirmed.SelectMany(static c => c.VatRows).Where(r => r.RatePercent == row.RatePercent).ToList();
            foreach (var (name, invoiced, difference) in new[]
            {
                ("base", row.Base, credited.Sum(static r => r.Base)),
                ("vat", row.Vat, credited.Sum(static r => r.Vat)),
                ("base accounting", row.BaseAccounting, credited.Sum(static r => r.BaseAccounting)),
                ("vat accounting", row.VatAccounting, credited.Sum(static r => r.VatAccounting)),
            })
            {
                var left = invoiced + difference;
                Assert.True(left >= Math.Min(0m, invoiced) && left <= Math.Max(0m, invoiced), $"seed {seed}: {name} of {row.RatePercent} % leaves {left} of {invoiced}");
            }
        }

        foreach (var (id, (quantity, _)) in CreditNoteCalculator.LeftOfLines(invoice, confirmed))
        {
            var line = invoice.Lines.Single(l => l.Id == id);
            Assert.True(quantity >= Math.Min(0m, line.Quantity) && quantity <= Math.Max(0m, line.Quantity), $"seed {seed}: quantity of line {line.Position} leaves {quantity}");
        }
    }

    private static void AssertNothingLeft(Invoice invoice, IReadOnlyCollection<Invoice> confirmed, int seed)
    {
        foreach (var percent in invoice.VatRows.Select(static r => r.RatePercent))
        {
            var rows = invoice.VatRows.Concat(confirmed.SelectMany(static c => c.VatRows)).Where(r => r.RatePercent == percent).ToList();
            Assert.True((0m, 0m, 0m, 0m, 0m, 0m) == (rows.Sum(static r => r.Base), rows.Sum(static r => r.Vat), rows.Sum(static r => r.Total), rows.Sum(static r => r.BaseAccounting), rows.Sum(static r => r.VatAccounting), rows.Sum(static r => r.TotalAccounting)), $"seed {seed}: something of {percent} % is left");
        }
    }

    [Theory]
    [Trait("requirement", "CN5")]
    [Trait("requirement", "CN6")]
    [InlineData(0)]
    [InlineData(1000)]
    public void Credited_in_parts_by_line_and_by_rate_and_then_the_rest_an_invoice_nets_to_exactly_zero(int firstSeed)
    {
        for (var seed = firstSeed; seed < firstSeed + 1000; seed++)
        {
            var random = new Random(seed);
            var rate = random.Next(3) == 0 ? 1m : random.Next(1, 40_000_000) / 1_000_000m;
            var lines = new List<(decimal, decimal?, decimal, decimal)>();
            var count = random.Next(1, 8);
            var percents = Percents.OrderBy(_ => random.Next()).Take(random.Next(1, 4)).ToArray();
            for (var i = 0; i < count; i++)
            {
                var percent = percents[random.Next(percents.Length)];
                var quantity = random.Next(2) == 0 ? random.Next(1, 6) : random.Next(1, 100_000) / 10_000m;
                var sign = random.Next(5) == 0 ? -1 : 1;
                if (random.Next(4) == 0)
                {
                    lines.Add((quantity, null, sign * random.Next(1, 100_000) / 100m, percent));
                }
                else
                {
                    var price = random.Next(3) == 0 ? random.Next(1, 10) / 100m : random.Next(1, 100_000) / 100m;
                    lines.Add((quantity, sign * price, 0m, percent));
                }
            }

            // I3b: no rate sums below zero.
            foreach (var percent in percents)
            {
                var sum = lines.Where(l => l.Item4 == percent).Sum(static l => l.Item2 is { } p ? InvoiceCalculator.LineTotal(l.Item1, p) : l.Item3);
                if (sum < 0m)
                {
                    lines.Add((1m, null, -sum + (random.Next(100) / 100m), percent));
                }
            }

            var invoice = Issued(rate, [.. lines]);
            if (invoice.GrandTotal <= 0m)
            {
                continue;
            }

            var confirmed = new List<Invoice>();
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var credit = new List<InvoiceLine>();
                var left = CreditNoteCalculator.LeftOfLines(invoice, confirmed);
                foreach (var line in invoice.Lines.Where(_ => random.Next(3) == 0))
                {
                    var quantity = left[line.Id].Quantity;
                    if (quantity != 0m)
                    {
                        var part = line.UnitPrice is null || random.Next(3) == 0 ? quantity : Math.Max(0.0001m, Math.Round(quantity * random.Next(1, 100) / 100m, 4));
                        credit.Add(CreditNoteCalculator.ByLine(line, part, credit.Count + 1));
                    }
                }

                foreach (var row in invoice.VatRows.Where(_ => random.Next(3) == 0))
                {
                    var rest = row.Base + confirmed.SelectMany(static c => c.VatRows).Where(r => r.RatePercent == row.RatePercent).Sum(static r => r.Base);
                    if (rest > 0m)
                    {
                        var amount = random.Next(4) == 0 ? rest : random.Next(1, (int)(rest * 100m) + 1) / 100m;
                        credit.Add(CreditNoteCalculator.ByRate(invoice, row.RatePercent, "Part", amount, credit.Count + 1));
                    }
                }

                Credit(invoice, confirmed, [.. credit]);
                AssertWithinTheInvoice(invoice, confirmed, seed);
            }

            var rest1 = CreditNoteCalculator.Everything(invoice, confirmed);
            var (last, _) = Credit(invoice, confirmed, [.. rest1]);
            Assert.True(last.Problem == CreditProblem.None, $"seed {seed}: the rest is refused with {last.Problem}");
            AssertNothingLeft(invoice, confirmed, seed);
            Assert.True(
                (-invoice.TotalLines, -invoice.GrandTotal, -invoice.TotalLinesAccounting, -invoice.GrandTotalAccounting)
                    == (confirmed.Sum(static c => c.VatRows.Sum(static r => r.Base)), confirmed.Sum(static c => c.VatRows.Sum(static r => r.Total)), confirmed.Sum(static c => c.VatRows.Sum(static r => r.BaseAccounting)), confirmed.Sum(static c => c.VatRows.Sum(static r => r.TotalAccounting))),
                $"seed {seed}: the totals do not net to zero");
        }
    }

    [Fact]
    [Trait("requirement", "CN3")]
    [Trait("requirement", "CN6")]
    [Trait("requirement", "CN8")]
    public void Credited_at_once_every_figure_is_the_invoices_negated()
    {
        var invoice = Issued(24.335m, (3m, 0.05m, 0m, 21m), (1m, null, 1234.57m, 12m), (2.5m, 19.99m, 0m, 21m));
        var lines = CreditNoteCalculator.Everything(invoice, []);
        Assert.All(lines, static l => Assert.NotNull(l.CorrectsLineId));
        Assert.Equal([-3m, -1m, -2.5m], lines.Select(static l => l.Quantity));
        var calculation = CreditNoteCalculator.Calculate(invoice, [], lines);
        Assert.Equal(CreditProblem.None, calculation.Problem);
        Assert.Equal(invoice.Lines.Select(static l => -l.LineTotal), calculation.LineTotals);
        Assert.Equal((-invoice.TotalLines, -invoice.GrandTotal, -invoice.TotalLinesAccounting, -invoice.GrandTotalAccounting),
            (calculation.Totals.TotalLines, calculation.Totals.GrandTotal, calculation.Totals.TotalLinesAccounting, calculation.Totals.GrandTotalAccounting));
    }

    [Fact]
    [Trait("requirement", "CN6")]
    public void The_part_that_brings_a_rate_to_zero_takes_the_remaining_VAT_and_accounting_amounts()
    {
        // 3 x 0.05 at 21 %: VAT of the whole is 0.03, of each third 0.01; 0.10 at 21 % would be 0.02.
        var invoice = Issued(3.3m, (3m, 0.05m, 0m, 21m));
        var confirmed = new List<Invoice>();
        for (var i = 0; i < 3; i++)
        {
            var (calculation, note) = Credit(invoice, confirmed, ByLine(invoice, 1, 1m));
            Assert.NotNull(note);
            Assert.Equal(-0.05m, calculation.Totals.TotalLines);
        }

        AssertNothingLeft(invoice, confirmed, 0);

        // Parts whose own rounding would take more than the invoice has: no row takes more than remains.
        var small = Issued(1m, (10m, null, 0.10m, 21m));
        var parts = new List<Invoice>();
        for (var i = 0; i < 10; i++)
        {
            Assert.NotNull(Credit(small, parts, ByRate(small, 21m, 0.01m)).Note);
            AssertWithinTheInvoice(small, parts, i);
        }

        AssertNothingLeft(small, parts, 1);
    }

    [Fact]
    [Trait("requirement", "CN5")]
    public void More_than_was_invoiced_is_refused_per_rate_and_per_line()
    {
        var invoice = Issued(1m, (2m, 50m, 0m, 21m), (1m, null, 10m, 12m));
        var confirmed = new List<Invoice>();
        Assert.Equal(CreditProblem.LineExceeded, Credit(invoice, confirmed, ByLine(invoice, 1, 2.0001m)).Calculation.Problem);
        Assert.Equal(CreditProblem.LineExceeded, Credit(invoice, confirmed, ByLine(invoice, 1, -1m)).Calculation.Problem);
        Assert.Equal(CreditProblem.LineExceeded, Credit(invoice, confirmed, ByLine(invoice, 1, 1.5m), ByLine(invoice, 1, 1m)).Calculation.Problem);
        Assert.Equal(CreditProblem.TypedLineOnlyWhole, Credit(invoice, confirmed, ByLine(invoice, 2, 0.5m)).Calculation.Problem);
        Assert.Equal(CreditProblem.RateExceeded, Credit(invoice, confirmed, ByRate(invoice, 21m, 100.01m)).Calculation.Problem);
        Assert.Equal(CreditProblem.RateExceeded, Credit(invoice, confirmed, ByRate(invoice, 15m, 1m)).Calculation.Problem);
        Assert.Equal(CreditProblem.RateExceeded, Credit(invoice, confirmed, ByLine(invoice, 1, 1m), ByRate(invoice, 21m, 50.01m)).Calculation.Problem);
        Assert.Empty(confirmed);

        Assert.NotNull(Credit(invoice, confirmed, ByRate(invoice, 21m, 100m)).Note);
        // The line still has its quantity, but the rate has nothing left.
        Assert.Equal(CreditProblem.RateExceeded, Credit(invoice, confirmed, ByLine(invoice, 1, 1m)).Calculation.Problem);
        Assert.NotNull(Credit(invoice, confirmed, [.. CreditNoteCalculator.Everything(invoice, confirmed)]).Note);
        Assert.Empty(CreditNoteCalculator.Everything(invoice, confirmed));
    }

    [Fact]
    [Trait("requirement", "CN3")]
    [Trait("requirement", "CN8")]
    public void A_discount_line_is_credited_with_its_own_sign_and_its_credit_is_positive()
    {
        var invoice = Issued(1m, (1m, 100m, 0m, 21m), (1m, -20m, 0m, 21m));

        // The goods without the discount would credit more than the rate has, the discount alone would raise it.
        Assert.Equal(CreditProblem.RateExceeded, CreditNoteCalculator.Calculate(invoice, [], [ByLine(invoice, 1, 1m)]).Problem);
        Assert.Equal(CreditProblem.RateExceeded, CreditNoteCalculator.Calculate(invoice, [], [ByLine(invoice, 2, 1m)]).Problem);
        var both = CreditNoteCalculator.Calculate(invoice, [], [ByLine(invoice, 1, 1m), ByLine(invoice, 2, 1m)]);
        Assert.Equal(CreditProblem.None, both.Problem);
        Assert.Equal([-100m, 20m], both.LineTotals);
        Assert.Equal((-80m, -96.8m), (both.Totals.TotalLines, both.Totals.GrandTotal));
    }

    [Fact]
    [Trait("requirement", "CN3")]
    public void Once_something_was_credited_or_the_lines_do_not_add_up_the_rest_is_one_line_per_rate()
    {
        var invoice = Issued(1m, (2m, 50m, 0m, 21m), (1m, null, 10m, 12m));
        var confirmed = new List<Invoice>();
        Assert.NotNull(Credit(invoice, confirmed, ByLine(invoice, 1, 1m)).Note);
        var rest = CreditNoteCalculator.Everything(invoice, confirmed);
        Assert.Equal([(12m, -10m), (21m, -50m)], rest.Select(static l => (l.TaxRatePercent, l.LineTotal)));
        Assert.All(rest, static l => Assert.True(l is { CorrectsLineId: null, ProductId: null, UnitPrice: null, Quantity: -1m }));

        // A loaded invoice whose stored row is not the sum of its lines.
        var loaded = Issued(1m, (1m, null, 100m, 21m));
        loaded.VatRows[0].Base = 100.01m;
        Assert.Equal([-100.01m], CreditNoteCalculator.Everything(loaded, []).Select(static l => l.LineTotal));
    }

    [Theory]
    [Trait("requirement", "CN3")]
    [Trait("requirement", "CN8")]
    [InlineData(2, 1, -1)]
    [InlineData(-2, -1, 1)]
    public void The_client_gives_the_quantity_with_the_lines_sign_and_the_opposite_is_stored(int invoiced, int given, int stored)
    {
        // A line that takes goods back sits beside one that sells more, so that the rate does not sum below zero.
        var invoice = Issued(1m, (invoiced, 10m, 0m, 21m), (1m, 100m, 0m, 21m));
        var line = ByLine(invoice, 1, given);
        Assert.Equal(stored, line.Quantity);
        var credit = invoiced > 0 ? CreditNoteCalculator.Calculate(invoice, [], [line]) : CreditNoteCalculator.Calculate(invoice, [], [line, ByLine(invoice, 2, 0.5m)]);
        Assert.Equal(CreditProblem.None, credit.Problem);
        Assert.Equal(stored * 10m, credit.LineTotals[0]);
        Assert.Equal(CreditProblem.LineExceeded, CreditNoteCalculator.Calculate(invoice, [], [ByLine(invoice, 1, -given), ByLine(invoice, 2, 0.5m)]).Problem);
    }

    [Fact]
    [Trait("requirement", "CN5")]
    public void A_negative_VAT_row_of_an_older_invoice_is_credited_with_the_signs_reversed()
    {
        // Issued before I3b: 100 at 21 % and -20 at 12 %, 98.60 in all.
        var invoice = Issued(2m, (1m, 100m, 0m, 21m), (2m, -10m, 0m, 12m));
        var confirmed = new List<Invoice>();
        Assert.Equal(98.6m, invoice.GrandTotal);

        // More of the negative row than it has, and a by-rate amount that would take what remains of it away from zero.
        Assert.Equal(CreditProblem.LineExceeded, Credit(invoice, confirmed, ByLine(invoice, 2, 3m)).Calculation.Problem);
        Assert.Equal(CreditProblem.RateExceeded, Credit(invoice, confirmed, ByRate(invoice, 12m, 1m)).Calculation.Problem);

        // The positive row alone would credit 121, more than the invoice charged.
        Assert.Equal(CreditProblem.TotalExceeded, Credit(invoice, confirmed, ByLine(invoice, 1, 1m)).Calculation.Problem);
        Assert.Empty(confirmed);

        var (part, note) = Credit(invoice, confirmed, ByLine(invoice, 1, 0.5m), ByLine(invoice, 2, 1m));
        Assert.NotNull(note);
        Assert.Equal([-50m, 10m], part.LineTotals);
        AssertWithinTheInvoice(invoice, confirmed, 0);

        var (rest, last) = Credit(invoice, confirmed, [.. CreditNoteCalculator.Everything(invoice, confirmed)]);
        Assert.NotNull(last);
        Assert.Equal([10m, -50m], rest.LineTotals);
        AssertNothingLeft(invoice, confirmed, 1);
    }
}

