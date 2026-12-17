namespace ChatBranch.Domain;

/// <summary>
/// A message written ahead of time — on any channel ChatBranch sends on (email,
/// WhatsApp, SMS, Messenger, Instagram, Telegram, LINE, Viber, WeChat, Zalo, TikTok,
/// Douyin, website chat) — that waits for a PERSON to approve it before it goes out:
/// the outbox's holding area. (Its tables keep their first name, <c>crm_emaildraft</c>:
/// it began as email drafts, and every existing row is an email draft.)
///
/// Anyone with <c>chats.send</c> (or an API key / an MCP client / Ask ChatBranch acting
/// as them) may write, edit and delete drafts. Only a signed-in person in the dashboard
/// may approve them: approving puts each one on the outbound queue, which sends it with
/// the account's pacing, quiet hours and daily cap, through the same opt-out, routing,
/// cold-text and reply-window rules as any other queued message on that channel. No API key, OAuth token or tool can approve or send a draft.
///
/// Every content change writes an <see cref="MessageDraftVersion"/>, so an edit can be
/// compared and reverted; a delete is soft (<see cref="DeletedAt"/>) and can be restored.
/// </summary>
public class MessageDraft : IEntityScoped
{
    public int Id { get; set; }

    /// <summary>The outlet / company the mail is sent for — where its conversation is
    /// opened. Null = organization-wide.</summary>
    public int? EntityId { get; set; }

    /// <summary>The channel it goes out on (<see cref="Channels"/>). Every draft written
    /// before drafts covered other channels is <c>email</c>.</summary>
    public string Channel { get; set; } = Channels.Email;

    /// <summary>The account to send from (a <see cref="ChannelAccount"/> of
    /// <see cref="Channel"/>: a mailbox, a number, a page, a bot). Null = routing picks one
    /// of the outlet's accounts at send time.</summary>
    public int? AccountId { get; set; }

    /// <summary>Who it goes to on <see cref="Channel"/>: an email address, a phone
    /// number's digits (WhatsApp, SMS), or the channel's chat id — the conversation's key.</summary>
    public string ToAddress { get; set; } = "";
    public string ToName { get; set; } = "";
    /// <summary>Email only (empty on every other channel).</summary>
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";

    /// <summary>WhatsApp only: an approved template to send when the 24-hour window is
    /// shut — JSON <c>{"name","language","variables":[...]}</c>, or empty for none.</summary>
    public string Template { get; set; } = "";

    /// <summary>A free-text group ("December launch"), so a batch can be filtered and
    /// approved together.</summary>
    public string Label { get; set; } = "";

    /// <summary>draft | queued | sent | failed (<see cref="MessageDraftStatus"/>).</summary>
    public string Status { get; set; } = MessageDraftStatus.Draft;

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
    /// <summary>The conversation the message was (or will be) sent into — set when the
    /// draft was written for an existing conversation, else when it is approved.</summary>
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
public class MessageDraftVersion
{
    public int Id { get; set; }
    public int DraftId { get; set; }
    public int Version { get; set; }
    public string Channel { get; set; } = Channels.Email;
    public string ToAddress { get; set; } = "";
    public string ToName { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public string Template { get; set; } = "";
    public string Label { get; set; } = "";
    public int? AccountId { get; set; }
    public string EditedBy { get; set; } = "";
    /// <summary>created | edited | reverted to vN</summary>
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public static class MessageDraftStatus
{
    public const string Draft = "draft";
    public const string Queued = "queued";
    public const string Sent = "sent";
    public const string Failed = "failed";

    public static readonly string[] All = { Draft, Queued, Sent, Failed };

    /// <summary>A draft whose content may still change (and which may be approved).</summary>
    public static bool Editable(string status) => status is Draft or Failed;
}
