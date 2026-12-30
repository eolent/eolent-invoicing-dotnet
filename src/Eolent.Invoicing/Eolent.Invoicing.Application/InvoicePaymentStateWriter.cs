using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.Invoicing.Application;

/// <summary>Whether the host lets another module set the payment state (PRD K3).</summary>
/// <param name="Allowed">Granted by the host.</param>
public sealed record PaymentStateGrant(bool Allowed);

/// <summary>What the payment state event carries.</summary>
/// <param name="InvoiceId">The invoice.</param>
/// <param name="PaymentState">The state.</param>
/// <param name="PaidAmount">The sum paid.</param>
/// <param name="PaymentStateVersion">The version of the state.</param>
public sealed record PaymentStateChangedData(Guid InvoiceId, string PaymentState, decimal PaidAmount, long PaymentStateVersion);

/// <summary>The write of the payment state (PRD I15, K3).</summary>
public sealed class InvoicePaymentStateWriter : IInvoicePaymentState
{
    /// <summary>The event type.</summary>
    public const string Changed = "invoicing.invoice.payment-state-changed";

    private readonly IInvoiceStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IOutbox _outbox;
    private readonly TimeProvider _time;
    private readonly PaymentStateGrant _grant;

    /// <summary>Creates the writer.</summary>
    public InvoicePaymentStateWriter(IInvoiceStore store, IUnitOfWork unit, IOutbox outbox, TimeProvider time, PaymentStateGrant grant)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(grant);
        _store = store;
        _unit = unit;
        _outbox = outbox;
        _time = time;
        _grant = grant;
    }

    /// <inheritdoc />
    public async Task<bool> UpdateAsync(Guid invoiceId, string state, decimal paidAmount, long version, CancellationToken cancellationToken)
    {
        if (!_grant.Allowed)
        {
            throw new InvalidOperationException("The host has not granted the payment state write: add InvoicingModule with AcceptsPaymentState = true.");
        }

        if (state is not (InvoicePaymentStates.Unpaid or InvoicePaymentStates.PartlyPaid or InvoicePaymentStates.Paid))
        {
            throw new ArgumentException("Not a payment state.", nameof(state));
        }

        if (decimal.Round(paidAmount, 2) != paidAmount)
        {
            throw new ArgumentException("An amount has at most two decimals.", nameof(paidAmount));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(paidAmount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(paidAmount, AmountLimits.Amount);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        var invoice = await _store.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        if (invoice is null || invoice.IsDraft)
        {
            throw EolentException.NotFound();
        }

        // The save is conditional on the invoice's row version (IVersioned), so of two calls that read the same row only one commits: the other gets a concurrency conflict, and its retry sees the newer version.
        if (invoice.PaymentStateVersion is { } stored && version <= stored)
        {
            return false;
        }

        var now = _time.GetUtcNow();
        invoice.PaymentState = state;
        invoice.PaidAmount = paidAmount;
        invoice.PaymentStateVersion = version;
        invoice.PaymentStateAsOf = now;
        invoice.UpdatedAt = now;
        _outbox.Publish(Changed, new PaymentStateChangedData(invoice.Id, state, paidAmount, version), invoice.Id.ToString());
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}
