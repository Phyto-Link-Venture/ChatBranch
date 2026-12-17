using System.Security.Claims;
using System.Text.Json;
using ChatBranch.Api.Auth;
using ChatBranch.Data;
using ChatBranch.Data.Audit;
using ChatBranch.Data.Channels;
using ChatBranch.Data.Stores;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;

namespace ChatBranch.Api.Endpoints;

/// <summary>
/// Email drafts — mail written ahead of time that waits for a PERSON to approve it.
///
/// <code>
/// GET    /api/email-drafts                 the list (+ counts, labels, mailboxes)   chats.view | chats.send
/// GET    /api/email-drafts/{id}            one draft with its version history       chats.view | chats.send
/// POST   /api/email-drafts                 write one or many (never sends)          chats.send
/// PATCH  /api/email-drafts/{id}            edit (a new version)                     chats.send
/// DELETE /api/email-drafts/{id}            soft delete                              chats.send
/// POST   /api/email-drafts/{id}/restore    undo a delete                            chats.send
/// POST   /api/email-drafts/{id}/revert     back to an earlier version (a new one)   chats.send
/// POST   /api/email-drafts/{id}/unqueue    stop an approved one that hasn't gone    chats.send
/// POST   /api/email-drafts/approve         approve and send — A PERSON ONLY         chats.send + a session
/// </code>
///
/// The split is the point of the feature: an app, an MCP client or Ask ChatBranch may
/// WRITE drafts, but only someone signed in to the dashboard may approve them. Approve
/// refuses API keys and OAuth tokens (403 <c>session_only</c>) and is listed in
/// <c>McpExclusions</c>, so no tool can reach it.
///
/// Approving does not send inline: each draft becomes an outbound job, which the queue
/// sends with the mailbox's pacing gap, quiet hours and daily cap. Opt-outs and routing
/// are checked when it is approved AND again when it goes out; the outcome comes back
/// onto the draft (<see cref="EmailDraftOutcomes"/>).
/// </summary>
public static class EmailDraftEndpoints
{
    public const int MaxBatch = 200;
    public const int MaxApprove = 500;
    public const int MaxSubject = 300;
    public const int MaxBody = 50_000;
    public const int MaxLabel = 80;
    public const int MaxName = 120;

