using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Tests;

/// <summary>What is due of an invoice in instalments (PRD IP3, IP4) over many schedules, credits and payments, against a second way of counting it.</summary>
public sealed class InstalmentTests
{
    private static readonly DateOnly Issue = new(2026, 11, 1);

    [Fact]
    [Trait("requirement", "IP3")]
    [Trait("requirement", "IP4")]
    [Trait("requirement", "L3")]
    public void Credit_takes_from_the_latest_instalments_and_payment_covers_the_earliest()
    {
        for (var seed = 0; seed < 5000; seed++)
        {
            var random = new Random(seed);
            var invoice = new Invoice { Status = InvoiceStatuses.Confirmed };
            var day = Issue;
            foreach (var _ in Enumerable.Range(0, random.Next(2, 13)))
            {
                day = day.AddDays(random.Next(1, 40));
                invoice.Instalments.Add(new InvoiceInstalment { DueDate = day, Amount = random.Next(1, 100000) / 100m });
            }

            var total = invoice.Instalments.Sum(static i => i.Amount);
            var credited = seed % 7 == 0 ? total : random.Next(0, 3) == 0 ? random.Next(0, (int)(total * 100m)) / 100m : 0m;
            var paid = random.Next(0, 4) switch { 0 => 0m, 1 => total - credited, _ => random.Next(0, (int)(total * 100m) + 100) / 100m };
            (invoice.GrandTotal, invoice.CreditedTotal, invoice.DueDate) = (total, -credited, day);
            (invoice.PaidAmount, invoice.PaymentState) = (paid, paid == 0m ? PaymentStates.Unpaid : PaymentStates.PartlyPaid);

            // The second way: what each instalment still asks for after the credit, from the last one back, and the payment, from the first one on.
            var open = invoice.Instalments.Select(static i => i.Amount).ToArray();
            var credit = credited;
            for (var i = open.Length - 1; i >= 0; i--)
            {
                var take = Math.Min(open[i], credit);
                (open[i], credit) = (open[i] - take, credit - take);
            }

            var money = paid;
            for (var i = 0; i < open.Length; i++)
            {
                var take = Math.Min(open[i], money);
                (open[i], money) = (open[i] - take, money - take);
            }

            var dates = invoice.Instalments.Select(static i => i.DueDate).ToList();
            foreach (var asked in dates.SelectMany(static d => new[] { d.AddDays(-1), d, d.AddDays(1) }).Append(Issue))
            {
                var due = open.Where((_, i) => dates[i] < asked).Sum();
                var next = dates.Where((d, i) => d >= asked && open[i] > 0m).Select(static d => (DateOnly?)d).FirstOrDefault();
                Assert.True(invoice.AmountDue(asked) == due, $"seed {seed}: due {invoice.AmountDue(asked)} instead of {due} on {asked}");
                Assert.True(invoice.NextDueDate(asked) == next, $"seed {seed}: next {invoice.NextDueDate(asked)} instead of {next} after {asked}");
                Assert.Equal(invoice.IsUnpaid && due > 0m, invoice.IsOverdue(asked));
                Assert.True(due <= invoice.Outstanding);
            }

            // Everything dated before a day after the last is what is outstanding.
            Assert.Equal(invoice.Outstanding, invoice.AmountDue(day.AddDays(1)));
        }
    }

    [Fact]
    [Trait("requirement", "IP4")]
    public void Without_a_payment_state_nothing_is_known_to_be_due()
    {
        var invoice = new Invoice { Status = InvoiceStatuses.Confirmed, GrandTotal = 10m };
        invoice.Instalments.AddRange(new List<InvoiceInstalment> { new() { DueDate = Issue, Amount = 5m }, new() { DueDate = Issue.AddDays(1), Amount = 5m } });

        Assert.Null(invoice.AmountDue(Issue.AddDays(5)));
        Assert.Null(invoice.NextDueDate(Issue));
        Assert.False(invoice.IsOverdue(Issue.AddDays(5)));
    }
}
