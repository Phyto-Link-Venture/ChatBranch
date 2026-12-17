namespace ChatBranch.Api.Tools;

public static partial class ToolCatalog
{
    /// <summary>
    /// Message drafts (MessageDraftEndpoints), on every channel: an AI or an app may WRITE,
    /// edit, delete and stop drafts — never approve or send them. Approving is
    /// <c>POST /api/message-drafts/approve</c>, which is a person's click in the dashboard
    /// and is listed in <see cref="McpExclusions"/>.
    /// </summary>
    private static IEnumerable<IChatBranchTool> MessageDrafts()
    {
        const string g = "message_drafts";
        var view = C("chats.view", "chats.send");
        var write = C("chats.send");
        var open = (Func<System.Text.Json.JsonElement, System.Text.Json.JsonElement, ToolLink?>)((_, _) =>
            Page("Open Message drafts", "/message-drafts"));
        var channels = Endpoints.MessageDraftEndpoints.DraftChannels;

        yield return T(g, "message_drafts_list", "List message drafts",
            "Messages written ahead of time, on any channel (email, WhatsApp, SMS, Messenger, Instagram, Telegram, "
            + "LINE, Viber, WeChat, Zalo, TikTok, Douyin, website chat), that wait for a person to approve them — "
            + "newest first, with counts per status (draft, queued, sent, failed), the labels in use and the "
            + "accounts the caller may send from. Nothing here sends anything.",
            "GET", "/api/message-drafts", view, new[]
            {
                A.Str("status", "Only this status.", oneOf: new[] { "draft", "queued", "sent", "failed" }),
                A.Str("channel", "Only drafts on this channel.", oneOf: channels),
                A.Str("label", "Only drafts with this label (a batch name)."),
                A.Int("account_id", "Only drafts that send from this account."),
                A.Str("q", "Match the recipient, the name, the subject or the text."),
                A.Bool("deleted", "List deleted drafts instead (they can be restored)."),
                A.Entity(),
                A.Limit(100, 500),
                A.Int("offset", "Skip this many (paging).", min: 0),
            }, link: open);

        yield return T(g, "message_drafts_get", "Read one message draft with its history",
            "The draft's full text and every saved version (who changed it, when, and what it said).",
            "GET", "/api/message-drafts/{id:int}", view, new[] { A.Id("draft") }, link: open);

        yield return T(g, "message_drafts_create", "Save message drafts (never sends)",
            "Save one or many messages as DRAFTS for a person to review and approve in the dashboard, on any "
            + "channel. This never sends: there is no tool that sends or approves a draft — a signed-in person "
            + "does that on the Message drafts page, where each channel's own rules apply (opt-outs, WhatsApp's "
            + "24-hour window and cold-text guard, the Messenger / Instagram reply windows). Each draft: {channel "
            + "(default email), to | contact_id | thread_id, to_name?, subject (email only, required there), body, "
            + "template? (WhatsApp only: {name, language, variables[]}, sent when the 24-hour window is shut), "
            + "label?, entity?, account_id?}. to is the address on the channel: an email address, a phone number "
            + "with country code (WhatsApp, SMS) or the channel's chat id; contact_id uses that contact's address; "
            + "thread_id writes into an existing conversation (the only way to reach website chat). label groups a "
            + "batch so it can be approved together; channel, label, entity and account_id may also be given once "
            + "for the whole batch. Up to 200 per call.",
            "POST", "/api/message-drafts", write, new[]
            {
                A.Arr("drafts", "[{channel?, to | contact_id | thread_id, to_name?, subject?, body, template?, "
                    + "label?, entity?, account_id?}] — or give one draft's fields at the top level instead."),
                A.Str("channel", "The channel (default email); for the batch when drafts name none.", oneOf: channels),
                A.Str("to", "The recipient's address on the channel (single-draft form)."),
                A.Int("contact_id", "Send to this contact's address on the channel."),
                A.Int("thread_id", "Write into this existing conversation (its channel is used)."),
                A.Str("to_name", "The recipient's name."),
                A.Str("subject", "Subject line (email only)."),
                A.Str("body", "The message text (plain text)."),
                A.Obj("template", "WhatsApp only: {name, language, variables: [...]} — an approved template sent "
                    + "when the 24-hour window is shut (or as the whole message when there is no body)."),
                A.Str("label", "A batch name applied to every draft that names none."),
                A.Int("account_id", "The account to send from (message_drafts_list shows them)."),
                A.Str("entity", "Outlet / company slug the message is sent for. Default: the conversation's, the account's, else yours."),
            }, link: open);

        yield return T(g, "message_drafts_update", "Edit a message draft",
            "Change a draft (or a failed one) — only the fields given. Each change is saved as a new version, so "
            + "it can be reverted. A queued or sent draft can't be changed.",
            "PATCH", "/api/message-drafts/{id:int}", write, new[]
            {
                A.Id("draft"),
                A.Str("channel", "Move it to another channel (give the new recipient too).", oneOf: channels),
                A.Str("to", "The recipient's address on the channel."),
                A.Int("contact_id", "Send to this contact's address on the channel."),
                A.Int("thread_id", "Write into this existing conversation."),
                A.Str("to_name", "The recipient's name."),
                A.Str("subject", "Subject line (email only)."),
                A.Str("body", "The message text."),
                A.Obj("template", "WhatsApp only: {name, language, variables: [...]}; null removes it."),
                A.Str("label", "Batch name."),
                A.Int("account_id", "The account to send from."),
                A.Str("entity", "Outlet / company slug."),
            }, idempotent: true, link: open);

        yield return T(g, "message_drafts_revert", "Revert a message draft to an earlier version",
            "Bring back what an earlier version said. The revert is saved as a NEW version; nothing is lost.",
            "POST", "/api/message-drafts/{id:int}/revert", write, new[]
            {
                A.Id("draft"),
                A.Int("version", "The version to go back to (message_drafts_get lists them).", req: true, min: 1),
            }, link: open);

        yield return T(g, "message_drafts_delete", "Delete a message draft",
            "Move a draft to the deleted list (it can be restored with message_drafts_restore). A queued one must be "
            + "stopped first.",
            "DELETE", "/api/message-drafts/{id:int}", write, new[] { A.Id("draft") }, destructive: true, link: open);

        yield return T(g, "message_drafts_restore", "Restore a deleted message draft",
            "Undo a delete: the draft comes back to the list exactly as it was when deleted.",
            "POST", "/api/message-drafts/{id:int}/restore", write, new[] { A.Id("draft") }, link: open);

        yield return T(g, "message_drafts_stop_sending", "Stop an approved message before it goes out",
            "Take an approved draft that is still waiting in the send queue back to a draft. Too late once it is "
            + "on its way.",
            "POST", "/api/message-drafts/{id:int}/unqueue", write, new[] { A.Id("draft") }, link: open);
    }
}
