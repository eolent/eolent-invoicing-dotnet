using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.Logging;

namespace Eolent.Invoicing.Application;

/// <summary>What one call of the upgrade did.</summary>
/// <param name="Completed">How many documents it completed.</param>
/// <param name="Remaining">How many still lack their copy or their stored file.</param>
public sealed record CompletedDocuments(int Completed, int Remaining);

/// <summary>Completes documents issued before documents kept their own copy (PRD IS4): it adds only what a copy lacks and never changes a value it holds. A second run changes nothing.</summary>
public sealed partial class IssuedDocumentService(
    IIssuedFileStore store, ISellerStore sellers, DocumentCopies copies, IssuedFiles files, IUnitOfWork unit, ILogger<IssuedDocumentService> logger)
{
    /// <summary>The most documents one call completes.</summary>
    public const int Batch = 100;

    /// <summary>Completes a batch. <paramref name="render"/> makes the PDF of a document and <paramref name="name"/> names its file, where the application stores files.</summary>
    public async Task<CompletedDocuments> CompleteAsync(Func<Invoice, byte[]> render, Func<Invoice, string> name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(render);
        ArgumentNullException.ThrowIfNull(name);
        var completed = 0;
        foreach (var document in await store.ListWithoutCopyAsync(Batch, cancellationToken).ConfigureAwait(false))
        {
            var corrected = document.CorrectsInvoiceId is { } invoice ? await store.GetDocumentAsync(invoice, cancellationToken).ConfigureAwait(false) : null;
            var seller = await sellers.GetAsync(document.SellerId, cancellationToken).ConfigureAwait(false);
            var copy = await copies.CompleteAsync(document, DocumentCopies.Read(document.Snapshot!), corrected, seller?.AccountingCurrency, cancellationToken).ConfigureAwait(false);
            document.Snapshot = DocumentCopies.Write(copy with { CompletedLater = true });
            document.AccountingCurrency ??= copy.AccountingCurrency;
            completed++;
        }

        if (completed > 0)
        {
            await unit.CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (files.Active)
        {
            foreach (var id in await store.ListWithoutFileAsync(Batch, cancellationToken).ConfigureAwait(false))
            {
                var document = await store.GetDocumentAsync(id, cancellationToken).ConfigureAwait(false);
                try
                {
                    await files.ContentAsync(document!, () => render(document!), name(document!), cancellationToken).ConfigureAwait(false);
                    completed++;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // It stays in what remains; the next document is tried.
                    NotStored(e, id);
                }
            }
        }

        return new CompletedDocuments(completed, await store.CountRemainingAsync(files.Active, cancellationToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The PDF of document {DocumentId} was not stored.")]
    private partial void NotStored(Exception exception, Guid documentId);
}