    public static void MapEmailDraftEndpoints(this IEndpointRouteBuilder app)
    {
        // ---- list -----------------------------------------------------------
        app.MapGet("/api/email-drafts", async (string? status, string? label, int? account_id, string? q,
            string? entity, bool? deleted, int? limit, int? offset, AppDbContext db, ScopingService sc,
            ClaimsPrincipal me) =>
        {
            var picked = ShellScope.ClampPick(ShellScope.BoundEntityIds(db, sc, me),
                await InboxEndpoints.EntityId(db, entity));
            var all = Visible(db.EmailDrafts.AsNoTracking(), db, sc, me, picked);
            await ReconcileAsync(db, all);

            var live = all.Where(d => d.DeletedAt == null);
            var counts = await live.GroupBy(d => d.Status).Select(g => new { g.Key, n = g.Count() }).ToListAsync();
            var deletedCount = await all.CountAsync(d => d.DeletedAt != null);
            var labels = await live.Where(d => d.Label != "").Select(d => d.Label).Distinct()
                .OrderBy(l => l).Take(100).ToListAsync();

            var rows = deleted == true ? all.Where(d => d.DeletedAt != null) : live;
            var want = (status ?? "").Trim().ToLowerInvariant();
            if (want.Length > 0 && want != "all") rows = rows.Where(d => d.Status == want);
            if (!string.IsNullOrWhiteSpace(label)) rows = rows.Where(d => d.Label == label.Trim());
            if (account_id is int aid) rows = rows.Where(d => d.AccountId == aid);
            var search = (q ?? "").Trim();
            if (search.Length > 0)
            {
                var like = ShellScope.Like(search);
                rows = rows.Where(d => EF.Functions.Like(d.ToAddress, like, "\\") || EF.Functions.Like(d.ToName, like, "\\")
                                       || EF.Functions.Like(d.Subject, like, "\\"));
            }
            var total = await rows.CountAsync();
            var take = Math.Clamp(limit ?? 100, 1, MaxApprove);
            var skip = Math.Max(0, offset ?? 0);
            var page = await rows.OrderByDescending(d => d.Id).Skip(skip).Take(take).ToListAsync();

            var mailboxes = await MailboxesAsync(db, sc, me);
            var names = mailboxes.ToDictionary(m => m.Id, m => m.Name);
            var entityNames = await EntityNamesAsync(db, page.Select(d => d.EntityId));
            return Results.Ok(new
            {
                drafts = page.Select(d => Payload(d, names, entityNames, withBody: false)).ToList(),
                total,
                offset = skip,
                counts = new
                {
                    draft = counts.FirstOrDefault(c => c.Key == EmailDraftStatus.Draft)?.n ?? 0,
                    queued = counts.FirstOrDefault(c => c.Key == EmailDraftStatus.Queued)?.n ?? 0,
                    sent = counts.FirstOrDefault(c => c.Key == EmailDraftStatus.Sent)?.n ?? 0,
                    failed = counts.FirstOrDefault(c => c.Key == EmailDraftStatus.Failed)?.n ?? 0,
                    deleted = deletedCount,
                },
                labels,
                mailboxes = mailboxes.Select(m => new { id = m.Id, name = m.Name, from = m.From, entity_id = m.EntityId }),
                // the dashboard shows Approve only to a person who may use it
                can_approve = !ApiKeyAuth.IsApiKey(me)
                              && await ShellScope.HasCapAsync(db, me, "chats.send"),
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability("chats.view", "chats.send");

        // ---- one, with its history -------------------------------------------
        app.MapGet("/api/email-drafts/{id:int}", async (int id, AppDbContext db, ScopingService sc,
            ClaimsPrincipal me) =>
        {
            var q = Visible(db.EmailDrafts.AsNoTracking(), db, sc, me, null);
            await ReconcileAsync(db, q.Where(d => d.Id == id));
            var draft = await q.FirstOrDefaultAsync(d => d.Id == id);
            if (draft == null) return NotFound();
            var versions = await db.EmailDraftVersions.AsNoTracking().Where(v => v.DraftId == id)
                .OrderByDescending(v => v.Version).Take(100).ToListAsync();
            var names = (await MailboxesAsync(db, sc, me)).ToDictionary(m => m.Id, m => m.Name);
            var entityNames = await EntityNamesAsync(db, new[] { draft.EntityId });
            return Results.Ok(new
            {
                draft = Payload(draft, names, entityNames, withBody: true),
                versions = versions.Select(v => new
                {
                    version = v.Version,
                    to = v.ToAddress,
                    to_name = v.ToName,
                    subject = v.Subject,
                    body = v.Body,
                    label = v.Label,
                    account_id = v.AccountId,
                    edited_by = v.EditedBy,
                    note = v.Note,
                    created_at = v.CreatedAt,
                }),
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability("chats.view", "chats.send");

        // ---- write one or many (never sends) -----------------------------------
        app.MapPost("/api/email-drafts", async (JsonElement body, AppDbContext db, ScopingService sc,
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
            // a label given once for the batch applies to every draft that names none
            var batchLabel = body.ValueKind == JsonValueKind.Object ? Str(body, "label") : null;
            var created = new List<EmailDraft>();
            var errors = new List<object>();
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var fields = ReadFields(item, batchLabel);
                if (fields.Error != null) { errors.Add(new { index = i, to = fields.To, detail = fields.Error }); continue; }
                var place = await PlaceAsync(db, sc, me, Str(item, "entity") ?? Str(body, "entity"),
                    IntOrNull(item, "account_id") ?? IntOrNull(body, "account_id"));
                if (place.Error != null) { errors.Add(new { index = i, to = fields.To, detail = place.Error }); continue; }

                var now = DateTime.UtcNow;
                var draft = new EmailDraft
                {
                    EntityId = place.EntityId,
                    AccountId = place.AccountId,
                    ToAddress = fields.To!,
                    ToName = fields.Name ?? "",
                    Subject = fields.Subject ?? "",
                    Body = fields.Body ?? "",
                    Label = fields.Label ?? "",
                    Status = EmailDraftStatus.Draft,
                    Version = 1,
                    CreatedBy = who,
                    CreatedSource = source,
                    UpdatedBy = who,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                db.EmailDrafts.Add(draft);
                created.Add(draft);
            }
            if (created.Count > 0)
            {
                await db.SaveChangesAsync();
                foreach (var d in created)
                {
                    AddVersion(db, d, who, "created");
                    AuditTrail.Add(db, "email_draft.created", $"email_draft:{d.Id}",
                        $"to {d.ToAddress}: {d.Subject}", entityId: d.EntityId);
                }
                await db.SaveChangesAsync();
            }
            var names = (await MailboxesAsync(db, sc, me)).ToDictionary(m => m.Id, m => m.Name);
            var entityNames = await EntityNamesAsync(db, created.Select(d => d.EntityId));
            return Results.Json(new
            {
                created = created.Select(d => Payload(d, names, entityNames, withBody: false)).ToList(),
                errors,
                // said out loud, because a caller may expect "created" to mean "sent"
                note = "Saved as drafts. Nothing is sent until a person approves them in the dashboard (Email drafts).",
            }, statusCode: created.Count == 0 ? 422 : 200);
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        // ---- edit -------------------------------------------------------------
        app.MapPatch("/api/email-drafts/{id:int}", async (int id, JsonElement body, AppDbContext db,
            ScopingService sc, ClaimsPrincipal me) =>
        {
            var draft = await Visible(db.EmailDrafts, db, sc, me, null)
                .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null);
            if (draft == null) return NotFound();
            if (!EmailDraftStatus.Editable(draft.Status))
                return Problem(409, "not_editable",
                    $"This draft is {draft.Status} — only a draft or a failed one can be changed.");

            var fields = ReadFields(body, null, partial: true, current: draft);
            if (fields.Error != null) return Problem(422, "invalid", fields.Error);
            int? accountId = draft.AccountId;
            var entityId = draft.EntityId;
            if (Has(body, "account_id") || Has(body, "entity"))
            {
                var place = await PlaceAsync(db, sc, me,
                    Has(body, "entity") ? Str(body, "entity") : null,
                    Has(body, "account_id") ? IntOrNull(body, "account_id") : draft.AccountId,
                    fallbackEntity: draft.EntityId);
                if (place.Error != null) return Problem(422, "invalid", place.Error);
                accountId = place.AccountId;
                entityId = place.EntityId;
            }

            var changed = fields.To != draft.ToAddress || (fields.Name ?? "") != draft.ToName
                          || (fields.Subject ?? "") != draft.Subject || (fields.Body ?? "") != draft.Body
                          || (fields.Label ?? "") != draft.Label || accountId != draft.AccountId
                          || entityId != draft.EntityId;
            if (!changed) return Results.Ok(await OneAsync(db, sc, me, draft));

            var who = me.Identity?.Name ?? "";
            var before = $"{draft.ToAddress} | {draft.Subject}";
            draft.ToAddress = fields.To!;
            draft.ToName = fields.Name ?? "";
            draft.Subject = fields.Subject ?? "";
            draft.Body = fields.Body ?? "";
            draft.Label = fields.Label ?? "";
            draft.AccountId = accountId;
            draft.EntityId = entityId;
            draft.Version += 1;
            draft.UpdatedBy = who;
            draft.UpdatedAt = DateTime.UtcNow;
            // a failed one that was edited is a draft again, ready to approve
            if (draft.Status == EmailDraftStatus.Failed) { draft.Status = EmailDraftStatus.Draft; draft.Error = ""; }
            AddVersion(db, draft, who, "edited");
            AuditTrail.Add(db, "email_draft.edited", $"email_draft:{draft.Id}",
                $"v{draft.Version}: {before} → {draft.ToAddress} | {draft.Subject}", entityId: draft.EntityId);
            await db.SaveChangesAsync();
            return Results.Ok(await OneAsync(db, sc, me, draft));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        // ---- delete / restore (soft) --------------------------------------------
        app.MapDelete("/api/email-drafts/{id:int}", async (int id, AppDbContext db, ScopingService sc,
            ClaimsPrincipal me) =>
        {
            var draft = await Visible(db.EmailDrafts, db, sc, me, null)
                .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null);
            if (draft == null) return NotFound();
            if (draft.Status == EmailDraftStatus.Queued)
                return Problem(409, "queued", "This one is waiting to go out — stop it first, then delete it.");
            draft.DeletedAt = DateTime.UtcNow;
            draft.DeletedBy = me.Identity?.Name ?? "";
            draft.UpdatedAt = DateTime.UtcNow;
            AuditTrail.Add(db, "email_draft.deleted", $"email_draft:{draft.Id}",
                $"to {draft.ToAddress}: {draft.Subject}", entityId: draft.EntityId);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, id = draft.Id, restorable = true });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        app.MapPost("/api/email-drafts/{id:int}/restore", async (int id, AppDbContext db, ScopingService sc,
            ClaimsPrincipal me) =>
        {
            var draft = await Visible(db.EmailDrafts, db, sc, me, null)
                .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt != null);
            if (draft == null) return NotFound();
            draft.DeletedAt = null;
            draft.DeletedBy = "";
            draft.UpdatedAt = DateTime.UtcNow;
            AuditTrail.Add(db, "email_draft.restored", $"email_draft:{draft.Id}",
                $"to {draft.ToAddress}: {draft.Subject}", entityId: draft.EntityId);
            await db.SaveChangesAsync();
            return Results.Ok(await OneAsync(db, sc, me, draft));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        // ---- revert to an earlier version (a NEW version) -------------------------
        app.MapPost("/api/email-drafts/{id:int}/revert", async (int id, JsonElement body, AppDbContext db,
            ScopingService sc, ClaimsPrincipal me) =>
        {
            var draft = await Visible(db.EmailDrafts, db, sc, me, null)
                .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null);
            if (draft == null) return NotFound();
            if (!EmailDraftStatus.Editable(draft.Status))
                return Problem(409, "not_editable",
                    $"This draft is {draft.Status} — only a draft or a failed one can be changed.");
            if (IntOrNull(body, "version") is not int version)
                return Problem(422, "invalid", "version is required.");
            var old = await db.EmailDraftVersions.AsNoTracking()
                .FirstOrDefaultAsync(v => v.DraftId == id && v.Version == version);
            if (old == null) return Problem(422, "invalid", $"This draft has no version {version}.");
            if (old.AccountId is int oa && !ShellScope.AccountAllowed(db, me, oa))
                return Problem(403, "out_of_scope", "That version's mailbox isn't one of yours.");

            var who = me.Identity?.Name ?? "";
            draft.ToAddress = old.ToAddress;
            draft.ToName = old.ToName;
            draft.Subject = old.Subject;
            draft.Body = old.Body;
            draft.Label = old.Label;
            draft.AccountId = old.AccountId;
            draft.Version += 1;
            draft.UpdatedBy = who;
            draft.UpdatedAt = DateTime.UtcNow;
            if (draft.Status == EmailDraftStatus.Failed) { draft.Status = EmailDraftStatus.Draft; draft.Error = ""; }
            AddVersion(db, draft, who, $"reverted to v{version}");
            AuditTrail.Add(db, "email_draft.reverted", $"email_draft:{draft.Id}",
                $"v{draft.Version} = copy of v{version}", entityId: draft.EntityId);
            await db.SaveChangesAsync();
            return Results.Ok(await OneAsync(db, sc, me, draft));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        // ---- stop one that was approved but hasn't gone yet -----------------------
        app.MapPost("/api/email-drafts/{id:int}/unqueue", async (int id, AppDbContext db, ScopingService sc,
            ClaimsPrincipal me) =>
        {
            var draft = await Visible(db.EmailDrafts, db, sc, me, null)
                .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null);
            if (draft == null) return NotFound();
            if (draft.Status != EmailDraftStatus.Queued || draft.JobId is not int jobId)
                return Problem(409, "not_queued", "This draft isn't waiting to go out.");
            // the same atomic claim the queue uses: only a job still QUEUED can be stopped
            var stopped = await db.OutboundJobs
                .Where(j => j.Id == jobId && j.Status == JobStatus.Queued)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.Status, JobStatus.Cancelled)
                    .SetProperty(j => j.LastError, "stopped from Email drafts")
                    .SetProperty(j => j.UpdatedAt, DateTime.UtcNow));
            if (stopped == 0)
                return Problem(409, "already_sending", "Too late — it is already on its way.");
            draft.Status = EmailDraftStatus.Draft;
            draft.JobId = null;
            draft.Error = "";
            draft.UpdatedAt = DateTime.UtcNow;
            AuditTrail.Add(db, "email_draft.unqueued", $"email_draft:{draft.Id}",
                $"to {draft.ToAddress}: stopped before sending", entityId: draft.EntityId);
            await db.SaveChangesAsync();
            return Results.Ok(await OneAsync(db, sc, me, draft));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        // ---- APPROVE AND SEND — a person in the dashboard, never a key or a tool ----
        app.MapPost("/api/email-drafts/approve", async (JsonElement body, AppDbContext db, ScopingService sc,
            ThreadStore store, ClaimsPrincipal me) =>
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
            foreach (var id in ids)
            {
                var r = await ApproveOneAsync(db, sc, store, me, id, who, slugs);
                if (r.Ok) queued++;
                results.Add(new { id, ok = r.Ok, status = r.Status, code = r.Code, detail = r.Detail });
            }
            if (queued > 0)
                AuditTrail.Add(db, "email_draft.approve_batch", "email_drafts",
                    $"{queued} of {ids.Count} approved and queued to send");
            await db.SaveChangesAsync();
            return Results.Ok(new
            {
                queued,
                refused = ids.Count - queued,
                results,
                note = queued > 0
                    ? "Queued. They go out one by one with the mailbox's pacing, so a batch takes a few minutes."
                    : "Nothing was queued.",
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");
    }

    // =========================================================================
    // approving one
    // =========================================================================

    private sealed record ApproveResult(bool Ok, string Status, string Code, string Detail);

    private static async Task<ApproveResult> ApproveOneAsync(AppDbContext db, ScopingService sc,
        ThreadStore store, ClaimsPrincipal me, int id, string who, Dictionary<int, string> slugs)
    {
        ApproveResult No(string status, string code, string detail) => new(false, status, code, detail);

        var draft = await Visible(db.EmailDrafts, db, sc, me, null)
            .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null);
        if (draft == null) return No("", "not_found", "No such draft.");
        if (!EmailDraftStatus.Editable(draft.Status))
            return No(draft.Status, "not_a_draft", $"It is already {draft.Status}.");
        if (!LooksLikeEmail(draft.ToAddress))
            return No(draft.Status, "bad_recipient", "The address doesn't look like an email address.");
        if (draft.Body.Trim().Length == 0)
            return No(draft.Status, "empty", "The message is empty.");
        if (draft.AccountId is int aid && !ShellScope.AccountAllowed(db, me, aid))
            return No(draft.Status, "out_of_scope", "That mailbox isn't one of yours — ask a manager for access.");

        string? slug = null;
        if (draft.EntityId is int eid)
        {
            if (!slugs.TryGetValue(eid, out slug))
                slugs[eid] = slug = await db.Entities.AsNoTracking().Where(e => e.Id == eid)
                    .Select(e => e.Slug).FirstOrDefaultAsync() ?? "";
            if (slug.Length == 0) slug = null;
        }

        ThreadOpen.Result opened;
        try
        {
            opened = await ThreadOpen.FindOrOpenAsync(db, store, sc, me, Channels.Email,
                draft.ToAddress.Trim().ToLowerInvariant(), entity: slug,
                name: draft.ToName.Length > 0 ? draft.ToName : null);
        }
        catch (Exception ex)
        {
            return No(draft.Status, "conversation", $"Couldn't open the conversation: {ex.Message}");
        }
        if (!opened.Ok)
            return No(draft.Status, "conversation", opened.Pick == ThreadResolver.Outcome.Ambiguous
                ? "This address has a conversation in more than one of your companies — set the draft's company."
                : "Couldn't open a conversation with this address in your scope.");
        var thread = opened.Thread!;
        if (!ThreadAccessFilter.InScope(db, sc, me, thread))
            return No(draft.Status, "out_of_scope", "That conversation is outside your scope.");
        if (thread.OptedOut)
            return No(draft.Status, "opted_out",
                "This address asked not to be emailed (STOP / unsubscribe), so it won't be sent.");

        var route = new Routing(db, sc).ForThread(thread, RouteNeed.For(Channels.Email),
            preferredAccountId: draft.AccountId, apply: false);
        if (!route.Ok) return No(draft.Status, "no_mailbox", route.Error ?? "No mailbox can send this.");

        var now = DateTime.UtcNow;
        var payload = new Dictionary<string, object?>
        {
            ["text"] = draft.Body,
            ["subject"] = draft.Subject,
            [ThreadStore.JobThreadKey] = thread.Id,
            [EmailDraftOutcomes.PayloadKey] = draft.Id,
            ["source"] = "agent",
            ["approved_by"] = who,
        };
        // a draft that names its mailbox keeps it (routing still refuses a down one)
        if (draft.AccountId is int pinned) payload["account_id"] = pinned;
        var job = new OutboundJob
        {
            Channel = Channels.Email,
            Kind = JobKind.Text,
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

        draft.Status = EmailDraftStatus.Queued;
        draft.JobId = job.Id;
        draft.ThreadId = thread.Id;
        draft.Error = "";
        draft.ApprovedBy = who;
        draft.ApprovedAt = now;
        draft.UpdatedAt = now;
        AuditTrail.Add(db, "email_draft.approved", $"email_draft:{draft.Id}",
            $"v{draft.Version} to {draft.ToAddress}: {draft.Subject} (job #{job.Id})", entityId: draft.EntityId);
        await db.SaveChangesAsync();
        return new ApproveResult(true, EmailDraftStatus.Queued, "queued", "Queued to send.");
    }

    // =========================================================================
    // helpers
    // =========================================================================

    /// <summary>What this caller may see: drafts of the conversations they may see — the
    /// organization-wide ones plus their entities' subtrees (everything when unbound).</summary>
    private static IQueryable<EmailDraft> Visible(IQueryable<EmailDraft> q, AppDbContext db, ScopingService sc,
        ClaimsPrincipal me, int? picked)
    {
        var ids = ShellScope.ThreadEntityIds(db, sc, me, picked);
        return ids == null ? q : q.Where(d => d.EntityId == null || ids.Contains(d.EntityId.Value));
    }

    /// <summary>
    /// A queued draft whose job ended without the queue settling it (the job was
    /// cancelled in bulk by an opt-out, say) takes the job's outcome now.
    /// </summary>
    private static async Task ReconcileAsync(AppDbContext db, IQueryable<EmailDraft> scope)
    {
        try
        {
            var stuck = await scope.Where(d => d.Status == EmailDraftStatus.Queued && d.DeletedAt == null)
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
                    var draft = await db.EmailDrafts.FirstAsync(d => d.Id == s.Id);
                    draft.Status = EmailDraftStatus.Failed;
                    draft.Error = "Its place in the send queue was removed.";
                    draft.UpdatedAt = DateTime.UtcNow;
                    changed = true;
                    continue;
                }
                if (job.Status is JobStatus.Queued or "sending") continue;
                EmailDraftOutcomes.Settle(db, job, job.Status, job.SentMessageId, job.LastError);
                changed = true;
            }
            if (changed) await db.SaveChangesAsync();
        }
        catch { /* a read never fails on bookkeeping */ }
    }

    private sealed record Mailbox(int Id, string Name, string From, int? EntityId);

    /// <summary>The email accounts this caller may send from.</summary>
    private static async Task<List<Mailbox>> MailboxesAsync(AppDbContext db, ScopingService sc, ClaimsPrincipal me)
    {
        var q = db.ChannelAccounts.AsNoTracking().Where(a => a.Channel == Channels.Email);
        if (ShellScope.BoundInheritedIds(db, sc, me) is List<int> usable)
            q = q.Where(a => a.EntityId == null || usable.Contains(a.EntityId.Value));
        if (ShellScope.ChannelAccountIds(db, me) is List<int> mine)
            q = q.Where(a => mine.Contains(a.Id));
        var rows = await q.OrderBy(a => a.Id).ToListAsync();
        return rows.Select(a => new Mailbox(a.Id, a.Name,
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
    /// else the mailbox's, else the caller's own when they are bound to exactly one,
    /// else organization-wide. A named mailbox must be an email account the caller may use.
    /// </summary>
    private static async Task<Placement> PlaceAsync(AppDbContext db, ScopingService sc, ClaimsPrincipal me,
        string? entity, int? accountId, int? fallbackEntity = null)
    {
        ChannelAccount? account = null;
        if (accountId is int aid)
        {
            account = await db.ChannelAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == aid);
            if (account == null || account.Channel != Channels.Email)
                return new(null, null, "account_id must be one of your email mailboxes.");
            if (!ShellScope.AccountAllowed(db, me, aid))
                return new(null, null, "That mailbox isn't one of yours — ask a manager for access.");
            if (ShellScope.BoundInheritedIds(db, sc, me) is List<int> usable
                && account.EntityId is int ae && !usable.Contains(ae))
                return new(null, null, "That mailbox belongs to a company outside your scope.");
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

        // a mailbox from another company would send this company's mail
        if (account?.EntityId is int accountEntity && entityId is int e
            && !ScopingService.SameCompanyOrShared(sc.CompanyOf(e), sc.CompanyOf(accountEntity)))
            return new(null, null, "That mailbox belongs to another company than the draft.");
        return new(entityId, account?.Id, null);
    }

    private sealed record Fields(string? To, string? Name, string? Subject, string? Body, string? Label, string? Error);

    private static Fields ReadFields(JsonElement item, string? batchLabel, bool partial = false,
        EmailDraft? current = null)
    {
        string? Pick(string key, string? existing) =>
            partial && !Has(item, key) ? existing : Str(item, key);

        var to = (Pick("to", current?.ToAddress) ?? "").Trim();
        var name = (Pick("to_name", current?.ToName) ?? "").Trim();
        var subject = (Pick("subject", current?.Subject) ?? "").Trim();
        var body = (Pick("body", current?.Body) ?? "").Replace("\r\n", "\n");
        var label = (Pick("label", current?.Label) ?? (partial ? null : batchLabel) ?? "").Trim();

        string? error = null;
        if (!LooksLikeEmail(to)) error = "to must be one email address.";
        else if (subject.Length == 0) error = "subject is required.";
        else if (subject.Length > MaxSubject) error = $"subject is longer than {MaxSubject} characters.";
        else if (body.Trim().Length == 0) error = "body is required.";
        else if (body.Length > MaxBody) error = $"body is longer than {MaxBody} characters.";
        else if (label.Length > MaxLabel) error = $"label is longer than {MaxLabel} characters.";
        else if (name.Length > MaxName) error = $"to_name is longer than {MaxName} characters.";
        return new Fields(to, name, subject, body, label, error);
    }

    /// <summary>One address, no display name, no list: the draft goes to exactly one person.</summary>
    internal static bool LooksLikeEmail(string? s)
    {
        s = (s ?? "").Trim();
        if (s.Length is < 3 or > 254 || s.Any(c => char.IsWhiteSpace(c) || c is ',' or ';' or '<' or '>')) return false;
        var at = s.IndexOf('@');
        return at > 0 && at == s.LastIndexOf('@') && s.IndexOf('.', at) > at + 1 && !s.EndsWith('.');
    }

    private static void AddVersion(AppDbContext db, EmailDraft d, string who, string note) =>
        db.EmailDraftVersions.Add(new EmailDraftVersion
        {
            DraftId = d.Id,
            Version = d.Version,
            ToAddress = d.ToAddress,
            ToName = d.ToName,
            Subject = d.Subject,
            Body = d.Body,
            Label = d.Label,
            AccountId = d.AccountId,
            EditedBy = who,
            Note = note,
            CreatedAt = DateTime.UtcNow,
        });

    private static async Task<object> OneAsync(AppDbContext db, ScopingService sc, ClaimsPrincipal me, EmailDraft d)
    {
        var names = (await MailboxesAsync(db, sc, me)).ToDictionary(m => m.Id, m => m.Name);
        var entityNames = await EntityNamesAsync(db, new[] { d.EntityId });
        return new { draft = Payload(d, names, entityNames, withBody: true) };
    }

    private static object Payload(EmailDraft d, Dictionary<int, string> mailboxes, Dictionary<int, string> entities,
        bool withBody) => new
    {
        id = d.Id,
        to = d.ToAddress,
        to_name = d.ToName,
        subject = d.Subject,
        // the list carries a preview; the full text comes with GET /{id}
        body = withBody ? d.Body : null,
        preview = d.Body.Length > 160 ? d.Body[..160] + "…" : d.Body,
        label = d.Label,
        status = d.Status,
        error = d.Error,
        version = d.Version,
        account_id = d.AccountId,
        mailbox = d.AccountId is int a ? mailboxes.GetValueOrDefault(a) : null,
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
        chat_url = d.ThreadId != null ? $"/chats?thread=email:{d.ToAddress.ToLowerInvariant()}" : null,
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
