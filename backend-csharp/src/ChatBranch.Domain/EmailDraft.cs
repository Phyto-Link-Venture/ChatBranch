namespace ChatBranch.Domain;

/// <summary>
/// An email written ahead of time that waits for a PERSON to approve it before it goes
/// out — the outbox's holding area.
///
/// Anyone with <c>chats.send</c> (or an API key / an MCP client / Ask ChatBranch acting
/// as them) may write, edit and delete drafts. Only a signed-in person in the dashboard
/// may approve them: approving puts each one on the outbound queue, which sends it with
/// the mailbox's pacing, quiet hours and daily cap, through the same opt-out and routing
/// rules as any other email. No API key, OAuth token or tool can approve or send a draft.
///
/// Every content change writes an <see cref="EmailDraftVersion"/>, so an edit can be
/// compared and reverted; a delete is soft (<see cref="DeletedAt"/>) and can be restored.
/// </summary>
public class EmailDraft : IEntityScoped
{
    public int Id { get; set; }

    /// <summary>The outlet / company the mail is sent for — where its conversation is
    /// opened. Null = organization-wide.</summary>
    public int? EntityId { get; set; }

    /// <summary>The mailbox to send from (an email <see cref="ChannelAccount"/>). Null =
    /// routing picks one of the outlet's mailboxes at send time.</summary>
    public int? AccountId { get; set; }

    public string ToAddress { get; set; } = "";
    public string ToName { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";

    /// <summary>A free-text group ("December launch"), so a batch can be filtered and
    /// approved together.</summary>
    public string Label { get; set; } = "";

    /// <summary>draft | queued | sent | failed (<see cref="EmailDraftStatus"/>).</summary>
    public string Status { get; set; } = EmailDraftStatus.Draft;

    /// <summary>Why the last attempt failed (empty otherwise).</summary>
    public string Error { get; set; } = "";

    /// <summary>The current version number (1 on creation, +1 per content change).</summary>
    public int Version { get; set; } = 1;

    public string CreatedBy { get; set; } = "";
    /// <summary>user | api | mcp | assistant — how it was written (the audit source).</summary>
    public string CreatedSource { get; set; } = "";
    public string UpdatedBy { get; set; } = "";

    public string ApprovedBy { get; set; } = "";
    public DateTime? ApprovedAt { get; set; }

    /// <summary>The outbound job that carries it once approved.</summary>
    public int? JobId { get; set; }
    /// <summary>The conversation the mail was (or will be) sent into.</summary>
    public int? ThreadId { get; set; }
    /// <summary>The message row the send produced.</summary>
    public int? MessageId { get; set; }
    public DateTime? SentAt { get; set; }

    public DateTime? DeletedAt { get; set; }
    public string DeletedBy { get; set; } = "";

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>One saved state of a draft's content — written on creation and on every edit
/// or revert, never changed afterwards.</summary>
public class EmailDraftVersion
{
    public int Id { get; set; }
    public int DraftId { get; set; }
    public int Version { get; set; }
    public string ToAddress { get; set; } = "";
    public string ToName { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public string Label { get; set; } = "";
    public int? AccountId { get; set; }
    public string EditedBy { get; set; } = "";
    /// <summary>created | edited | reverted to vN</summary>
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public static class EmailDraftStatus
{
    public const string Draft = "draft";
    public const string Queued = "queued";
    public const string Sent = "sent";
    public const string Failed = "failed";

    public static readonly string[] All = { Draft, Queued, Sent, Failed };

    /// <summary>A draft whose content may still change (and which may be approved).</summary>
    public static bool Editable(string status) => status is Draft or Failed;
}
