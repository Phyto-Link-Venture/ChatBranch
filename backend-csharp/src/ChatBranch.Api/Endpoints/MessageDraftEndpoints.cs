using System.Security.Claims;
using System.Text.Json;
using ChatBranch.Api.Auth;
using ChatBranch.Data;
using ChatBranch.Data.Audit;
using ChatBranch.Data.Channels;
using ChatBranch.Data.Stores;
using ChatBranch.Domain;
using ChatBranch.Data.Ai;
using Microsoft.EntityFrameworkCore;
using Thread = ChatBranch.Domain.Thread;

namespace ChatBranch.Api.Endpoints;

/// <summary>
/// Message drafts — messages written ahead of time, on ANY channel ChatBranch sends on,
/// that wait for a PERSON to approve them. (They began as email drafts; every draft
/// written before 1.12.0 is an email one, kept as it was.)
///
/// <code>
/// GET    /api/message-drafts                 the list (+ counts, labels, accounts)     chats.view | chats.send
/// GET    /api/message-drafts/{id}            one draft with its version history       chats.view | chats.send
/// POST   /api/message-drafts                 write one or many (never sends)          chats.send
/// PATCH  /api/message-drafts/{id}            edit (a new version)                     chats.send
/// DELETE /api/message-drafts/{id}            soft delete                              chats.send
/// POST   /api/message-drafts/{id}/restore    undo a delete                            chats.send
/// POST   /api/message-drafts/{id}/revert     back to an earlier version (a new one)   chats.send
/// POST   /api/message-drafts/{id}/unqueue    stop an approved one that hasn't gone    chats.send
/// POST   /api/message-drafts/approve         approve and send — A PERSON ONLY         chats.send + a session
/// </code>
///
/// A draft names its channel and who it goes to: an address on that channel (an email
/// address, a phone number, a chat id), a contact (whose address on that channel is
/// used), or an existing conversation (<c>thread_id</c> — the only way to draft into
/// website chat, whose visitors have no address).
///
/// The split is the point of the feature: an app, an MCP client or Ask ChatBranch may
/// WRITE drafts, but only someone signed in to the dashboard may approve them. Approve
/// refuses API keys and OAuth tokens (403 <c>session_only</c>) and is listed in
/// <c>McpExclusions</c>, so no tool can reach it.
///
/// Approving does not send inline: each draft becomes an outbound job, which the queue
/// sends with the account's pacing gap, quiet hours and daily cap. The channel's own
/// rules are checked when it is approved — so each draft gets its answer at once — AND
/// again when it goes out: opt-outs, routing, WhatsApp's 24-hour window (a draft that
/// carries a template sends the template when the window is shut), the cold-text guard,
/// and the reply windows of Messenger, Instagram, WeChat, TikTok, Douyin and Zalo. The
/// outcome comes back onto the draft (<see cref="MessageDraftOutcomes"/>).
/// </summary>
public static class MessageDraftEndpoints
{
    public const int MaxBatch = 200;
    public const int MaxApprove = 500;
    public const int MaxSubject = 300;
    public const int MaxBody = 50_000;
    /// <summary>Longest text a draft on a chat channel may carry.</summary>
    public const int MaxChatBody = 4096;
    public const int MaxAddress = 200;

    /// <summary>
    /// The channels a draft may go out on: every channel an app may originate on, plus
    /// website chat — which a draft reaches only through an existing conversation.
    /// </summary>
    public static readonly string[] DraftChannels =
        MessagingNotifyEndpoints.NotifyChannels.Append(Channels.Website).ToArray();
    public const int MaxLabel = 80;
    public const int MaxName = 120;

