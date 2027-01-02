using System;
using Eolent.Kernel.Tenants;

namespace Eolent.Invoicing.Domain;

/// <summary>Where the stored PDF of a document came from.</summary>
public static class IssuedFileOrigins
{
    /// <summary>Made when the document was confirmed, or at its first download or send.</summary>
    public const string Issued = "issued";

    /// <summary>Made for a document that was issued before documents kept their own copy (PRD IS4).</summary>
    public const string CompletedLater = "completedLater";

    /// <summary>The old system's own file of a loaded document (PRD IS5).</summary>
    public const string OldSystem = "oldSystem";
}

/// <summary>The stored PDF of a confirmed invoice or credit note (PRD IS3): one per document, written once and never changed.</summary>
public sealed class IssuedFile : ITenantScoped
{
    /// <summary>The tenant of the document.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The invoice or credit note.</summary>
    public Guid DocumentId { get; init; }

    /// <summary>The file in the files module, of the owner type <c>Invoicing.IssuedFile</c>.</summary>
    public Guid FileId { get; init; }

    /// <summary>The SHA-256 of the content.</summary>
#pragma warning disable CA1819 // The column is bytes.
    public byte[] Sha256 { get; init; } = [];
#pragma warning restore CA1819

    /// <summary>One of <see cref="IssuedFileOrigins"/>.</summary>
    public string Origin { get; init; } = IssuedFileOrigins.Issued;

    /// <summary>When it was stored.</summary>
    public DateTimeOffset CreatedAt { get; init; }
}
