namespace ChatBranch.Api.Tools;

public static partial class ToolCatalog
{
    /// <summary>
    /// Email drafts (EmailDraftEndpoints): an AI or an app may WRITE, edit, delete and
    /// stop drafts — never approve or send them. Approving is
    /// <c>POST /api/email-drafts/approve</c>, which is a person's click in the dashboard
    /// and is listed in <see cref="McpExclusions"/>.
    /// </summary>
    private static IEnumerable<IChatBranchTool> EmailDrafts()
    {
        const string g = "email_drafts";
        var view = C("chats.view", "chats.send");
        var write = C("chats.send");
        var open = (Func<System.Text.Json.JsonElement, System.Text.Json.JsonElement, ToolLink?>)((_, _) =>
            Page("Open Email drafts", "/email-drafts"));

        yield return T(g, "email_drafts_list", "List email drafts",
            "Emails written ahead of time that wait for a person to approve them, newest first, with counts per "
            + "status (draft, queued, sent, failed), the labels in use and the mailboxes the caller may send from. "
            + "Nothing here sends anything.",
            "GET", "/api/email-drafts", view, new[]
            {
                A.Str("status", "Only this status.", oneOf: new[] { "draft", "queued", "sent", "failed" }),
                A.Str("label", "Only drafts with this label (a batch name)."),
                A.Int("account_id", "Only drafts that send from this mailbox."),
                A.Str("q", "Match the address, the name or the subject."),
                A.Bool("deleted", "List deleted drafts instead (they can be restored)."),
                A.Entity(),
                A.Limit(100, 500),
                A.Int("offset", "Skip this many (paging).", min: 0),
            }, link: open);

        yield return T(g, "email_drafts_get", "Read one email draft with its history",
            "The draft's full text and every saved version (who changed it, when, and what it said).",
            "GET", "/api/email-drafts/{id:int}", view, new[] { A.Id("draft") }, link: open);

        yield return T(g, "email_drafts_create", "Save email drafts (never sends)",
            "Save one or many emails as DRAFTS for a person to review and approve in the dashboard. This never "
            + "sends: there is no tool that sends or approves a draft — a signed-in person does that on the Email "
            + "drafts page. Each draft: {to, to_name?, subject, body, label?, entity?, account_id?}. One address per "
            + "draft. label groups a batch (\"December launch\") so it can be approved together. account_id picks "
            + "the mailbox (email_drafts_list shows them); omit it to let routing choose at send time. Up to 200 per call.",
            "POST", "/api/email-drafts", write, new[]
            {
                A.Arr("drafts", "[{to, to_name?, subject, body, label?, entity?, account_id?}] — or give one "
                    + "draft's fields at the top level instead."),
                A.Str("to", "One email address (single-draft form)."),
                A.Str("to_name", "The recipient's name."),
                A.Str("subject", "Subject line."),
                A.Str("body", "The email's text (plain text)."),
                A.Str("label", "A batch name applied to every draft that names none."),
                A.Int("account_id", "The mailbox to send from."),
                A.Str("entity", "Outlet / company slug the mail is sent for. Default: the mailbox's, else yours."),
            }, link: open);

        yield return T(g, "email_drafts_update", "Edit an email draft",
            "Change a draft (or a failed one) — only the fields given. Each change is saved as a new version, so "
            + "it can be reverted. A queued or sent draft can't be changed.",
            "PATCH", "/api/email-drafts/{id:int}", write, new[]
            {
                A.Id("draft"),
                A.Str("to", "One email address."),
                A.Str("to_name", "The recipient's name."),
                A.Str("subject", "Subject line."),
                A.Str("body", "The email's text."),
                A.Str("label", "Batch name."),
                A.Int("account_id", "The mailbox to send from."),
                A.Str("entity", "Outlet / company slug."),
            }, idempotent: true, link: open);

        yield return T(g, "email_drafts_revert", "Revert an email draft to an earlier version",
            "Bring back what an earlier version said. The revert is saved as a NEW version; nothing is lost.",
            "POST", "/api/email-drafts/{id:int}/revert", write, new[]
            {
                A.Id("draft"),
                A.Int("version", "The version to go back to (email_drafts_get lists them).", req: true, min: 1),
            }, link: open);

        yield return T(g, "email_drafts_delete", "Delete an email draft",
            "Move a draft to the deleted list (it can be restored with email_drafts_restore). A queued one must be "
            + "stopped first.",
            "DELETE", "/api/email-drafts/{id:int}", write, new[] { A.Id("draft") }, destructive: true, link: open);

        yield return T(g, "email_drafts_restore", "Restore a deleted email draft",
            "Undo a delete: the draft comes back to the list exactly as it was when deleted.",
            "POST", "/api/email-drafts/{id:int}/restore", write, new[] { A.Id("draft") }, link: open);

        yield return T(g, "email_drafts_stop_sending", "Stop an approved email before it goes out",
            "Take an approved draft that is still waiting in the send queue back to a draft. Too late once it is "
            + "on its way.",
            "POST", "/api/email-drafts/{id:int}/unqueue", write, new[] { A.Id("draft") }, link: open);
    }
}
