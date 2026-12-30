using System;
using System.Collections.Generic;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Tenants;

namespace Eolent.Invoicing.Domain;

/// <summary>The status of a send (PRD PD4).</summary>
public static class SendStatuses
{
    /// <summary>The message waits to be delivered.</summary>
    public const string Queued = "queued";

    /// <summary>The relay accepted the message, which is not proof of delivery.</summary>
    public const string Sent = "sent";

    /// <summary>The message was not accepted; see the reason.</summary>
    public const string Failed = "failed";
}

/// <summary>The trace of one sending of an invoice or credit note by e-mail (PRD PD4). The message text and the file are not kept.</summary>
public sealed class InvoiceSend : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The invoice or credit note that was sent.</summary>
    public Guid InvoiceId { get; set; }

    /// <summary>The addresses, each between two line breaks so that one can be searched exactly; null once removed (PRD PD5). A sensitive property: the audit log holds no value of it.</summary>
    [AuditIgnore]
    public string? Recipients { get; set; }

    /// <summary>The address replies go to; null when the seller has none. A sensitive property.</summary>
    [AuditIgnore]
    public string? ReplyTo { get; set; }

    /// <summary>The SHA-256 of the attached file.</summary>
    public byte[] PdfSha256 { get; set; } = [];

    /// <summary>See <see cref="SendStatuses"/>.</summary>
    public string Status { get; set; } = SendStatuses.Queued;

    /// <summary>The reason code of the mail module for a failed send.</summary>
    public string? FailureReason { get; set; }

    /// <summary>Who sent it.</summary>
    public Guid SentBy { get; set; }

    /// <summary>When.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The stored form of a list of addresses.</summary>
    public static string Join(IEnumerable<string> addresses) => "\n" + string.Join('\n', addresses) + "\n";

    /// <summary>The addresses of the stored form; null when they were removed.</summary>
    public IReadOnlyList<string>? RecipientList() => Recipients?.Split('\n', StringSplitOptions.RemoveEmptyEntries);
}
