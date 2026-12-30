using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Contracts;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.Application;

/// <summary>
/// The stored PDF of a confirmed document (PRD IS3, hub ADR 0057). It works where the application has a PDF renderer, which requires the files module; without a renderer nothing is stored.
/// Its work is in a scope of its own, so that storing a file that fails leaves nothing behind in the caller's.
/// </summary>
public sealed class IssuedFiles(IServiceProvider services, IServiceScopeFactory scopes, TimeProvider time)
{
    /// <summary>The owner type of the stored files: no operation serves or removes a file by it.</summary>
    public const string OwnerType = "Invoicing.IssuedFile";

    /// <summary>The owner type of the files of a document as a record, which a load adds the old system's files to.</summary>
    private const string RecordOwnerType = "Invoicing.Invoice";

    /// <summary>Whether this application stores the files: it makes PDFs and has the files module.</summary>
    public bool Active => services.GetService<IInvoicePdfRenderer>() is not null && services.GetService<IRecordFiles>() is not null;

    /// <summary>
    /// The content of the stored file of <paramref name="document"/>; one that is not stored yet is stored first: the old system's own file of a loaded document where there is exactly one, else what
    /// <paramref name="render"/> makes. <paramref name="name"/> is the download file name of the document.
    /// </summary>
    public async Task<byte[]> ContentAsync(Invoice document, Func<byte[]> render, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(render);
        if (!Active)
        {
            return render();
        }

        if (await StoredAsync(document.Id, cancellationToken).ConfigureAwait(false) is { } stored)
        {
            return stored;
        }

        try
        {
            return await KeepAsync(document, render, name, cancellationToken).ConfigureAwait(false);
        }
        // A refusal of the renderer or of the files module goes to the caller as it is.
        catch (Exception e) when (e is not OperationCanceledException and not EolentException)
        {
            // Another request may have stored it first: then that file is the one.
            return await StoredAsync(document.Id, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("The PDF of the document could not be stored.", e);
        }
    }

    private async Task<byte[]?> StoredAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            if (await scope.ServiceProvider.GetRequiredService<IIssuedFileStore>().FindAsync(documentId, cancellationToken).ConfigureAwait(false) is not { } row)
            {
                return null;
            }

            var files = scope.ServiceProvider.GetRequiredService<IRecordFiles>();
            return await ReadAsync(files, new FileOwner(OwnerType, documentId), row.FileId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The stored PDF of document {documentId} is not in the files module.");
        }
    }

    private async Task<byte[]> KeepAsync(Invoice document, Func<byte[]> render, string name, CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var files = scope.ServiceProvider.GetRequiredService<IRecordFiles>();
            var old = document.SnapshotSource == SnapshotSources.Migration ? await OldSystemAsync(files, document, name, cancellationToken).ConfigureAwait(false) : null;
            var content = old ?? render();
            var origin = old is not null ? IssuedFileOrigins.OldSystem
                : DocumentCopies.Read(document.Snapshot!).CompletedLater ? IssuedFileOrigins.CompletedLater : IssuedFileOrigins.Issued;
            using var stream = new MemoryStream(content, writable: false);
            var file = await files.AddAsync(new FileOwner(OwnerType, document.Id), new FileUpload(name, stream), cancellationToken).ConfigureAwait(false);
            scope.ServiceProvider.GetRequiredService<IIssuedFileStore>().Add(new IssuedFile { DocumentId = document.Id, FileId = file.Id, Sha256 = SHA256.HashData(content), Origin = origin, CreatedAt = time.GetUtcNow() });
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
            return content;
        }
    }

    // The only PDF among the files of the record, or the one named after the document number (PRD IS5).
    private static async Task<byte[]?> OldSystemAsync(IRecordFiles files, Invoice document, string name, CancellationToken cancellationToken)
    {
        var owner = new FileOwner(RecordOwnerType, document.Id);
        var pdfs = (await files.ListAsync(owner, new FilePage(Limit: 100), cancellationToken).ConfigureAwait(false)).Where(static f => f.ContentType == "application/pdf").ToList();
        var named = pdfs.Where(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        var chosen = named.Count == 1 ? named[0] : pdfs.Count == 1 ? pdfs[0] : null;
        return chosen is null ? null : await ReadAsync(files, owner, chosen.Id, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]?> ReadAsync(IRecordFiles files, FileOwner owner, Guid fileId, CancellationToken cancellationToken)
    {
        var opened = await files.OpenAsync(owner, fileId, cancellationToken).ConfigureAwait(false);
        if (opened is null)
        {
            return null;
        }

        await using (opened.ConfigureAwait(false))
        {
            using var content = new MemoryStream();
            await opened.Content.CopyToAsync(content, cancellationToken).ConfigureAwait(false);
            return content.ToArray();
        }
    }
}
