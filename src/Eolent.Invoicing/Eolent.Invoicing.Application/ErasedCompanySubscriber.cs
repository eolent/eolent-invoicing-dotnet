using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.Invoicing.Application;

/// <summary>
/// Reacts to <c>parties.company.erased</c> (PRD C1): the invoicing e-mail of the company is removed, its group stays. Issued invoices keep their snapshot (ADR 0009). Delivery is at least once and a repeat changes
/// nothing.
/// </summary>
public sealed class ErasedCompanySubscriber(ICatalogStore catalog, IUnitOfWork unit, TimeProvider time) : IEventSubscriber
{
    /// <inheritdoc />
    public IReadOnlyCollection<string> EventTypes { get; } = ["parties.company.erased"];

    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var id = envelope.Data.GetProperty("id").GetGuid();
        var settings = await catalog.GetSettingsAsync(id, cancellationToken).ConfigureAwait(false);
        if (settings?.InvoicingEmail is null)
        {
            return;
        }

        settings.InvoicingEmail = null;
        settings.UpdatedAt = time.GetUtcNow();
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
