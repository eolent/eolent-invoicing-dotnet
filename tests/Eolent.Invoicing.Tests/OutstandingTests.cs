using System;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Tests;

/// <summary>The outstanding amount and what follows from it (PRD L2, L3), over many amounts.</summary>
public sealed class OutstandingTests
{
    private static readonly DateOnly Due = new(2026, 11, 15);

    [Fact]
    [Trait("requirement", "L2")]
    [Trait("requirement", "L3")]
    public void The_outstanding_amount_is_total_plus_credited_less_paid_and_never_below_zero()
    {
        var random = new Random(20261229);
        for (var i = 0; i < 20000; i++)
        {
            var total = random.Next(0, 10_000_000) / 100m;
            var credited = -(i % 3 == 0 ? total : random.Next(0, (int)(total * 100) + 1) / 100m);
            var paid = i % 4 == 0 ? total + credited : random.Next(0, 12_000_000) / 100m;
            var state = (i % 4) switch { 0 => PaymentStates.Paid, 1 => PaymentStates.Unpaid, 2 => PaymentStates.PartlyPaid, _ => null };
            var invoice = new Invoice { Status = InvoiceStatuses.Confirmed, DueDate = Due, GrandTotal = total, CreditedTotal = credited, PaymentState = state, PaidAmount = state is null ? null : paid };

            if (state is null)
            {
                Assert.Null(invoice.Outstanding);
                Assert.False(invoice.IsUnpaid);
                continue;
            }

            var expected = Math.Max(0m, total + credited - paid);
            Assert.Equal(expected, invoice.Outstanding);
            Assert.Equal(expected > 0m && state != PaymentStates.Paid, invoice.IsUnpaid);
            Assert.False(invoice.IsOverdue(Due));
            Assert.Equal(invoice.IsUnpaid, invoice.IsOverdue(Due.AddDays(1)));
        }
    }
}