    public static void MapMessageDraftEndpoints(this IEndpointRouteBuilder app)
    {
        // ---- list -----------------------------------------------------------
        app.MapGet("/api/message-drafts", async (string? status, string? channel, string? label, int? account_id,
            string? q, string? entity, bool? deleted, int? limit, int? offset, AppDbContext db, ScopingService sc,
            ClaimsPrincipal me) =>
        {
            var picked = ShellScope.ClampPick(ShellScope.BoundEntityIds(db, sc, me),
                await InboxEndpoints.EntityId(db, entity));
            var all = Visible(db.MessageDrafts.AsNoTracking(), db, sc, me, picked);
            await ReconcileAsync(db, all);

            var live = all.Where(d => d.DeletedAt == null);
            var counts = await live.GroupBy(d => d.Status).Select(g => new { g.Key, n = g.Count() }).ToListAsync();
            var deletedCount = await all.CountAsync(d => d.DeletedAt != null);
            var labels = await live.Where(d => d.Label != "").Select(d => d.Label).Distinct()
                .OrderBy(l => l).Take(100).ToListAsync();
            var channels = await live.Select(d => d.Channel).Distinct().ToListAsync();

            var rows = deleted == true ? all.Where(d => d.DeletedAt != null) : live;
            var want = (status ?? "").Trim().ToLowerInvariant();
            if (want.Length > 0 && want != "all") rows = rows.Where(d => d.Status == want);
            var ch = (channel ?? "").Trim().ToLowerInvariant();
            if (ch.Length > 0 && ch != "all") rows = rows.Where(d => d.Channel == ch);
            if (!string.IsNullOrWhiteSpace(label)) rows = rows.Where(d => d.Label == label.Trim());
            if (account_id is int aid) rows = rows.Where(d => d.AccountId == aid);
            var search = (q ?? "").Trim();
            if (search.Length > 0)
            {
                var like = ShellScope.Like(search);
                rows = rows.Where(d => EF.Functions.Like(d.ToAddress, like, "\\") || EF.Functions.Like(d.ToName, like, "\\")
                                       || EF.Functions.Like(d.Subject, like, "\\") || EF.Functions.Like(d.Body, like, "\\"));
            }
            var total = await rows.CountAsync();
            var take = Math.Clamp(limit ?? 100, 1, MaxApprove);
            var skip = Math.Max(0, offset ?? 0);
            var page = await rows.OrderByDescending(d => d.Id).Skip(skip).Take(take).ToListAsync();

            var accounts = await AccountsAsync(db, sc, me);
            var names = accounts.ToDictionary(m => m.Id, m => m.Name);
            var entityNames = await EntityNamesAsync(db, page.Select(d => d.EntityId));
            return Results.Ok(new
            {
                drafts = page.Select(d => Payload(d, names, entityNames, withBody: false)).ToList(),
                total,
                offset = skip,
                counts = new
                {
                    draft = counts.FirstOrDefault(c => c.Key == MessageDraftStatus.Draft)?.n ?? 0,
                    queued = counts.FirstOrDefault(c => c.Key == MessageDraftStatus.Queued)?.n ?? 0,
                    sent = counts.FirstOrDefault(c => c.Key == MessageDraftStatus.Sent)?.n ?? 0,
                    failed = counts.FirstOrDefault(c => c.Key == MessageDraftStatus.Failed)?.n ?? 0,
                    deleted = deletedCount,
                },
                labels,
                // the channels drafts exist on, and those a draft may be written for
                channels = channels.OrderBy(c => Array.IndexOf(DraftChannels, c)).ToList(),
                draft_channels = DraftChannels,
                accounts = accounts.Select(m => new
                {
                    id = m.Id, name = m.Name, channel = m.Channel, from = m.From, entity_id = m.EntityId,
                }),
                // the dashboard shows Approve only to a person who may use it
                can_approve = !ApiKeyAuth.IsApiKey(me)
                              && await ShellScope.HasCapAsync(db, me, "chats.send"),
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability("chats.view", "chats.send");

        // ---- one, with its history -------------------------------------------
        app.MapGet("/api/message-drafts/{id:int}", async (int id, AppDbContext db, ScopingService sc,
            ClaimsPrincipal me) =>
        {
            var q = Visible(db.MessageDrafts.AsNoTracking(), db, sc, me, null);
            await ReconcileAsync(db, q.Where(d => d.Id == id));
            var draft = await q.FirstOrDefaultAsync(d => d.Id == id);
            if (draft == null) return NotFound();
            var versions = await db.MessageDraftVersions.AsNoTracking().Where(v => v.DraftId == id)
                .OrderByDescending(v => v.Version).Take(100).ToListAsync();
            var names = (await AccountsAsync(db, sc, me)).ToDictionary(m => m.Id, m => m.Name);
            var entityNames = await EntityNamesAsync(db, new[] { draft.EntityId });
            return Results.Ok(new
            {
                draft = Payload(draft, names, entityNames, withBody: true),
                versions = versions.Select(v => new
                {
                    version = v.Version,
                    channel = v.Channel,
                    to = v.ToAddress,
                    to_name = v.ToName,
                    subject = v.Subject,
                    body = v.Body,
                    template = TemplateOf(v.Template),
                    label = v.Label,
                    account_id = v.AccountId,
                    edited_by = v.EditedBy,
                    note = v.Note,
                    created_at = v.CreatedAt,
                }),
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability("chats.view", "chats.send");

        // ---- write one or many (never sends) -----------------------------------
        app.MapPost("/api/message-drafts", async (JsonElement body, AppDbContext db, ScopingService sc,
            ClaimsPrincipal me) =>
        {
            var items = new List<JsonElement>();
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("drafts", out var arr)
                && arr.ValueKind == JsonValueKind.Array)
                items.AddRange(arr.EnumerateArray());
            else if (body.ValueKind == JsonValueKind.Object) items.Add(body);
            if (items.Count == 0) return Problem(422, "nothing_to_save", "Give a draft, or drafts: [...].");
            if (items.Count > MaxBatch)
                return Problem(422, "too_many", $"At most {MaxBatch} drafts in one call.");

            var who = me.Identity?.Name ?? "";
            var source = AuditContext.Current?.Source is { Length: > 0 } s ? s : AuditSources.User;
            // a label, channel, entity or account given once for the batch applies to
            // every draft that names none
            var batch = body.ValueKind == JsonValueKind.Object ? body : default;
            var created = new List<MessageDraft>();
            var errors = new List<object>();
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var target = await TargetAsync(db, sc, me, item, batch);
                if (target.Error != null) { errors.Add(new { index = i, to = target.To, detail = target.Error }); continue; }
                var fields = ReadFields(item, target.Channel, batch.ValueKind == JsonValueKind.Object ? Str(batch, "label") : null);
                if (fields.Error != null) { errors.Add(new { index = i, to = target.To, detail = fields.Error }); continue; }
                var place = await PlaceAsync(db, sc, me, target.Channel,
                    Str(item, "entity") ?? Str(batch, "entity"),
                    IntOrNull(item, "account_id") ?? IntOrNull(batch, "account_id"),
                    fallbackEntity: target.EntityId);
                if (place.Error != null) { errors.Add(new { index = i, to = target.To, detail = place.Error }); continue; }

                var now = DateTime.UtcNow;
                var draft = new MessageDraft
                {
                    EntityId = place.EntityId,
                    AccountId = place.AccountId,
                    Channel = target.Channel,
                    ToAddress = target.To!,
                    ToName = fields.Name is { Length: > 0 } n ? n : target.Name ?? "",
                    Subject = fields.Subject ?? "",
                    Body = fields.Body ?? "",
                    Template = fields.Template ?? "",
                    Label = fields.Label ?? "",
                    ThreadId = target.ThreadId,
                    Status = MessageDraftStatus.Draft,
                    Version = 1,
                    CreatedBy = who,
                    CreatedSource = source,
                    UpdatedBy = who,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                db.MessageDrafts.Add(draft);
                created.Add(draft);
            }
            if (created.Count > 0)
            {
                await db.SaveChangesAsync();
                foreach (var d in created)
                {
                    AddVersion(db, d, who, "created");
                    AuditTrail.Add(db, "message_draft.created", $"message_draft:{d.Id}",
                        $"{d.Channel} to {d.ToAddress}: {MessageDraftOutcomes.Summary(d)}", entityId: d.EntityId);
                }
                await db.SaveChangesAsync();
            }
            var names = (await AccountsAsync(db, sc, me)).ToDictionary(m => m.Id, m => m.Name);
            var entityNames = await EntityNamesAsync(db, created.Select(d => d.EntityId));
            return Results.Json(new
            {
                created = created.Select(d => Payload(d, names, entityNames, withBody: false)).ToList(),
                errors,
                // said out loud, because a caller may expect "created" to mean "sent"
                note = "Saved as drafts. Nothing is sent until a person approves them in the dashboard (Message drafts).",
            }, statusCode: created.Count == 0 ? 422 : 200);
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        // ---- edit -------------------------------------------------------------
        app.MapPatch("/api/message-drafts/{id:int}", async (int id, JsonElement body, AppDbContext db,
            ScopingService sc, ClaimsPrincipal me) =>
        {
            var draft = await Visible(db.MessageDrafts, db, sc, me, null)
                .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null);
            if (draft == null) return NotFound();
            if (!MessageDraftStatus.Editable(draft.Status))
                return Problem(409, "not_editable",
                    $"This draft is {draft.Status} — only a draft or a failed one can be changed.");

            // a new recipient (channel, address, contact or conversation) is found again;
            // otherwise the draft keeps the one it has
            var channel = draft.Channel;
            var to = draft.ToAddress;
            var toName = draft.ToName;
            var threadId = draft.ThreadId;
            int? targetEntity = null;
            if (Has(body, "channel") || Has(body, "to") || Has(body, "thread_id") || Has(body, "contact_id"))
            {
                var target = await TargetAsync(db, sc, me, body, default,
                    keepChannel: Has(body, "channel") ? null : draft.Channel);
                if (target.Error != null) return Problem(422, "invalid", target.Error);
                channel = target.Channel;
                to = target.To!;
                threadId = target.ThreadId;
                targetEntity = target.EntityId;
                if (!Has(body, "to_name") && target.Name is { Length: > 0 } tn) toName = tn;
            }

            var fields = ReadFields(body, channel, null, partial: true, current: draft);
            if (fields.Error != null) return Problem(422, "invalid", fields.Error);
            if (Has(body, "to_name")) toName = fields.Name ?? "";
            int? accountId = draft.AccountId;
            var entityId = draft.EntityId;
            // a channel change drops a mailbox / number of the old channel
            var accountChanged = Has(body, "account_id") || channel != draft.Channel;
            if (accountChanged || Has(body, "entity") || targetEntity != null)
            {
                var place = await PlaceAsync(db, sc, me, channel,
                    Has(body, "entity") ? Str(body, "entity") : null,
                    Has(body, "account_id") ? IntOrNull(body, "account_id")
                        : channel != draft.Channel ? null : draft.AccountId,
                    fallbackEntity: targetEntity ?? draft.EntityId);
                if (place.Error != null) return Problem(422, "invalid", place.Error);
                accountId = place.AccountId;
                entityId = place.EntityId;
            }

            var changed = channel != draft.Channel || to != draft.ToAddress || toName != draft.ToName
                          || (fields.Subject ?? "") != draft.Subject || (fields.Body ?? "") != draft.Body
                          || (fields.Template ?? "") != draft.Template
                          || (fields.Label ?? "") != draft.Label || accountId != draft.AccountId
                          || entityId != draft.EntityId || threadId != draft.ThreadId;
            if (!changed) return Results.Ok(await OneAsync(db, sc, me, draft));

            var who = me.Identity?.Name ?? "";
            var before = $"{draft.Channel} {draft.ToAddress} | {MessageDraftOutcomes.Summary(draft)}";
            draft.Channel = channel;
            draft.ToAddress = to;
            draft.ToName = toName;
            draft.Subject = fields.Subject ?? "";
            draft.Body = fields.Body ?? "";
            draft.Template = fields.Template ?? "";
            draft.Label = fields.Label ?? "";
            draft.AccountId = accountId;
            draft.EntityId = entityId;
            draft.ThreadId = threadId;
            draft.Version += 1;
            draft.UpdatedBy = who;
            draft.UpdatedAt = DateTime.UtcNow;
            // a failed one that was edited is a draft again, ready to approve
            if (draft.Status == MessageDraftStatus.Failed) { draft.Status = MessageDraftStatus.Draft; draft.Error = ""; }
            AddVersion(db, draft, who, "edited");
            AuditTrail.Add(db, "message_draft.edited", $"message_draft:{draft.Id}",
                $"v{draft.Version}: {before} → {draft.Channel} {draft.ToAddress} | {MessageDraftOutcomes.Summary(draft)}",
                entityId: draft.EntityId);
            await db.SaveChangesAsync();
            return Results.Ok(await OneAsync(db, sc, me, draft));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        // ---- delete / restore (soft) --------------------------------------------
        app.MapDelete("/api/message-drafts/{id:int}", async (int id, AppDbContext db, ScopingService sc,
            ClaimsPrincipal me) =>
        {
            var draft = await Visible(db.MessageDrafts, db, sc, me, null)
                .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null);
            if (draft == null) return NotFound();
            if (draft.Status == MessageDraftStatus.Queued)
                return Problem(409, "queued", "This one is waiting to go out — stop it first, then delete it.");
            draft.DeletedAt = DateTime.UtcNow;
            draft.DeletedBy = me.Identity?.Name ?? "";
            draft.UpdatedAt = DateTime.UtcNow;
            AuditTrail.Add(db, "message_draft.deleted", $"message_draft:{draft.Id}",
                $"{draft.Channel} to {draft.ToAddress}: {MessageDraftOutcomes.Summary(draft)}", entityId: draft.EntityId);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, id = draft.Id, restorable = true });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        app.MapPost("/api/message-drafts/{id:int}/restore", async (int id, AppDbContext db, ScopingService sc,
            ClaimsPrincipal me) =>
        {
            var draft = await Visible(db.MessageDrafts, db, sc, me, null)
                .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt != null);
            if (draft == null) return NotFound();
            draft.DeletedAt = null;
            draft.DeletedBy = "";
            draft.UpdatedAt = DateTime.UtcNow;
            AuditTrail.Add(db, "message_draft.restored", $"message_draft:{draft.Id}",
                $"{draft.Channel} to {draft.ToAddress}: {MessageDraftOutcomes.Summary(draft)}", entityId: draft.EntityId);
            await db.SaveChangesAsync();
            return Results.Ok(await OneAsync(db, sc, me, draft));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        // ---- revert to an earlier version (a NEW version) -------------------------
        app.MapPost("/api/message-drafts/{id:int}/revert", async (int id, JsonElement body, AppDbContext db,
            ScopingService sc, ClaimsPrincipal me) =>
        {
            var draft = await Visible(db.MessageDrafts, db, sc, me, null)
                .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null);
            if (draft == null) return NotFound();
            if (!MessageDraftStatus.Editable(draft.Status))
                return Problem(409, "not_editable",
                    $"This draft is {draft.Status} — only a draft or a failed one can be changed.");
            if (IntOrNull(body, "version") is not int version)
                return Problem(422, "invalid", "version is required.");
            var old = await db.MessageDraftVersions.AsNoTracking()
                .FirstOrDefaultAsync(v => v.DraftId == id && v.Version == version);
            if (old == null) return Problem(422, "invalid", $"This draft has no version {version}.");
            if (old.AccountId is int oa && !ShellScope.AccountAllowed(db, me, oa))
                return Problem(403, "out_of_scope", "That version's account isn't one of yours.");

            var who = me.Identity?.Name ?? "";
            // a version for another address no longer points at the conversation it may have named
            if (old.Channel != draft.Channel || old.ToAddress != draft.ToAddress) draft.ThreadId = null;
            draft.Channel = old.Channel;
            draft.ToAddress = old.ToAddress;
            draft.ToName = old.ToName;
            draft.Subject = old.Subject;
            draft.Body = old.Body;
            draft.Template = old.Template;
            draft.Label = old.Label;
            draft.AccountId = old.AccountId;
            draft.Version += 1;
            draft.UpdatedBy = who;
            draft.UpdatedAt = DateTime.UtcNow;
            if (draft.Status == MessageDraftStatus.Failed) { draft.Status = MessageDraftStatus.Draft; draft.Error = ""; }
            AddVersion(db, draft, who, $"reverted to v{version}");
            AuditTrail.Add(db, "message_draft.reverted", $"message_draft:{draft.Id}",
                $"v{draft.Version} = copy of v{version}", entityId: draft.EntityId);
            await db.SaveChangesAsync();
            return Results.Ok(await OneAsync(db, sc, me, draft));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        // ---- stop one that was approved but hasn't gone yet -----------------------
        app.MapPost("/api/message-drafts/{id:int}/unqueue", async (int id, AppDbContext db, ScopingService sc,
            ClaimsPrincipal me) =>
        {
            var draft = await Visible(db.MessageDrafts, db, sc, me, null)
                .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null);
            if (draft == null) return NotFound();
            if (draft.Status != MessageDraftStatus.Queued || draft.JobId is not int jobId)
                return Problem(409, "not_queued", "This draft isn't waiting to go out.");
            // the same atomic claim the queue uses: only a job still QUEUED can be stopped
            var stopped = await db.OutboundJobs
                .Where(j => j.Id == jobId && j.Status == JobStatus.Queued)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.Status, JobStatus.Cancelled)
                    .SetProperty(j => j.LastError, "stopped from Message drafts")
                    .SetProperty(j => j.UpdatedAt, DateTime.UtcNow));
            if (stopped == 0)
                return Problem(409, "already_sending", "Too late — it is already on its way.");
            draft.Status = MessageDraftStatus.Draft;
            draft.JobId = null;
            draft.Error = "";
            draft.UpdatedAt = DateTime.UtcNow;
            AuditTrail.Add(db, "message_draft.unqueued", $"message_draft:{draft.Id}",
                $"{draft.Channel} to {draft.ToAddress}: stopped before sending", entityId: draft.EntityId);
            await db.SaveChangesAsync();
            return Results.Ok(await OneAsync(db, sc, me, draft));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        // ---- APPROVE AND SEND — a person in the dashboard, never a key or a tool ----
        app.MapPost("/api/message-drafts/approve", async (JsonElement body, AppDbContext db, ScopingService sc,
            ThreadStore store, OutboundSender sender, AiGate gate, ClaimsPrincipal me) =>
        {
            if (ApiKeyAuth.IsApiKey(me)
                || AuditContext.Current?.Source is AuditSources.Api or AuditSources.Mcp or AuditSources.Assistant)
                return Problem(403, "session_only",
                    "Drafts are approved by a person signed in to ChatBranch — API keys, connected apps and "
                    + "the assistant can write drafts but never send them.");

            var ids = IntList(body, "ids").Distinct().ToList();
            if (ids.Count == 0) return Problem(422, "nothing_to_approve", "ids is required.");
            if (ids.Count > MaxApprove)
                return Problem(422, "too_many", $"At most {MaxApprove} drafts at once.");

            var who = me.Identity?.Name ?? "";
            var results = new List<object>();
            var queued = 0;
            var slugs = new Dictionary<int, string>();
            var ctx = new ApproveContext(db, sc, store, sender, gate, me, who, slugs);
            foreach (var id in ids)
            {
                var r = await ApproveOneAsync(ctx, id);
                if (r.Ok) queued++;
                results.Add(new { id, ok = r.Ok, status = r.Status, code = r.Code, detail = r.Detail, sent_as = r.SentAs });
            }
            if (queued > 0)
                AuditTrail.Add(db, "message_draft.approve_batch", "message_drafts",
                    $"{queued} of {ids.Count} approved and queued to send");
            await db.SaveChangesAsync();
            return Results.Ok(new
            {
                queued,
                refused = ids.Count - queued,
                results,
                note = queued > 0
                    ? "Queued. They go out one by one with each account's pacing, so a batch takes a few minutes."
                    : "Nothing was queued.",
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");
    }

    // =========================================================================
    // approving one
    // =========================================================================

    private sealed record ApproveContext(AppDbContext Db, ScopingService Sc, ThreadStore Store,
        OutboundSender Sender, AiGate Gate, ClaimsPrincipal Me, string Who, Dictionary<int, string> Slugs);

    private sealed record ApproveResult(bool Ok, string Status, string Code, string Detail, string? SentAs = null);

    private static async Task<ApproveResult> ApproveOneAsync(ApproveContext c, int id)
    {
        var (db, sc, me) = (c.Db, c.Sc, c.Me);
        ApproveResult No(MessageDraft? d, string code, string detail) => new(false, d?.Status ?? "", code, detail);

        var draft = await Visible(db.MessageDrafts, db, sc, me, null)
            .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null);
        if (draft == null) return No(null, "not_found", "No such draft.");
        if (!MessageDraftStatus.Editable(draft.Status))
            return No(draft, "not_a_draft", $"It is already {draft.Status}.");
        if (!DraftChannels.Contains(draft.Channel))
            return No(draft, "bad_channel", $"ChatBranch can't send a draft on {draft.Channel}.");
        if (AddressError(draft.Channel, draft.ToAddress, draft.ThreadId) is { } badTo)
            return No(draft, "bad_recipient", badTo);
        var template = ParseTemplate(draft.Template);
        if (draft.Body.Trim().Length == 0 && template == null)
            return No(draft, "empty", "The message is empty.");
        if (draft.AccountId is int aid && !ShellScope.AccountAllowed(db, me, aid))
            return No(draft, "out_of_scope", "That account isn't one of yours — ask a manager for access.");

        // ---- the conversation: the one the draft was written for, else found or opened
        Thread? thread = null;
        if (draft.ThreadId is int tid)
        {
            thread = await db.Threads.FirstOrDefaultAsync(t => t.Id == tid);
            if (thread != null && (thread.Channel != draft.Channel || thread.Key != draft.ToAddress)) thread = null;
        }
        if (thread == null)
        {
            if (draft.Channel == Channels.Website)
                return No(draft, "conversation", "That website chat no longer exists, so there's no one to send it to.");
            string? slug = null;
            if (draft.EntityId is int eid)
            {
                if (!c.Slugs.TryGetValue(eid, out slug))
                    c.Slugs[eid] = slug = await db.Entities.AsNoTracking().Where(e => e.Id == eid)
                        .Select(e => e.Slug).FirstOrDefaultAsync() ?? "";
                if (slug.Length == 0) slug = null;
            }
            ThreadOpen.Result opened;
            try
            {
                opened = await ThreadOpen.FindOrOpenAsync(db, c.Store, sc, me, draft.Channel, draft.ToAddress,
                    entity: slug, name: draft.ToName.Length > 0 ? draft.ToName : null);
            }
            catch (Exception ex)
            {
                return No(draft, "conversation", $"Couldn't open the conversation: {ex.Message}");
            }
            if (!opened.Ok)
                return No(draft, "conversation", opened.Pick == ThreadResolver.Outcome.Ambiguous
                    ? "This recipient has a conversation in more than one of your companies — set the draft's company."
                    : "Couldn't open a conversation with this recipient in your scope.");
            thread = opened.Thread!;
        }
        if (!ThreadAccessFilter.InScope(db, sc, me, thread))
            return No(draft, "out_of_scope", "That conversation is outside your scope.");
        if (thread.OptedOut)
            return No(draft, "opted_out",
                $"This contact asked not to be messaged on {ChannelName(draft.Channel)} (STOP / unsubscribe), so it won't be sent.");

        // ---- the account, and the channel's own rules -----------------------------
        var routing = new Routing(db, sc);
        var route = routing.ForThread(thread, RouteNeed.For(draft.Channel),
            preferredAccountId: draft.AccountId, apply: false);
        var useTemplate = false;
        if (draft.Channel == Channels.WhatsApp)
        {
            var text = draft.Body.Trim().Length > 0;
            var accountId = route.Ok ? route.Account?.Id ?? draft.AccountId : draft.AccountId;
            string? textRefusal = null;
            if (!text) textRefusal = "";
            else if (!route.Ok) textRefusal = route.Error ?? "No WhatsApp number can send this.";
            else if (c.Gate.WindowClosed(thread, accountId))
                textRefusal = "WhatsApp's 24-hour window is closed (the customer hasn't written in the last 24 hours), "
                              + "so only an approved template can go out. Add one to the draft.";
            else if (ColdTextBlocked(c, thread, accountId))
                textRefusal = "This contact has never messaged this WhatsApp number, and cold free text from it "
                              + "risks a ban (Routing rules → cold-text guard). Add an approved template to the draft.";
            if (textRefusal != null)
            {
                if (template == null)
                    return No(draft, text && !route.Ok ? "no_account" : "window_closed", textRefusal);
                useTemplate = true;
                route = routing.ForThread(thread, RouteNeed.For(draft.Channel, template: true),
                    preferredAccountId: draft.AccountId, apply: false);
            }
        }
        if (!route.Ok)
            return No(draft, "no_account", route.Error ?? $"No {ChannelName(draft.Channel)} account can send this.");
        if (draft.Channel is not (Channels.WhatsApp or Channels.Email)
            && c.Sender.SocialWindowBlock(thread, route.Account?.Id ?? draft.AccountId, humanAgent: false)
                is { } windowShut)
            return No(draft, "window_closed", windowShut);

        // ---- queue it ---------------------------------------------------------------
        var now = DateTime.UtcNow;
        var payload = new Dictionary<string, object?>
        {
            [ThreadStore.JobThreadKey] = thread.Id,
            [MessageDraftOutcomes.PayloadKey] = draft.Id,
            ["source"] = "agent",
            ["approved_by"] = c.Who,
        };
        if (useTemplate)
        {
            payload["name"] = template!.Name;
            payload["language"] = template.Language;
            payload["parameters"] = template.Variables;
        }
        else
        {
            payload["text"] = draft.Body;
            if (draft.Channel == Channels.Email) payload["subject"] = draft.Subject;
        }
        // a draft that names its account keeps it (routing still refuses a down one)
        if (draft.AccountId is int pinned) payload["account_id"] = pinned;
        var job = new OutboundJob
        {
            Channel = draft.Channel,
            Kind = useTemplate ? JobKind.Template : JobKind.Text,
            ToAddress = thread.Key,
            Payload = payload,
            ContactId = thread.ContactId,
            AccountId = route.Account?.Id ?? draft.AccountId,
            Status = JobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.OutboundJobs.Add(job);
        await db.SaveChangesAsync();

        draft.Status = MessageDraftStatus.Queued;
        draft.JobId = job.Id;
        draft.ThreadId = thread.Id;
        draft.Error = "";
        draft.ApprovedBy = c.Who;
        draft.ApprovedAt = now;
        draft.UpdatedAt = now;
        AuditTrail.Add(db, "message_draft.approved", $"message_draft:{draft.Id}",
            $"v{draft.Version} {draft.Channel} to {draft.ToAddress}: {MessageDraftOutcomes.Summary(draft)}"
            + (useTemplate ? $" (template {template!.Name})" : "") + $" (job #{job.Id})",
            entityId: draft.EntityId);
        await db.SaveChangesAsync();
        return new ApproveResult(true, MessageDraftStatus.Queued, "queued",
            useTemplate ? "Queued to send as the WhatsApp template." : "Queued to send.",
            useTemplate ? "template" : "text");
    }

    /// <summary>
    /// The cold-text guard, as the queue applies it to queued free text: a WhatsApp
    /// conversation-role number that would send live never opens a conversation with
    /// free text unless the outlet set the guard to warn or allow.
    /// </summary>
    private static bool ColdTextBlocked(ApproveContext c, Thread thread, int? accountId)
    {
        if (accountId is not int aid) return false;
        var account = c.Db.ChannelAccounts.AsNoTracking().FirstOrDefault(a => a.Id == aid);
        if (account == null || AccountRoles.Of(account) != AccountRoles.Conversation) return false;
        if (!c.Sender.WouldSendLive(thread, aid)) return false;   // sandbox never bans anyone
        var guard = (c.Sc.SettingValue("cold_text_guard", thread.EntityId) ?? "").Trim().ToLowerInvariant();
        if (guard is "warn" or "allow") return false;
        return !c.Db.Messages.AsNoTracking().Any(m => m.ThreadId == thread.Id && m.Direction == MessageDirection.In);
    }

    // =========================================================================
    // who a draft goes to
    // =========================================================================

    private sealed record Target(string Channel, string? To, string? Name, int? ThreadId, int? EntityId, string? Error);

    /// <summary>
    /// The draft's channel and recipient, from (in this order) <c>thread_id</c> — an
    /// existing conversation the caller may see —, <c>contact_id</c> — a contact the
    /// caller may see, whose address on the channel is used —, or <c>to</c>.
    /// </summary>
    private static async Task<Target> TargetAsync(AppDbContext db, ScopingService sc, ClaimsPrincipal me,
        JsonElement item, JsonElement batch, string? keepChannel = null)
    {
        var named = (Str(item, "channel") ?? Str(batch, "channel") ?? "").Trim().ToLowerInvariant();
        var channel = named.Length > 0 ? named : keepChannel ?? Channels.Email;
        Target Bad(string error, string? to = null) => new(channel, to, null, null, null, error);

        if (IntOrNull(item, "thread_id") is int tid)
        {
            var thread = await db.Threads.AsNoTracking().Include(t => t.Contact).FirstOrDefaultAsync(t => t.Id == tid);
            if (thread == null || !ThreadAccessFilter.InScope(db, sc, me, thread))
                return Bad("No such conversation in your scope.");
            if (named.Length > 0 && named != thread.Channel)
                return Bad($"That conversation is on {thread.Channel}, not {named}.");
            if (!DraftChannels.Contains(thread.Channel))
                return Bad($"ChatBranch can't send a draft on {thread.Channel}.");
            return new Target(thread.Channel, thread.Key, thread.Contact?.Name, thread.Id, thread.EntityId, null);
        }

        if (!DraftChannels.Contains(channel))
            return Bad($"channel must be one of {string.Join(", ", DraftChannels)}.");

        if (IntOrNull(item, "contact_id") is int cid)
        {
            var contact = await ContactsEndpoints.ScopeContacts(db.Contacts.AsNoTracking(), me, db, sc)
                .FirstOrDefaultAsync(x => x.Id == cid);
            if (contact == null) return Bad("No such contact in your scope.");
            string? address = channel switch
            {
                Channels.Email => (contact.Email ?? "").Trim().ToLowerInvariant(),
                _ when ThreadOpen.PhoneKeyed(channel) => PhoneMatch.Digits(contact.Phone),
                _ => null,
            };
            int? threadId = null;
            int? entityId = null;
            if (string.IsNullOrEmpty(address))
            {
                // a chat id isn't stored on the contact: their own conversation on the channel is
                var visible = ShellScope.ThreadEntityIds(db, sc, me, null);
                var existing = await db.Threads.AsNoTracking()
                    .Where(t => t.ContactId == cid && t.Channel == channel
                                && (visible == null || t.EntityId == null || visible.Contains(t.EntityId.Value)))
                    .OrderByDescending(t => t.UpdatedAt).FirstOrDefaultAsync();
                if (existing == null)
                    return Bad(channel == Channels.Email ? $"{contact.Name} has no email address."
                        : ThreadOpen.PhoneKeyed(channel) ? $"{contact.Name} has no phone number."
                        : $"{contact.Name} has no {ChannelName(channel)} conversation to write into.");
                address = existing.Key;
                threadId = existing.Id;
                entityId = existing.EntityId;
            }
            if (AddressError(channel, address, threadId) is { } bad) return Bad(bad, address);
            return new Target(channel, address, contact.Name, threadId, entityId, null);
        }

        var to = Normalize(channel, Str(item, "to"));
        if (AddressError(channel, to, null) is { } error) return Bad(error, to);
        return new Target(channel, to, null, null, null, null);
    }

    /// <summary>How a channel keys its conversations: email lower-case, phone channels the digits.</summary>
    internal static string Normalize(string channel, string? raw)
    {
        var s = (raw ?? "").Trim();
        if (channel == Channels.Email) return s.ToLowerInvariant();
        return ThreadOpen.PhoneKeyed(channel) ? PhoneMatch.Digits(s) : s;
    }

    /// <summary>Why an address can't be a draft's recipient on a channel, or null.</summary>
    internal static string? AddressError(string channel, string? to, int? threadId)
    {
        to ??= "";
        if (channel == Channels.Email)
            return LooksLikeEmail(to) ? null : "to must be one email address.";
        if (ThreadOpen.PhoneKeyed(channel))
            return to.Length is >= 8 and <= 15 && to.All(char.IsAsciiDigit)
                ? null : "to must be a phone number (with its country code).";
        if (channel == Channels.Website && threadId == null)
            return "A website chat draft must name its conversation (thread_id).";
        if (to.Length == 0) return $"to is required (the {ChannelName(channel)} chat id), or give contact_id or thread_id.";
        if (to.Length > MaxAddress || to.Any(char.IsWhiteSpace)) return "to must be one chat id, without spaces.";
        return null;
    }

    internal static string ChannelName(string channel) => channel switch
    {
        Channels.WhatsApp => "WhatsApp",
        Channels.Email => "email",
        Channels.Sms => "SMS",
        Channels.Facebook => "Messenger",
        Channels.Instagram => "Instagram",
        Channels.Telegram => "Telegram",
        Channels.Website => "website chat",
        Channels.Line => "LINE",
        Channels.Viber => "Viber",
        Channels.WeChat => "WeChat",
        Channels.TikTok => "TikTok",
        Channels.Douyin => "Douyin",
        Channels.Zalo => "Zalo",
        _ => channel,
    };

    // =========================================================================
    // WhatsApp templates on a draft
    // =========================================================================

    internal sealed record DraftTemplate(string Name, string Language, List<string> Variables);

    internal static DraftTemplate? ParseTemplate(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ReadTemplate(doc.RootElement);
        }
        catch (JsonException) { return null; }
    }

    private static DraftTemplate? ReadTemplate(JsonElement t)
    {
        if (t.ValueKind != JsonValueKind.Object) return null;
        var name = (Str(t, "name") ?? "").Trim();
        if (name.Length == 0) return null;
        var vars = new List<string>();
        if (t.TryGetProperty("variables", out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var x in v.EnumerateArray())
                vars.Add(x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.ToString());
        return new DraftTemplate(name, (Str(t, "language") ?? "").Trim(), vars);
    }

    private static string StoreTemplate(DraftTemplate? t) => t == null ? "" : JsonSerializer.Serialize(new
    {
        name = t.Name,
        language = t.Language,
        variables = t.Variables,
    });

    private static object? TemplateOf(string json) => ParseTemplate(json) is { } t
        ? new { name = t.Name, language = t.Language, variables = t.Variables }
        : null;

    // =========================================================================
    // helpers
    // =========================================================================

    /// <summary>What this caller may see: drafts of the conversations they may see — the
    /// organization-wide ones plus their entities' subtrees (everything when unbound).</summary>
    private static IQueryable<MessageDraft> Visible(IQueryable<MessageDraft> q, AppDbContext db, ScopingService sc,
        ClaimsPrincipal me, int? picked)
    {
        var ids = ShellScope.ThreadEntityIds(db, sc, me, picked);
        return ids == null ? q : q.Where(d => d.EntityId == null || ids.Contains(d.EntityId.Value));
    }

    /// <summary>
    /// A queued draft whose job ended without the queue settling it (the job was
    /// cancelled in bulk by an opt-out, say) takes the job's outcome now.
    /// </summary>
    private static async Task ReconcileAsync(AppDbContext db, IQueryable<MessageDraft> scope)
    {
        try
        {
            var stuck = await scope.Where(d => d.Status == MessageDraftStatus.Queued && d.DeletedAt == null)
                .Select(d => new { d.Id, d.JobId }).Take(200).ToListAsync();
            if (stuck.Count == 0) return;
            var jobIds = stuck.Where(s => s.JobId != null).Select(s => s.JobId!.Value).ToList();
            var jobs = await db.OutboundJobs.Where(j => jobIds.Contains(j.Id)).ToListAsync();
            var changed = false;
            foreach (var s in stuck)
            {
                var job = jobs.FirstOrDefault(j => j.Id == s.JobId);
                if (job == null)
                {
                    var draft = await db.MessageDrafts.FirstAsync(d => d.Id == s.Id);
                    draft.Status = MessageDraftStatus.Failed;
                    draft.Error = "Its place in the send queue was removed.";
                    draft.UpdatedAt = DateTime.UtcNow;
                    changed = true;
                    continue;
                }
                if (job.Status is JobStatus.Queued or "sending") continue;
                MessageDraftOutcomes.Settle(db, job, job.Status, job.SentMessageId, job.LastError);
                changed = true;
            }
            if (changed) await db.SaveChangesAsync();
        }
        catch { /* a read never fails on bookkeeping */ }
    }

    private sealed record Account(int Id, string Name, string Channel, string From, int? EntityId);

    /// <summary>The accounts on draft channels this caller may send from.</summary>
    private static async Task<List<Account>> AccountsAsync(AppDbContext db, ScopingService sc, ClaimsPrincipal me)
    {
        var q = db.ChannelAccounts.AsNoTracking().Where(a => DraftChannels.Contains(a.Channel));
        if (ShellScope.BoundInheritedIds(db, sc, me) is List<int> usable)
            q = q.Where(a => a.EntityId == null || usable.Contains(a.EntityId.Value));
        if (ShellScope.ChannelAccountIds(db, me) is List<int> mine)
            q = q.Where(a => mine.Contains(a.Id));
        var rows = await q.OrderBy(a => a.Channel).ThenBy(a => a.Id).ToListAsync();
        return rows.Select(a => new Account(a.Id, a.Name, a.Channel,
            a.Config.TryGetValue("from_email", out var f) && (f?.ToString() ?? "") is { Length: > 0 } from
                ? from : a.ExternalId,
            a.EntityId)).ToList();
    }

    private static async Task<Dictionary<int, string>> EntityNamesAsync(AppDbContext db, IEnumerable<int?> ids)
    {
        var want = ids.OfType<int>().Distinct().ToList();
        if (want.Count == 0) return new();
        return await db.Entities.AsNoTracking().Where(e => want.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, e => e.Name);
    }

    private sealed record Placement(int? EntityId, int? AccountId, string? Error);

    /// <summary>
    /// Where a draft belongs: the entity the request names (inside the caller's scope),
    /// else its conversation's, else the account's, else the caller's own when they are
    /// bound to exactly one, else organization-wide. A named account must be one of the
    /// draft's channel that the caller may use.
    /// </summary>
    private static async Task<Placement> PlaceAsync(AppDbContext db, ScopingService sc, ClaimsPrincipal me,
        string channel, string? entity, int? accountId, int? fallbackEntity = null)
    {
        ChannelAccount? account = null;
        if (accountId is int aid)
        {
            account = await db.ChannelAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == aid);
            if (account == null || account.Channel != channel)
                return new(null, null, $"account_id must be one of your {ChannelName(channel)} accounts.");
            if (!ShellScope.AccountAllowed(db, me, aid))
                return new(null, null, "That account isn't one of yours — ask a manager for access.");
            if (ShellScope.BoundInheritedIds(db, sc, me) is List<int> usable
                && account.EntityId is int ae && !usable.Contains(ae))
                return new(null, null, "That account belongs to a company outside your scope.");
        }

        var bound = ShellScope.BoundEntityIds(db, sc, me);
        int? entityId;
        if (!string.IsNullOrWhiteSpace(entity))
        {
            entityId = await InboxEndpoints.EntityId(db, entity.Trim());
            if (entityId == null) return new(null, null, $"No entity called '{entity.Trim()}'.");
            if (bound != null && !bound.Contains(entityId.Value))
                return new(null, null, "That entity is outside your scope.");
        }
        else if (fallbackEntity != null) entityId = fallbackEntity;
        else if (account?.EntityId != null) entityId = account.EntityId;
        else
        {
            var roots = ShellScope.ScopeRoots(db, me);
            entityId = roots.Count == 1 ? roots[0] : null;
        }

        // an account from another company would send this company's message
        if (account?.EntityId is int accountEntity && entityId is int e
            && !ScopingService.SameCompanyOrShared(sc.CompanyOf(e), sc.CompanyOf(accountEntity)))
            return new(null, null, "That account belongs to another company than the draft.");
        return new(entityId, account?.Id, null);
    }

    private sealed record Fields(string? Name, string? Subject, string? Body, string? Template, string? Label,
        string? Error);

    /// <summary>
    /// The draft's words for its channel: an email needs a subject and a body; a chat
    /// message a body (or, on WhatsApp, an approved template). Only email has a subject,
    /// only WhatsApp a template.
    /// </summary>
    private static Fields ReadFields(JsonElement item, string channel, string? batchLabel, bool partial = false,
        MessageDraft? current = null)
    {
        string? Pick(string key, string? existing) =>
            partial && !Has(item, key) ? existing : Str(item, key);

        var name = (Pick("to_name", current?.ToName) ?? "").Trim();
        var subject = (Pick("subject", current?.Subject) ?? "").Trim();
        var body = (Pick("body", current?.Body) ?? Pick("text", null) ?? "").Replace("\r\n", "\n");
        var label = (Pick("label", current?.Label) ?? (partial ? null : batchLabel) ?? "").Trim();

        DraftTemplate? template = null;
        string? error = null;
        if (Has(item, "template") && item.GetProperty("template").ValueKind is not (JsonValueKind.Null
                or JsonValueKind.Undefined)
            && !(item.GetProperty("template").ValueKind == JsonValueKind.String
                 && (item.GetProperty("template").GetString() ?? "").Length == 0))
        {
            template = ReadTemplate(item.GetProperty("template"));
            if (template == null) error = "template must be {name, language?, variables?: [...]}.";
        }
        else if (partial && !Has(item, "template")) template = ParseTemplate(current?.Template);

        var email = channel == Channels.Email;
        if (!email) subject = "";
        if (channel != Channels.WhatsApp && template != null)
        {
            // a template carried over from another channel goes; one asked for is refused
            if (Has(item, "template")) error ??= "Only WhatsApp has templates.";
            template = null;
        }
        var maxBody = email ? MaxBody : MaxChatBody;

        if (error != null) { }
        else if (email && subject.Length == 0) error = "subject is required.";
        else if (subject.Length > MaxSubject) error = $"subject is longer than {MaxSubject} characters.";
        else if (body.Trim().Length == 0 && template == null)
            error = channel == Channels.WhatsApp ? "body (or a template) is required." : "body is required.";
        else if (body.Length > maxBody) error = $"body is longer than {maxBody} characters.";
        else if (label.Length > MaxLabel) error = $"label is longer than {MaxLabel} characters.";
        else if (name.Length > MaxName) error = $"to_name is longer than {MaxName} characters.";
        else if (template is { Name.Length: > 100 }) error = "template name is too long.";
        return new Fields(name, subject, body, StoreTemplate(template), label, error);
    }

    /// <summary>One address, no display name, no list: the draft goes to exactly one person.</summary>
    internal static bool LooksLikeEmail(string? s)
    {
        s = (s ?? "").Trim();
        if (s.Length is < 3 or > 254 || s.Any(c => char.IsWhiteSpace(c) || c is ',' or ';' or '<' or '>')) return false;
        var at = s.IndexOf('@');
        return at > 0 && at == s.LastIndexOf('@') && s.IndexOf('.', at) > at + 1 && !s.EndsWith('.');
    }

    private static void AddVersion(AppDbContext db, MessageDraft d, string who, string note) =>
        db.MessageDraftVersions.Add(new MessageDraftVersion
        {
            DraftId = d.Id,
            Version = d.Version,
            Channel = d.Channel,
            ToAddress = d.ToAddress,
            ToName = d.ToName,
            Subject = d.Subject,
            Body = d.Body,
            Template = d.Template,
            Label = d.Label,
            AccountId = d.AccountId,
            EditedBy = who,
            Note = note,
            CreatedAt = DateTime.UtcNow,
        });

    private static async Task<object> OneAsync(AppDbContext db, ScopingService sc, ClaimsPrincipal me, MessageDraft d)
    {
        var names = (await AccountsAsync(db, sc, me)).ToDictionary(m => m.Id, m => m.Name);
        var entityNames = await EntityNamesAsync(db, new[] { d.EntityId });
        return new { draft = Payload(d, names, entityNames, withBody: true) };
    }

    private static object Payload(MessageDraft d, Dictionary<int, string> accounts, Dictionary<int, string> entities,
        bool withBody) => new
    {
        id = d.Id,
        channel = d.Channel,
        to = d.ToAddress,
        to_name = d.ToName,
        subject = d.Subject,
        // the list carries a preview; the full text comes with GET /{id}
        body = withBody ? d.Body : null,
        preview = d.Body.Length > 160 ? d.Body[..160] + "…" : d.Body,
        template = TemplateOf(d.Template),
        label = d.Label,
        status = d.Status,
        error = d.Error,
        version = d.Version,
        account_id = d.AccountId,
        account = d.AccountId is int a ? accounts.GetValueOrDefault(a) : null,
        entity_id = d.EntityId,
        entity_name = d.EntityId is int e ? entities.GetValueOrDefault(e) : null,
        created_by = d.CreatedBy,
        created_source = d.CreatedSource,
        updated_by = d.UpdatedBy,
        approved_by = d.ApprovedBy.Length > 0 ? d.ApprovedBy : null,
        approved_at = d.ApprovedAt,
        sent_at = d.SentAt,
        thread_id = d.ThreadId,
        message_id = d.MessageId,
        chat_url = d.ThreadId != null ? $"/chats?thread={d.Channel}:{Uri.EscapeDataString(d.ToAddress)}" : null,
        deleted_at = d.DeletedAt,
        deleted_by = d.DeletedAt != null ? d.DeletedBy : null,
        created_at = d.CreatedAt,
        updated_at = d.UpdatedAt,
    };

    private static IResult NotFound() => Results.NotFound(new { detail = "No such draft." });

    private static IResult Problem(int status, string code, string detail) =>
        Results.Json(new { detail, code }, statusCode: status);

    private static bool Has(JsonElement body, string key) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out _);

    private static string? Str(JsonElement body, string key) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString()
            : v.ValueKind == JsonValueKind.Null ? null : v.ToString()
            : null;

    private static int? IntOrNull(JsonElement body, string key) =>
        int.TryParse(Str(body, key), out var n) && n > 0 ? n : null;

    private static List<int> IntList(JsonElement body, string key)
    {
        var list = new List<int>();
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var arr)
            && arr.ValueKind == JsonValueKind.Array)
            foreach (var item in arr.EnumerateArray())
                if (int.TryParse(item.ToString(), out var n) && n > 0) list.Add(n);
        return list;
    }
}
