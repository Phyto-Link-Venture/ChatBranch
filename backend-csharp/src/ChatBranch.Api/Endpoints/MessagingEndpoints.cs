using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ChatBranch.Api.Auth;
using ChatBranch.Data;
using ChatBranch.Data.Ai;
using ChatBranch.Data.Stores;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;
using Thread = ChatBranch.Domain.Thread;

namespace ChatBranch.Api.Endpoints;

/// <summary>
/// The email + social side of the unified inbox — everything under
/// <c>/api/messaging/</c> that the /chats page, the dashboard tiles and the
/// contact page call. Ported endpoint for endpoint from
/// <c>backend/messaging/views.py</c> (+ <c>store.py</c> / <c>timeline.py</c>,
/// whose dict shapes ARE the wire contract).
///
/// Three rules hold everywhere here:
///   * WIRE FORMAT IS snake_case — these payloads are built inline, NOT through
///     the camelCase <c>Dtos</c> mappers, because the Next.js frontend consumes
///     Django's exact keys (wa_id/key, ai_enabled, last_ts, contact_id…).
///   * SANDBOX-SAFE — with zero credentials every endpoint still answers.
///     Outbound messages store locally with status "sandbox" (no SMTP/Meta/
///     Telegram transport is ported yet), exactly as the Django app behaves
///     with an unconfigured channel. Nothing here may 500.
///   * The messaging channels SHARE crm.Thread/crm.Message with WhatsApp — the
///     <c>channel</c> column is the only separator, so the thread list excludes
///     "whatsapp" while identity linking and the merged contact view are
///     deliberately channel-agnostic.
///
/// Auth mirrors Django: every endpoint needs a bearer role except
/// <c>status</c> (and the webhooks, which live in WebhooksEndpoints).
/// </summary>
public static class MessagingEndpoints
{
    // Django messaging/views.VALID_CHANNELS = ("email",) + msg_config.SOCIAL_CHANNELS
    private static readonly string[] ValidChannels =
        { Channels.Email, Channels.Facebook, Channels.Instagram, Channels.Telegram,
          // LINE, Viber, SMS, WeChat, TikTok, Douyin, Zalo (ChatBranch.Data.Channels.MoreChannels)
          Channels.Line, Channels.Viber, Channels.Sms, Channels.WeChat, Channels.TikTok, Channels.Douyin,
          Channels.Zalo };

    private static readonly string[] ValidStatuses =
        { ThreadStatus.Open, ThreadStatus.Pending, ThreadStatus.Snoozed, ThreadStatus.Resolved };

    public static void MapMessagingEndpoints(this IEndpointRouteBuilder app)
    {
        MapStatusAndPeople(app);
        MapContacts(app);
        MapThreads(app);
        MapThreadActions(app);
        MapEngagementAndTimeline(app);
    }

    // =========================================================================
    // helpers
    // =========================================================================

    /// <summary>
    /// ISO-8601 with an explicit Z. Every timestamp we store is written as
    /// <c>DateTime.UtcNow</c>, but SQLite hands them back with Kind=Unspecified
    /// — formatting those raw would make the browser read UTC as local time and
    /// shift every "5m ago" in the inbox.
    /// </summary>
    private static string Iso(DateTime dt) =>
        DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToString("o");

    private static string Digits(string? raw) => Regex.Replace(raw ?? "", @"\D", "");

    private static string Env(string name) =>
        (Environment.GetEnvironmentVariable(name) ?? "").Trim();

    /// <summary>Setting row (dashboard) wins; else the .env var; else "".</summary>
    private static string StrOverEnv(ScopingService sc, string key, string env)
    {
        var v = sc.SettingValue(key);
        return !string.IsNullOrWhiteSpace(v) ? v.Trim() : Env(env);
    }

    // ---- request-body reading (same idiom as VoiceMessagingEndpoints) -------

    private static bool HasKey(Dictionary<string, JsonElement>? body, string key) =>
        body != null && body.ContainsKey(key);

    private static string? Str(Dictionary<string, JsonElement>? body, string key)
    {
        if (body == null || !body.TryGetValue(key, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString() ?? "",
            JsonValueKind.Number => el.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    private static bool BoolOf(Dictionary<string, JsonElement>? body, string key, bool dflt)
    {
        if (body == null || !body.TryGetValue(key, out var el)) return dflt;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => el.GetString() is "true" or "True" or "1",
            JsonValueKind.Number => el.TryGetInt32(out var n) && n != 0,
            _ => dflt,
        };
    }

    /// <summary>The int at <paramref name="key"/>, or null when absent/JSON null/not a number.</summary>
    private static int? IntOrNull(Dictionary<string, JsonElement>? body, string key)
    {
        if (body == null || !body.TryGetValue(key, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)) return n;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var s)) return s;
        return null;
    }

    private static void Audit(AppDbContext db, ClaimsPrincipal me, HttpContext ctx,
        string action, string target, string detail = "")
    {
        try
        {
            db.AuditLogs.Add(new AuditLog
            {
                Actor = me.Identity?.Name ?? "system",
                Action = action,
                Target = target,
                Detail = detail.Length > 200 ? detail[..200] : detail,
                Ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "",
                CreatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
        }
        catch { /* an audit failure must never fail the operation itself */ }
    }

    // ---- payload builders (store.py `_serialize*`, key for key) -------------

    /// <summary>store._serialize_message. <paramref name="accountName"/> powers "via &lt;account&gt;".</summary>
    private static Dictionary<string, object?> MessagePayload(Message m, string channel,
        string? accountName)
    {
        var outv = new Dictionary<string, object?>
        {
            ["id"] = string.IsNullOrEmpty(m.ExternalId) ? $"db-{m.Id}" : m.ExternalId,
            ["pk"] = m.Id, // the database id (AI feedback thumbs key on it, like the WhatsApp payload)
            ["dir"] = m.Direction,
            ["text"] = m.Text,
            ["ts"] = Iso(m.CreatedAt),
            ["status"] = m.Status,
            ["source"] = m.Source,
            ["private"] = m.Private,
        };
        // what a voice note said (speech-to-text, Ai/Voice/VoiceTranscriber.cs)
        if (!string.IsNullOrEmpty(m.Transcript)) outv["transcript"] = m.Transcript;
        if (m.AccountId is int accountId)
        {
            outv["account_id"] = accountId.ToString();
            outv["account_name"] = accountName ?? "";
        }
        if (!string.IsNullOrEmpty(m.MediaPath))
            outv["media"] = MediaStreamLinks.Payload(m, channel);
        // a group message's author {id, name, phone} (Channels/GroupChats.cs)
        if (ChatBranch.Data.Channels.GroupChats.SenderPayload(m) is { } who) outv["sender"] = who;
        return outv;
    }

    /// <summary>store._serialize — the full thread the chat pane renders.</summary>
    private static Dictionary<string, object?> ThreadPayload(AppDbContext db, Thread t, MessagePage page)
    {
        var payload = ThreadFields(db, t, page.Messages);
        // an older page exists: the dashboard offers "load earlier messages" (?before=<oldest pk>)
        payload["has_more"] = page.HasMore;
        AiControlsEndpoints.AddAiFields(payload, db, new ScopingService(db), t); // ai_enabled + reason + handover
        // Meta's messaging window on a LIVE Messenger / Instagram page (every
        // other messaging channel, and a sandbox page, reads as open). Asked of the
        // whole thread, not the page: an older page must not move the window.
        var lastIn = db.Messages.AsNoTracking()
            .Where(m => m.ThreadId == t.Id && m.Direction == MessageDirection.In)
            .Max(m => (DateTime?)m.CreatedAt);
        var account = t.Account ?? (t.AccountId is int aid ? db.ChannelAccounts.Find(aid) : null);
        foreach (var (k, v) in ChatBranch.Data.Channels.SocialWindow.Fields(
                     ChatBranch.Data.Channels.SocialWindow.Live(account, t.Channel), lastIn, DateTime.UtcNow))
            payload[k] = v;
        // WeChat / Zalo / TikTok / Douyin: their own reply windows (ChannelWindow)
        if (ChatBranch.Data.Channels.ChannelWindow.Applies(t.Channel))
            foreach (var (k, v) in ChatBranch.Data.Channels.ChannelWindow.Fields(t.Channel,
                         ChatBranch.Data.Channels.ChannelWindow.Live(account, t.Channel), lastIn, DateTime.UtcNow))
                payload[k] = v;
        return payload;
    }

    /// <summary>The thread's bubbles with their quotes + reactions (<see cref="MessageExtras"/>).</summary>
    private static List<Dictionary<string, object?>> Bubbles(AppDbContext db, Thread t, List<Message> messages)
    {
        var rows = messages.Select(m => MessagePayload(m, t.Channel, m.Account?.Name ?? t.Account?.Name)).ToList();
        MessageExtras.Decorate(db, messages, rows);
        return rows;
    }

    private static Dictionary<string, object?> ThreadFields(AppDbContext db, Thread t, List<Message> messages) =>
        new Dictionary<string, object?>()
        {
            ["key"] = t.Key,
            ["channel"] = t.Channel,
            // the conversation's identity: a customer has one per company, so channel + key is
            // not unique — thread_id is, and company says whose it is
            ["thread_id"] = t.Id,
            ["company"] = ThreadCompanyPayload(db, t),
            ["address"] = string.IsNullOrEmpty(t.Address) ? t.Key : t.Address,
            ["name"] = string.IsNullOrEmpty(t.Name) ? t.Key : t.Name,
            // a group conversation (Channels/GroupChats.cs): several people, no contact
            ["is_group"] = ChatBranch.Data.Channels.GroupChats.IsGroup(t),
            // ai_enabled (the EFFECTIVE rule the auto-reply gate applies), ai_reason,
            // ai_rule, ai_forced and handover are added by ThreadPayload
            ["opted_out"] = t.OptedOut,
            ["status"] = t.Status,
            ["assignee"] = t.Assignee,
            ["team_id"] = t.TeamId,
            ["labels"] = t.Labels ?? new List<string>(),
            ["contact_id"] = t.ContactId,
            ["contact_name"] = t.ContactId != null ? t.Contact?.Name ?? "" : "",
            ["messages"] = Bubbles(db, t, messages),
            ["created"] = Iso(t.CreatedAt),
            ["updated"] = Iso(t.UpdatedAt),
        };

    /// <summary>{id, name} of the conversation's company (null = unattributed).</summary>
    internal static Dictionary<string, object?>? ThreadCompanyPayload(AppDbContext db, Thread t)
    {
        var company = new ScopingService(db).ThreadCompany(t);
        if (company is not int c) return null;
        var name = db.Entities.AsNoTracking().Where(e => e.Id == c).Select(e => e.Name).FirstOrDefault() ?? "";
        return new Dictionary<string, object?> { ["id"] = c, ["name"] = name };
    }

    /// <summary>Load a thread's messages oldest→newest (crm.Message Meta.ordering).</summary>
    /// <summary>One page of a thread's messages, chronological, and whether an older page exists.</summary>
    private sealed record MessagePage(List<Message> Messages, bool HasMore);

    // The thread view's page size: the newest 50, like the WhatsApp thread. A long
    // email thread (1,000+ messages) sent whole on every live refresh made the
    // dashboard crawl, on phones above all.
    private const int PageDefault = 50;
    private const int PageMax = 500;
    // private notes a page may carry beyond its real messages (a chat that is nearly all notes)
    internal const int NotesPerPageMax = 500;

    /// <summary>
    /// The newest <paramref name="limit"/> messages, or with <paramref name="before"/>
    /// (a message pk) the ones just older than it, in the thread's (created, id) order.
    /// </summary>
    private static MessagePage MessagesOf(AppDbContext db, int threadId, int? limit = null, int? before = null)
    {
        var take = Math.Clamp(limit ?? PageDefault, 1, PageMax);
        IQueryable<Message> q = db.Messages.AsNoTracking().Include(m => m.Account).Where(m => m.ThreadId == threadId);
        if (before is int b)
        {
            var at = db.Messages.AsNoTracking().Where(m => m.Id == b && m.ThreadId == threadId)
                .Select(m => (DateTime?)m.CreatedAt).FirstOrDefault();
            q = at is DateTime c
                ? q.Where(m => m.CreatedAt < c || (m.CreatedAt == c && m.Id < b))
                : q.Where(m => m.Id < b);
        }
        // Only real messages count toward the page: private notes in the same span ride
        // along, so a chat full of notes still shows `take` messages a page. Take one
        // extra to learn whether an older page exists, then back to chronological.
        var real = q.Where(m => !m.Private).OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Select(m => new { m.Id, m.CreatedAt }).Take(take + 1).ToList();
        var hasMore = real.Count > take;
        var span = q;
        if (hasMore)
        {
            var edge = real[take - 1];
            span = q.Where(m => m.CreatedAt > edge.CreatedAt || (m.CreatedAt == edge.CreatedAt && m.Id >= edge.Id));
        }
        var cap = take + NotesPerPageMax;
        var newest = span.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).Take(cap + 1).ToList();
        if (newest.Count > cap) { hasMore = true; newest = newest.Take(cap).ToList(); }
        newest.Reverse();
        return new MessagePage(newest, hasMore);
    }

    /// <summary>The inbox's read rule for one conversation (entity scope; unassigned = everyone's).</summary>
    private static Func<Thread, bool> ThreadFilter(AppDbContext db, ScopingService sc, ClaimsPrincipal me)
    {
        var ids = ShellScope.ThreadEntityIds(db, sc, me, null);
        var access = ShellScope.Access(db, me);
        return t => ShellScope.ThreadVisible(t.EntityId, t.Channel, t.AccountId, ids, access);
    }

    private static Task<bool> ContactVisibleAsync(AppDbContext db, ScopingService sc, ClaimsPrincipal me, int id) =>
        ContactsEndpoints.ScopeContacts(db.Contacts.AsNoTracking(), me, db, sc).AnyAsync(c => c.Id == id);


    // =========================================================================
    // 1. status + agents
    // =========================================================================

    private static void MapStatusAndPeople(IEndpointRouteBuilder app)
    {
        // GET /api/messaging/status — per-channel gating for the composer.
        // OPEN, like Django's messaging/views.status: the chats page reads it
        // beside whatsapp/status and it exposes no secrets, only booleans.
        app.MapGet("/api/messaging/status", async (AppDbContext db, ScopingService sc) =>
        {
            try
            {
                // Global SMTP fallback (msg_config.email_configured) OR any
                // configured per-mailbox ChannelAccount.
                var smtpHost = StrOverEnv(sc, "smtp_host", "SMTP_HOST");
                var smtpFrom = StrOverEnv(sc, "smtp_from", "SMTP_FROM");
                var smtpUser = StrOverEnv(sc, "smtp_username", "SMTP_USERNAME");
                var smtpPass = StrOverEnv(sc, "smtp_password", "SMTP_PASSWORD");
                var imapHost = StrOverEnv(sc, "imap_host", "IMAP_HOST");

                var emailAccounts = await db.ChannelAccounts.AsNoTracking()
                    .Where(a => a.Channel == Channels.Email).ToListAsync();
                var anyMailbox = emailAccounts.Any(a => EmailAccountConfigured(a.Config));

                var socialTokens = await db.ChannelAccounts.AsNoTracking()
                    .Where(a => a.AccessToken != "")
                    .Select(a => a.Channel).ToListAsync();

                var status = new Dictionary<string, object?>
                {
                    ["email_configured"] = (smtpHost.Length > 0 && smtpFrom.Length > 0) || anyMailbox,
                    // the default mailbox, or any account mailbox with IMAP (its own or the default host)
                    ["imap_configured"] = (imapHost.Length > 0 && smtpUser.Length > 0 && smtpPass.Length > 0)
                        || emailAccounts.Any(a => EmailAccountConfigured(a.Config)
                            && ChatBranch.Data.Channels.EmailConfig.ForAccount(a, sc).ImapConfigured),
                    ["facebook_configured"] = socialTokens.Contains(Channels.Facebook),
                    ["instagram_configured"] = socialTokens.Contains(Channels.Instagram),
                    ["telegram_configured"] = socialTokens.Contains(Channels.Telegram),
                    ["ai_available"] = AiAvailable(sc),
                };
                // line_configured, viber_configured, sms_configured, wechat_configured…
                var more = await db.ChannelAccounts.AsNoTracking()
                    .Where(a => ChatBranch.Data.Channels.MoreChannels.All.Contains(a.Channel)).ToListAsync();
                foreach (var ch in ChatBranch.Data.Channels.MoreChannels.All)
                    status[$"{ch}_configured"] = more.Any(a => a.Channel == ch
                                                             && ChatBranch.Data.Channels.MoreChannels.Configured(a));
                return Results.Ok(status);
            }
            catch
            {
                // Sandbox floor: the composer must still render, so answer
                // "nothing configured" rather than failing the whole page.
                return Results.Ok(new Dictionary<string, object?>
                {
                    ["email_configured"] = false,
                    ["imap_configured"] = false,
                    ["facebook_configured"] = false,
                    ["instagram_configured"] = false,
                    ["telegram_configured"] = false,
                    ["ai_available"] = false,
                });
            }
        }).AllowAnonymous();

        // GET /api/messaging/agents — the assignee dropdown. Any authenticated
        // caller: the list carries no secrets, just names (the /api/auth/users
        // admin endpoint is the gated one).
        // ?channel=&key= narrows it to the people who may own THAT conversation
        // (Assignees.EligibleAsync), its team's members first.
        app.MapGet("/api/messaging/agents", async (string? channel, string? key, AppDbContext db,
            ScopingService sc, ClaimsPrincipal me, HttpContext ctx) =>
        {
            Thread? thread = null;
            if (!string.IsNullOrWhiteSpace(channel) && !string.IsNullOrWhiteSpace(key))
            {
                // the ONE conversation the caller means (thread_id / company when several)
                var pick = await ThreadResolver.ForRequestAsync(ctx, channel.Trim(), key.Trim());
                if (ThreadResolver.Refusal(pick) is { } refused) return refused;
                thread = await ThreadResolver.LoadAsync(ctx, channel.Trim(), key.Trim());
                if (thread == null)
                    return Results.Json(new { detail = "Thread not found." }, statusCode: 404);
            }
            var rows = (await Assignees.EligibleAsync(db, sc, me, thread))
                .Select(p => new { p.Username, p.Role, p.InTeam }).ToList();
            return Results.Ok(new
            {
                agents = rows.Select(r => new Dictionary<string, object?>
                {
                    ["username"] = r.Username,
                    // AppUser carries no first/last name — Django falls back to
                    // the username for exactly that case.
                    ["name"] = r.Username,
                    ["role"] = r.Role,
                    ["in_team"] = r.InTeam,
                }),
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.view");
    }

    /// <summary>msg_config.email_account_configured — SMTP host + login present.</summary>
    private static bool EmailAccountConfigured(Dictionary<string, object?>? cfg)
    {
        if (cfg == null) return false;
        string V(string k) => cfg.TryGetValue(k, out var v) && v != null
            ? (v is JsonElement el
                ? el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : el.ToString()
                : v.ToString() ?? "")
            : "";
        return V("host").Length > 0 && V("username").Length > 0 && V("password").Length > 0;
    }

    /// <summary>wa_config.ai_available — any chat provider key, Setting row or .env.</summary>
    private static bool AiAvailable(ScopingService sc) =>
        StrOverEnv(sc, "openrouter_api_key", "OPENROUTER_API_KEY").Length > 0 ||
        StrOverEnv(sc, "openai_api_key", "OPENAI_API_KEY").Length > 0 ||
        StrOverEnv(sc, "ilmu_api_key", "ILMU_API_KEY").Length > 0 ||
        StrOverEnv(sc, "google_api_key", "GOOGLE_API_KEY").Length > 0;

    // =========================================================================
    // 2. contacts — link picker, vCard export, merged conversation
    // =========================================================================

    private static void MapContacts(IEndpointRouteBuilder app)
    {
        // GET /api/messaging/contacts — the "Link to a contact" picker.
        app.MapGet("/api/messaging/contacts", async (AppDbContext db, ScopingService sc, ClaimsPrincipal me) =>
        {
            // the caller's own contacts only (the contacts rule: tenant, then assigned entities)
            var rows = await ContactsEndpoints.ScopeContacts(db.Contacts.AsNoTracking(), me, db, sc).OrderBy(c => c.Name)
                .Select(c => new { c.Id, c.Name, c.Phone, c.Email }).ToListAsync();
            return Results.Ok(new
            {
                contacts = rows.Select(c => new Dictionary<string, object?>
                {
                    ["id"] = c.Id, ["name"] = c.Name, ["phone"] = c.Phone, ["email"] = c.Email,
                }),
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability("chats.view", "contacts.view");

        // GET /api/messaging/contacts/vcard — every contact as a .vcf download.
        // Address-book contacts are exempt from WhatsApp's cold-contact (463
        // reach-out) restriction, so importing this on a paired Baileys phone is
        // what makes reminders deliver.
        app.MapGet("/api/messaging/contacts/vcard", async (AppDbContext db, ScopingService sc, HttpContext ctx,
            ClaimsPrincipal me) =>
        {
            var rows = await ContactsEndpoints.ScopeContacts(db.Contacts.AsNoTracking(), me, db, sc)
                .Where(c => c.Phone != "")
                .OrderBy(c => c.Name).Select(c => new { c.Name, c.Phone, c.Email }).ToListAsync();
            var sb = new StringBuilder();
            foreach (var c in rows)
            {
                sb.Append("BEGIN:VCARD\r\nVERSION:3.0\r\n");
                sb.Append($"FN:{c.Name}\r\n");
                sb.Append($"N:{c.Name};;;;\r\n");
                sb.Append($"TEL;TYPE=CELL:+{Digits(c.Phone)}\r\n");
                if (!string.IsNullOrEmpty(c.Email)) sb.Append($"EMAIL:{c.Email}\r\n");
                sb.Append("END:VCARD\r\n");
            }
            Audit(db, me, ctx, "contacts.vcard_export", "", $"{rows.Count} contacts");
            ctx.Response.Headers.ContentDisposition = "attachment; filename=\"contacts.vcf\"";
            return Results.Text(sb.ToString(), "text/vcard; charset=utf-8");
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability("contacts.manage", "channels.manage");

        // GET /api/messaging/contacts/{id}/conversation — the combined view:
        // every message to/from this contact across EVERY channel (WhatsApp
        // included), oldest first, each annotated with its channel + thread key.
        app.MapGet("/api/messaging/contacts/{id:int}/conversation",
            async (int id, int? limit, string? company, AppDbContext db, ScopingService sc, ClaimsPrincipal me) =>
        {
            var contact = await ContactsEndpoints.ScopeContacts(db.Contacts.AsNoTracking(), me, db, sc)
                .FirstOrDefaultAsync(c => c.Id == id);
            if (contact == null)
                return Results.Json(new { detail = "Contact not found." }, statusCode: 404);

            var canSee = ThreadFilter(db, sc, me);
            var threads = (await db.Threads.AsNoTracking().Where(t => t.ContactId == id)
                .OrderBy(t => t.Channel).ThenBy(t => t.Key).ToListAsync()).Where(canSee).ToList();
            // ?company= (id / slug, or none): only that company's conversations — the chat's
            // merged view never mixes two companies' conversations with one customer
            if (!string.IsNullOrWhiteSpace(company))
            {
                var (unknown, companyId) = await ThreadResolver.CompanyIdAsync(db, sc, company);
                if (unknown) return Results.Json(new { detail = "Unknown company." }, statusCode: 404);
                threads = threads.Where(t => sc.ThreadCompany(t) == companyId).ToList();
            }
            var take = Math.Max(1, Math.Min(limit ?? 200, 1000));
            var threadIds = threads.Select(t => t.Id).ToList();

            // newest `take`, then flipped back into chronological order
            var newest = await db.Messages.AsNoTracking().Include(m => m.Account)
                .Where(m => threadIds.Contains(m.ThreadId))
                .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
                .Take(take).ToListAsync();
            newest.Reverse();

            var byId = threads.ToDictionary(t => t.Id);
            var messages = new List<Dictionary<string, object?>>();
            foreach (var m in newest)
            {
                if (!byId.TryGetValue(m.ThreadId, out var thread)) continue;
                var row = MessagePayload(m, thread.Channel, m.Account?.Name);
                row["channel"] = thread.Channel;
                row["key"] = thread.Key;
                row["thread_id"] = thread.Id;   // one conversation per company: channel + key is not unique
                messages.Add(row);
            }

            return Results.Ok(new Dictionary<string, object?>
            {
                ["contact"] = new Dictionary<string, object?>
                {
                    ["id"] = contact.Id, ["name"] = contact.Name,
                    ["phone"] = contact.Phone, ["email"] = contact.Email,
                },
                ["channels"] = threads.Select(t => new Dictionary<string, object?>
                {
                    ["channel"] = t.Channel, ["key"] = t.Key, ["thread_id"] = t.Id,
                    ["name"] = string.IsNullOrEmpty(t.Name) ? t.Key : t.Name,
                }).ToList(),
                ["messages"] = messages,
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability("chats.view", "contacts.view");
    }

    // =========================================================================
    // 3. threads — list, open, detail
    // =========================================================================

    private static void MapThreads(IEndpointRouteBuilder app)
    {
        // GET /api/messaging/threads?entity= — every NON-WhatsApp thread.
        // scope_owned + include_unassigned: an outlet sees its own chats plus
        // the untagged ones somebody still has to answer.
        app.MapGet("/api/messaging/threads", async (string? entity, AppDbContext db,
            ScopingService sc, ClaimsPrincipal me) =>
        {
            var entityId = await InboxEndpoints.EntityId(db, entity);
            IQueryable<Thread> q = db.Threads.AsNoTracking().Include(t => t.Contact)
                .Where(t => t.Channel != Channels.WhatsApp);
            // the inbox rule: agents are bounded by their assigned entities (an
            // out-of-scope ?entity= narrows instead of widening)
            var rows = await ShellScope.VisibleThreads(db, sc, me, q, entityId).ToListAsync();

            var ids = rows.Select(t => t.Id).ToList();
            var last = await db.Messages.AsNoTracking()
                .Where(m => ids.Contains(m.ThreadId))
                .Select(m => new { m.ThreadId, m.Id, m.Text, m.Private, m.CreatedAt })
                .ToListAsync();
            var byThread = last.GroupBy(m => m.ThreadId).ToDictionary(
                g => g.Key,
                g => new
                {
                    Count = g.Count(),
                    Last = g.OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).Last(),
                });

            var threads = rows.Select(t =>
            {
                byThread.TryGetValue(t.Id, out var agg);
                var row = new Dictionary<string, object?>
                {
                    ["key"] = t.Key,
                    ["channel"] = t.Channel,
                    ["thread_id"] = t.Id,
                    ["company"] = ThreadCompanyPayload(db, t),
                    ["address"] = string.IsNullOrEmpty(t.Address) ? t.Key : t.Address,
                    ["name"] = string.IsNullOrEmpty(t.Name) ? t.Key : t.Name,
                    ["is_group"] = ChatBranch.Data.Channels.GroupChats.IsGroup(t),
                    ["ai_enabled"] = t.AiEnabled,
                    ["status"] = t.Status,
                    ["assignee"] = t.Assignee,
                    ["team_id"] = t.TeamId,
                    ["labels"] = t.Labels ?? new List<string>(),
                    ["contact_id"] = t.ContactId,
                    ["contact_name"] = t.ContactId != null ? t.Contact?.Name ?? "" : "",
                    // a private note previews as "[note] …", never as a reply
                    ["last_message"] = agg == null ? ""
                        : agg.Last.Private ? $"[note] {agg.Last.Text}" : agg.Last.Text,
                    ["last_ts"] = agg == null ? Iso(t.UpdatedAt) : Iso(agg.Last.CreatedAt),
                    ["message_count"] = agg?.Count ?? 0,
                };
                return row;
            })
            .OrderByDescending(t => (string)(t["last_ts"] ?? ""), StringComparer.Ordinal)
            .ToList();

            return Results.Ok(new { threads });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.view");

        // POST /api/messaging/threads {channel, to, name?} — open a conversation.
        app.MapPost("/api/messaging/threads", async (Dictionary<string, JsonElement>? body,
            AppDbContext db, ThreadStore store, ScopingService sc, ClaimsPrincipal me) =>
        {
            var channel = (Str(body, "channel") ?? "").Trim().ToLowerInvariant();
            var to = (Str(body, "to") ?? "").Trim();
            if (!ValidChannels.Contains(channel))
                return Results.Json(new
                {
                    detail = $"channel must be one of {string.Join(", ", ValidChannels)}.",
                }, statusCode: 400);
            // SMS is phone-keyed: the thread key is the number's digits, like WhatsApp
            if (channel == Channels.Sms) to = PhoneMatch.Digits(to);
            if (to.Length == 0 || (channel == Channels.Email && !to.Contains('@')))
                return Results.Json(new { detail = "Valid recipient ('to') required." }, statusCode: 400);

            // Finding or opening the conversation is shared with POST /api/messaging/notify
            // (Endpoints/ThreadOpen) so the two cannot drift apart.
            var opened = await ThreadOpen.FindOrOpenAsync(db, store, sc, me, channel, to,
                IntOrNull(body, "thread_id"), Str(body, "company"), Str(body, "entity"), Str(body, "name"));
            if (opened.Error is { } refusal) return refusal;
            var thread = opened.Thread!;
            return Results.Ok(ThreadPayload(db, thread, MessagesOf(db, thread.Id)));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("chats.send");

        // GET /api/messaging/threads/{channel}/{key} — the thread, newest page of messages.
        // `?limit=` (default 50, capped at 500) and `?before=<pk>` page backwards through history.
        app.MapGet("/api/messaging/threads/{channel}/{key}", async (string channel, string key, int? limit, int? before,
            AppDbContext db, HttpContext ctx) =>
        {
            var thread = await ThreadResolver.LoadAsync(ctx);
            if (thread == null)
                return Results.Json(new { detail = "Thread not found." }, statusCode: 404);
            return Results.Ok(ThreadPayload(db, thread, MessagesOf(db, thread.Id, limit, before)));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireThreadAccess("chats.view");
    }

    // =========================================================================
    // 4. thread actions — send / ai / status / assign / labels / note / link
    // =========================================================================

    private static void MapThreadActions(IEndpointRouteBuilder app)
    {
        // POST …/send {text, subject?, media_url?, media_type?} — through
        // OutboundSender, the one live-or-sandbox seam: a configured mailbox (SMTP),
        // Telegram bot or Messenger / Instagram page sends for real (a public
        // https media_url sends an attachment via the Send API); an unconfigured
        // channel stores the message locally with status "sandbox" — it shows in
        // the thread, the timeline and analytics, it is simply not claimed to have
        // left the building. A provider refusal comes back as a "failed" row.
        app.MapPost("/api/messaging/threads/{channel}/{key}/send",
            async (string channel, string key, Dictionary<string, JsonElement>? body,
             AppDbContext db, ChatBranch.Data.Channels.OutboundSender sender, ClaimsPrincipal me,
             HttpContext ctx) =>
        {
            var text = (Str(body, "text") ?? "").Trim();
            var mediaUrl = (Str(body, "media_url") ?? "").Trim();
            if (text.Length == 0 && mediaUrl.Length == 0)
                return Results.Json(new { detail = "text is required." }, statusCode: 400);
            if (mediaUrl.Length > 0 && !mediaUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { detail = "media_url must be a public https:// URL." }, statusCode: 400);
            var thread = await ThreadResolver.LoadAsync(ctx);
            if (thread == null)
                return Results.Json(new { detail = "Thread not found." }, statusCode: 404);
            // STOP is honoured on every channel: an opted-out conversation takes a
            // manual send only as an explicit, audited exception
            if (thread.OptedOut && !BoolOf(body, "force", false))
                return Results.Json(new
                {
                    detail = "Contact opted out (STOP). Resend with force=true to override as a manual exception.",
                }, statusCode: 409);

            // Messenger / Instagram: Meta's window. A person may answer for 7 days
            // (HUMAN_AGENT tag after 24h); an API key / MCP client is automation
            var human = MessagingTransportEndpoints.IsHumanSender(me);
            if (sender.SocialWindowBlock(thread, thread.AccountId, human) is { } windowClosed)
                return Results.Json(new { detail = windowClosed, window_open = false }, statusCode: 409);

            var subject = (Str(body, "subject") ?? "").Trim();
            // a quote of a message of THIS conversation (WhatsApp / Telegram carry it;
            // anything else is ignored, never a failure)
            var quoted = IntOrNull(body, "reply_to") is int replyPk
                ? db.Messages.FirstOrDefault(m => m.Id == replyPk && m.ThreadId == thread.Id)
                : null;
            Message msg = null!;
            if (mediaUrl.Length > 0)
                msg = sender.SendMediaUrl(thread, (Str(body, "media_type") ?? "image").Trim().ToLowerInvariant(),
                    mediaUrl, MessageSource.Agent, thread.AccountId, humanAgent: human);
            if (text.Length > 0)
                msg = ChatBranch.Data.Channels.SocialWindow.Applies(thread.Channel)
                    ? sender.SendSocialText(thread, text, MessageSource.Agent, null, human)
                    : sender.Send(thread, text, MessageSource.Agent, null,
                        subject: subject.Length > 0 ? subject : null, replyTo: quoted);
            AiControlsEndpoints.HumanReplied(db, thread, msg, me); // answers an open handover
            Audit(db, me, ctx, "message.send", $"{channel}:{key}", text);
            return Results.Ok(new
            {
                message = MessageExtras.Decorate(db, msg, MessagePayload(msg, thread.Channel, thread.Account?.Name)),
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireThreadAccess("chats.send");

        // POST …/ai {enabled} — per-thread AI auto-reply tick (social channels;
        // email threads ship with it off).
        app.MapPost("/api/messaging/threads/{channel}/{key}/ai",
            async (string channel, string key, Dictionary<string, JsonElement>? body,
                   AppDbContext db, HttpContext ctx) =>
        {
            var thread = await ThreadResolver.LoadAsync(ctx);
            if (thread == null)
                return Results.Json(new { detail = "Thread not found." }, statusCode: 404);
            // the current sending account's tick + the legacy column, so the gate
            // and every payload read the same answer (AiEligibility); bumps UpdatedAt
            // for the SSE change token
            ChatBranch.Data.Ai.AiEligibility.Set(thread, BoolOf(body, "enabled", false));
            await db.SaveChangesAsync();
            return Results.Ok(new { ai_enabled = thread.AiEnabled });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireThreadAccess("chats.send");

        // POST …/status {status} — open | pending | snoozed | resolved.
        // (Inbound contact messages re-open resolved/snoozed threads in the store.)
        app.MapPost("/api/messaging/threads/{channel}/{key}/status",
            async (string channel, string key, Dictionary<string, JsonElement>? body,
                   AppDbContext db, ClaimsPrincipal me, HttpContext ctx) =>
        {
            var value = (Str(body, "status") ?? "").Trim().ToLowerInvariant();
            if (!ValidStatuses.Contains(value))
                return Results.Json(new
                {
                    detail = $"status must be one of {string.Join(", ", ValidStatuses)}.",
                }, statusCode: 400);
            var thread = await ThreadResolver.LoadAsync(ctx);
            if (thread == null)
                return Results.Json(new { detail = "Thread not found." }, statusCode: 404);
            thread.Status = value;
            thread.UpdatedAt = DateTime.UtcNow;
            AiControlsEndpoints.StatusChanged(db, thread, value, me); // resolving closes a handover
            await db.SaveChangesAsync();
            Audit(db, me, ctx, "thread.status", $"{channel}:{key}", value);
            return Results.Ok(new { status = thread.Status });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireThreadAccess("chats.send");

        // POST …/assign {assignee} — "" clears the assignment.
        app.MapPost("/api/messaging/threads/{channel}/{key}/assign",
            async (string channel, string key, Dictionary<string, JsonElement>? body,
                   AppDbContext db, ClaimsPrincipal me, HttpContext ctx) =>
        {
            var thread = await ThreadResolver.LoadAsync(ctx);
            if (thread == null)
                return Results.Json(new { detail = "Thread not found." }, statusCode: 404);
            var assignee = (Str(body, "assignee") ?? "").Trim();
            // "" unassigns; anyone else must be an active user of the tenant who can
            // see this conversation (its entity in their scope)
            if (assignee.Length > 0)
            {
                var sc = ctx.RequestServices.GetRequiredService<ScopingService>();
                var eligible = await Assignees.EligibleAsync(db, sc, me, thread);
                var hit = eligible.FirstOrDefault(p => string.Equals(p.Username, assignee, StringComparison.OrdinalIgnoreCase));
                if (hit == null)
                    return Results.Json(new
                    {
                        detail = $"'{assignee}' can't be assigned this conversation — pick an active user who can see it.",
                    }, statusCode: 400);
                assignee = hit.Username;
            }
            thread.Assignee = assignee.Length > 64 ? assignee[..64] : assignee;
            thread.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            Audit(db, me, ctx, "thread.assign", $"{channel}:{key}",
                thread.Assignee.Length > 0 ? thread.Assignee : "(unassigned)");
            return Results.Ok(new { assignee = thread.Assignee });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireThreadAccess("chats.send");

        // POST …/labels {labels: []} — replaces the list (lowercased, deduped,
        // 48 chars each, 20 max — the store's own normalization).
        app.MapPost("/api/messaging/threads/{channel}/{key}/labels",
            async (string channel, string key, Dictionary<string, JsonElement>? body,
                   AppDbContext db, ClaimsPrincipal me, HttpContext ctx) =>
        {
            if (body == null || !body.TryGetValue("labels", out var raw) ||
                raw.ValueKind != JsonValueKind.Array)
                return Results.Json(new { detail = "labels must be a list of strings." }, statusCode: 400);
            var thread = await ThreadResolver.LoadAsync(ctx);
            if (thread == null)
                return Results.Json(new { detail = "Thread not found." }, statusCode: 404);

            var labels = new List<string>();
            foreach (var el in raw.EnumerateArray())
            {
                var label = (el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : el.ToString())
                    .Trim().ToLowerInvariant();
                if (label.Length > 48) label = label[..48];
                if (label.Length > 0 && !labels.Contains(label)) labels.Add(label);
                if (labels.Count == 20) break;
            }
            thread.Labels = labels;
            thread.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            Audit(db, me, ctx, "thread.labels", $"{channel}:{key}", string.Join(",", labels));
            return Results.Ok(new { labels = thread.Labels });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireThreadAccess("chats.send");

        // POST …/note {text} — a private note: stored on the thread, NEVER sent
        // to the contact and kept out of the AI's context.
        app.MapPost("/api/messaging/threads/{channel}/{key}/note",
            async (string channel, string key, Dictionary<string, JsonElement>? body,
             AppDbContext db, ThreadStore store, ClaimsPrincipal me, HttpContext ctx) =>
        {
            var text = (Str(body, "text") ?? "").Trim();
            if (text.Length == 0)
                return Results.Json(new { detail = "text is required." }, statusCode: 400);
            var thread = await ThreadResolver.LoadAsync(ctx);
            if (thread == null)
                return Results.Json(new { detail = "Thread not found." }, statusCode: 404);
            var msg = store.AppendMessage(thread, MessageDirection.Out, MessageSource.Agent, text,
                status: "note", accountId: thread.AccountId, priv: true);
            Audit(db, me, ctx, "thread.note", $"{channel}:{key}", text);
            return Results.Ok(new { message = MessagePayload(msg, thread.Channel, thread.Account?.Name) });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireThreadAccess("chats.send");

        // POST …/link {contact_id} — attach the conversation to a CRM contact
        // (null unlinks). Channel-agnostic ON PURPOSE: the /chats page routes
        // WhatsApp threads here too, since identity linking is shared.
        app.MapPost("/api/messaging/threads/{channel}/{key}/link",
            async (string channel, string key, Dictionary<string, JsonElement>? body,
                   AppDbContext db, ScopingService sc, ClaimsPrincipal me, HttpContext ctx) =>
        {
            var thread = await ThreadResolver.LoadAsync(ctx);
            if (thread == null)
                return Results.Json(new { detail = "Thread not found." }, statusCode: 404);

            var contactId = IntOrNull(body, "contact_id");
            if (contactId is int cid)
            {
                var contact = await ContactsEndpoints.ScopeContacts(db.Contacts, me, db, sc)
                    .FirstOrDefaultAsync(c => c.Id == cid);
                if (contact == null)
                    return Results.Json(new { detail = "Contact not found." }, statusCode: 404);
                // a conversation only ever links a contact of its OWN company (or an
                // organization-wide one): another company's contact — and with it that
                // company's memory and records — never reaches this chat
                if (!ChatBranch.Data.Contacts.ContactCompanies.MayLink(db, sc, contact.Id, sc.ThreadCompany(thread)))
                    return Results.Json(new
                    {
                        detail = "That contact belongs to another company — this conversation can only be linked "
                                 + "to a contact of its own company.",
                        code = "contact_other_company",
                    }, statusCode: 409);
                // an unknown customer the identity exchange was waiting on: close it the
                // same way the chat banner's "Create contact" does (request, note, handover)
                var identity = ctx.RequestServices.GetService<ChatBranch.Data.Contacts.IdentityRequestService>();
                if (identity?.For(thread.Id) is { } req
                    && req.State is not (ChatBranch.Domain.IdentityStates.Linked or ChatBranch.Domain.IdentityStates.Created))
                    identity.ResolveByHand(thread, contact, ChatBranch.Domain.IdentityStates.Linked,
                        $"{me.Identity?.Name} linked this conversation to {contact.Name}.");
                thread.ContactId = contact.Id;
                thread.Contact = contact;
                if (thread.HandoverKind == ChatBranch.Data.Ai.HandoverKinds.UnknownCustomer)
                    ChatBranch.Data.Ai.Handover.Clear(db, thread, $"agent:{me.Identity?.Name}", "The contact was linked", save: false);
            }
            else
            {
                thread.ContactId = null;
                thread.Contact = null;
            }
            // The contact link is the only entity signal on these channels, so
            // linking (or unlinking) is what assigns the chat to an outlet.
            sc.SyncThreadEntity(thread, save: false);
            thread.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            Audit(db, me, ctx, "thread.link", $"{channel}:{key}",
                $"contact={(contactId?.ToString() ?? "none")}");
            return Results.Ok(new
            {
                contact_id = thread.ContactId,
                contact_name = thread.ContactId != null ? thread.Contact?.Name ?? "" : "",
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireThreadAccess("chats.send");
    }

    // =========================================================================
    // 5. engagement stats + per-contact timeline & AI summary
    // =========================================================================

    private static void MapEngagementAndTimeline(IEndpointRouteBuilder app)
    {
        // GET /api/messaging/engagement?entity= — the dashboard tiles.
        // Cross-channel (WhatsApp included, timeline.engagement_stats scans both
        // stores); call counters stay organization-wide.
        app.MapGet("/api/messaging/engagement", async (string? entity, AppDbContext db,
            ScopingService sc) =>
        {
            var stats = new Dictionary<string, object?>
            {
                ["threads_total"] = 0, ["awaiting_reply"] = 0, ["replied"] = 0,
                ["calls_total"] = 0, ["needs_human"] = 0, ["followups_set"] = 0,
            };
            try
            {
                var entityId = await InboxEndpoints.EntityId(db, entity);
                var ids = await sc.ScopeOwned(db.Threads.AsNoTracking(), entityId,
                        includeUnassigned: true)
                    .Select(t => t.Id).ToListAsync();

                // System messages (redirects, account-switch notes) are not
                // engagement — Django filters them out before counting.
                var msgs = await db.Messages.AsNoTracking()
                    .Where(m => ids.Contains(m.ThreadId) && m.Source != MessageSource.System)
                    .Select(m => new { m.ThreadId, m.Direction, m.Id, m.CreatedAt })
                    .ToListAsync();

                var threadsTotal = 0;
                var replied = 0;
                var awaiting = 0;
                foreach (var group in msgs.GroupBy(m => m.ThreadId))
                {
                    threadsTotal++;
                    if (group.Any(m => m.Direction == MessageDirection.In)) replied++;
                    var last = group.OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).Last();
                    if (last.Direction == MessageDirection.Out) awaiting++;
                }

                var calls = await db.CallRecords.AsNoTracking()
                    .Select(c => new { c.NeedsHuman, c.FollowupDate }).ToListAsync();

                stats["threads_total"] = threadsTotal;
                stats["awaiting_reply"] = awaiting;
                stats["replied"] = replied;
                stats["calls_total"] = calls.Count;
                stats["needs_human"] = calls.Count(c => c.NeedsHuman);
                stats["followups_set"] = calls.Count(c => !string.IsNullOrEmpty(c.FollowupDate));
            }
            catch { /* dashboard tiles degrade to zeros, never to a broken page */ }
            return Results.Ok(new { stats });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("analytics.view");

        // GET /api/messaging/timeline?contact_id=|phone=&email=&limit= — every
        // communication across voice/WhatsApp/email/social, oldest first, plus the
        // cached AI summary. `total` is ALWAYS the full count so the contact page
        // knows how much more there is behind its preview. `contact_id` (the contact
        // page) = THAT contact's own history: one person may be a separate contact in
        // two companies with the same phone, and neither page shows the other's chats.
        app.MapGet("/api/messaging/timeline", async (int? contact_id, string? phone, string? email, int? limit,
            AppDbContext db, ScopingService sc, ClaimsPrincipal me) =>
        {
            phone = (phone ?? "").Trim();
            email = (email ?? "").Trim();
            Contact? person = null;
            if (contact_id is int cid)
            {
                person = await ContactsEndpoints.ScopeContacts(db.Contacts.AsNoTracking(), me, db, sc)
                    .FirstOrDefaultAsync(c => c.Id == cid);
                if (person == null) return Results.Json(new { detail = "Contact not found." }, statusCode: 404);
            }
            else if (phone.Length == 0 && email.Length == 0)
                return Results.Json(new { detail = "contact_id, phone or email query param required." },
                    statusCode: 400);

            // only what the CALLER may see: their conversations, the calls placed for their
            // entities, a contact of their scope (Fix 3 of the 2026-10-11 incident)
            var seen = person != null
                ? CollectForContact(db, sc, person, ThreadFilter(db, sc, me), rows => CallScope.Visible(db, sc, me, rows))
                : CollectEvents(db, phone, email, ThreadFilter(db, sc, me),
                    rows => CallScope.Visible(db, sc, me, rows),
                    ContactsEndpoints.ScopeContacts(db.Contacts.AsNoTracking(), me, db, sc));
            var (events, contact) = (seen.Events, seen.Contact);
            if (contact != null && !await ContactVisibleAsync(db, sc, me, contact.Id))
                return Results.Json(new { detail = "Contact not found." }, statusCode: 404);
            var take = limit ?? 0;
            var slice = take > 0 && events.Count > take
                ? events.Skip(events.Count - take).ToList()
                : events;
            return Results.Ok(new Dictionary<string, object?>
            {
                ["events"] = slice,
                ["total"] = events.Count,
                ["summary"] = contact == null ? null
                    : CachedSummary(db, contact.Id, seen, ShellScope.BoundEntityIds(db, sc, me) == null),
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability("contacts.view", "chats.view");

        // POST /api/messaging/timeline/summary {contact_id? | name, phone?, email?, record?}
        // — (re)generate the AI case summary from the full cross-channel
        // timeline (with contact_id: that contact's own, like the GET). Without an AI
        // key a deterministic heuristic summary is produced, so the feature still
        // demos in sandbox.
        app.MapPost("/api/messaging/timeline/summary", async (Dictionary<string, JsonElement>? body,
            AppDbContext db, ILlmClient llm, ScopingService sc, ClaimsPrincipal me, CancellationToken ct) =>
        {
            if (QuotaGuard.Refusal(db, sc, me) is { } quota) return quota;
            var phone = (Str(body, "phone") ?? "").Trim();
            var email = (Str(body, "email") ?? "").Trim();
            var name = (Str(body, "name") ?? "").Trim();
            Contact? person = null;
            if (int.TryParse(Str(body, "contact_id"), out var cid))
            {
                person = await ContactsEndpoints.ScopeContacts(db.Contacts.AsNoTracking(), me, db, sc)
                    .FirstOrDefaultAsync(c => c.Id == cid, ct);
                if (person == null) return Results.Json(new { detail = "Contact not found." }, statusCode: 404);
                phone = person.Phone;
                email = person.Email;
                if (name.Length == 0) name = person.Name;
            }
            else if (phone.Length == 0 && email.Length == 0)
                return Results.Json(new { detail = "contact_id, phone or email required." }, statusCode: 400);

            // The contact page posts {context: {record}}; Django reads a
            // top-level `record`. Accept both rather than silently dropping it.
            var record = Str(body, "record") ?? "";
            if (record.Length == 0 && body != null &&
                body.TryGetValue("context", out var context) &&
                context.ValueKind == JsonValueKind.Object &&
                context.TryGetProperty("record", out var rec) && rec.ValueKind != JsonValueKind.Null)
                record = rec.ValueKind == JsonValueKind.String ? rec.GetString() ?? "" : rec.GetRawText();

            var seen = person != null
                ? CollectForContact(db, sc, person, ThreadFilter(db, sc, me), rows => CallScope.Visible(db, sc, me, rows))
                : CollectEvents(db, phone, email, ThreadFilter(db, sc, me),
                    rows => CallScope.Visible(db, sc, me, rows),
                    ContactsEndpoints.ScopeContacts(db.Contacts.AsNoTracking(), me, db, sc));
            var (events, contact) = (seen.Events, seen.Contact);
            if (contact != null && !await ContactVisibleAsync(db, sc, me, contact.Id))
                return Results.Json(new { detail = "Contact not found." }, statusCode: 404);
            var result = await GenerateSummary(db, llm, name, phone, email, record, seen, ct);
            return Results.Ok(result);
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability("contacts.view", "chats.view");
    }

    // ---- timeline.collect_events -------------------------------------------

    /// <summary>
    /// Every communication for this contact, oldest first, plus the CRM contact
    /// we matched (null when none).
    ///
    /// CONTACT-CENTRIC like Django: the contact's linked threads (any channel —
    /// the hub can bind numbers/addresses that differ from the CRM ones) are the
    /// source of truth; exact phone/email key lookups remain the fallback for
    /// unlinked threads. Deduped by conversation (a customer has one PER COMPANY, so
    /// channel + key is not one conversation). Everything is filtered by the caller's
    /// view: <paramref name="visible"/> conversations, <paramref name="visibleCalls"/>
    /// calls and — for the contact it names — <paramref name="visibleContacts"/>.
    /// </summary>
    private sealed record TimelineSeen(List<Dictionary<string, object?>> Events, Contact? Contact,
        HashSet<int> ThreadIds, HashSet<string> CallIds);

    private static TimelineSeen CollectEvents(
        AppDbContext db, string phone, string email, Func<Thread, bool>? visible = null,
        Func<List<CallRecord>, List<CallRecord>>? visibleCalls = null, IQueryable<Contact>? visibleContacts = null)
    {
        var events = new List<Dictionary<string, object?>>();
        var digits = Digits(phone);
        Contact? contact = null;
        var threadIds = new HashSet<int>();
        var callIds = new HashSet<string>();
        try
        {
            // ---- AI voice calls (agent-written records) ----------------------
            if (digits.Length > 0)
            {
                var calls = db.CallRecords.AsNoTracking().ToList()
                    .Where(r => Digits(r.Phone) == digits).ToList();
                if (visibleCalls != null) calls = visibleCalls(calls);
                AddCallEvents(events, calls, callIds);
            }

            // ---- identity: which CRM contact are we talking about? -----------
            // Stored phones are formatted ("+60 18-445 6677"), so the match is
            // on digits — done in memory because SQLite cannot strip them.
            // (among the contacts the caller may see — one per company may share it:
            // then it is nobody's in particular, and no one contact's summary or
            // linked chats are pulled in; the contact page asks by contact_id)
            var people = visibleContacts ?? db.Contacts.AsNoTracking();
            var ambiguous = false;
            if (digits.Length > 0)
            {
                var tail = digits.Length >= 9 ? digits[^9..] : digits;
                var matches = people.Where(c => c.Phone != "").ToList()
                    .Where(c => Digits(c.Phone).EndsWith(tail)).Take(2).ToList();
                contact = matches.Count == 1 ? matches[0] : null;
                ambiguous = matches.Count > 1;
            }
            if (contact == null && !ambiguous && email.Length > 0)
            {
                var matches = people.Where(c => c.Email.ToLower() == email.ToLower()).Take(2).ToList();
                contact = matches.Count == 1 ? matches[0] : null;
            }

            // ---- the threads that count --------------------------------------
            var threads = new List<Thread>();
            void Consider(Thread? t)
            {
                if (t == null) return;
                if (visible != null && !visible(t)) return;   // outside the caller's scope
                if (!threadIds.Add(t.Id)) return;             // one conversation once
                threads.Add(t);
            }

            if (contact is Contact linked)
            {
                var owned = db.Threads.AsNoTracking().Where(x => x.ContactId == linked.Id).ToList();
                foreach (var t in owned) Consider(t);
                if (!string.IsNullOrEmpty(linked.Email))
                    foreach (var t in db.Threads.AsNoTracking()
                                 .Where(t => t.Channel == Channels.Email && t.Key == linked.Email).ToList())
                        Consider(t);
            }
            if (digits.Length > 0)
                foreach (var t in db.Threads.AsNoTracking()
                             .Where(t => t.Channel == Channels.WhatsApp && t.Key == digits).ToList())
                    Consider(t);
            if (email.Length > 0)
                foreach (var t in db.Threads.AsNoTracking()
                             .Where(t => t.Channel == Channels.Email && t.Key == email).ToList())
                    Consider(t);

            AddMessageEvents(db, events, threads);
            events = InOrder(events);
        }
        catch { /* a partial timeline beats a 500 on the contact page */ }
        return new TimelineSeen(events, contact, threadIds, callIds);
    }

    /// <summary>
    /// ONE contact's history — the contact page. The conversations and calls linked to
    /// THIS contact, plus the unlinked ones on its phone / email inside its own companies
    /// (<see cref="ChatBranch.Data.Contacts.ContactCompanies"/>; any company for an
    /// organization-wide contact) — never one linked to another contact. "The same
    /// person" is a separate contact in each company, so two companies' contacts sharing
    /// a phone must not show each other's chats or summary (the phone lookup above picks
    /// whichever matches first). Filtered by the caller's view like the rest.
    /// </summary>
    private static TimelineSeen CollectForContact(AppDbContext db, ScopingService sc, Contact contact,
        Func<Thread, bool> visible, Func<List<CallRecord>, List<CallRecord>> visibleCalls)
    {
        var events = new List<Dictionary<string, object?>>();
        var threadIds = new HashSet<int>();
        var callIds = new HashSet<string>();
        try
        {
            var digits = Digits(contact.Phone);
            var email = contact.Email.Trim();
            var lower = email.ToLowerInvariant();
            var companies = ChatBranch.Data.Contacts.ContactCompanies.LinkCompanies(db, sc, contact.Id);
            bool Ours(int? company) => company is not int c || companies.Count == 0 || companies.Contains(c);

            // ---- calls: placed for this contact, or an unattached call to its number --
            var calls = db.CallRecords.AsNoTracking()
                .Where(r => r.ContactId == contact.Id || r.ContactId == null).ToList()
                .Where(r => r.ContactId == contact.Id
                    || (digits.Length > 0 && Digits(r.Phone) == digits && Ours(sc.CompanyOf(r.EntityId))))
                .ToList();
            AddCallEvents(events, visibleCalls(calls), callIds);

            // ---- conversations: its own, then the unlinked ones on its number / address --
            var threads = new List<Thread>();
            void Consider(Thread t)
            {
                if (!visible(t) || !threadIds.Add(t.Id)) return;
                threads.Add(t);
            }
            foreach (var t in db.Threads.AsNoTracking().Where(t => t.ContactId == contact.Id).ToList())
                Consider(t);
            var loose = db.Threads.AsNoTracking().Where(t => t.ContactId == null
                && ((digits != "" && t.Channel == Channels.WhatsApp && t.Key == digits)
                    || (email != "" && t.Channel == Channels.Email && (t.Key == email || t.Key == lower))))
                .ToList();
            foreach (var t in loose)
                if (Ours(sc.ThreadCompany(t))) Consider(t);

            AddMessageEvents(db, events, threads);
            events = InOrder(events);
        }
        catch { /* a partial timeline beats a 500 on the contact page */ }
        return new TimelineSeen(events, contact, threadIds, callIds);
    }

    /// <summary>A voice call as a timeline event.</summary>
    private static void AddCallEvents(List<Dictionary<string, object?>> events, List<CallRecord> calls,
        HashSet<string> callIds)
    {
        foreach (var c in calls)
        {
            callIds.Add(c.CallId);
            var outcome = string.IsNullOrEmpty(c.Outcome) ? "unclear" : c.Outcome;
            events.Add(new Dictionary<string, object?>
            {
                ["channel"] = "voice",
                ["dir"] = MessageDirection.Out,
                ["source"] = MessageSource.Ai,
                ["text"] = string.IsNullOrEmpty(c.Summary)
                    ? $"Voice call — outcome: {outcome}." : c.Summary,
                ["ts"] = string.IsNullOrEmpty(c.EndedAt) ? c.StartedAt : c.EndedAt,
                ["extra"] = new Dictionary<string, object?>
                {
                    ["outcome"] = outcome,
                    ["followup_date"] = c.FollowupDate,
                    ["needs_human"] = c.NeedsHuman,
                    ["call_id"] = c.CallId,
                },
            });
        }
    }

    /// <summary>The conversations' messages as timeline events (private notes stay OFF the timeline).</summary>
    private static void AddMessageEvents(AppDbContext db, List<Dictionary<string, object?>> events, List<Thread> threads)
    {
        var ids = threads.Select(t => t.Id).ToList();
        if (ids.Count == 0) return;
        var byId = threads.ToDictionary(t => t.Id);
        var rows = db.Messages.AsNoTracking()
            .Where(x => ids.Contains(x.ThreadId) && !x.Private)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToList();
        foreach (var m in rows)
        {
            var thread = byId[m.ThreadId];
            var e = new Dictionary<string, object?>
            {
                ["channel"] = thread.Channel,
                ["pk"] = m.Id, // the database id (AI feedback thumbs key on it)
                ["dir"] = m.Direction,
                ["source"] = m.Source,
                ["text"] = m.Text,
                ["ts"] = Iso(m.CreatedAt),
            };
            if (!string.IsNullOrEmpty(m.MediaPath))
                e["media"] = MediaStreamLinks.Payload(m, thread.Channel);
            events.Add(e);
        }
    }

    private static List<Dictionary<string, object?>> InOrder(List<Dictionary<string, object?>> events) =>
        events.OrderBy(e => (string)(e["ts"] ?? ""), StringComparer.Ordinal).ToList();

    // ---- timeline.generate_summary / cached_summary -------------------------

    /// <summary>
    /// Django caches contact summaries as files under
    /// <c>data/messaging/summaries/</c>. Here the cache is a
    /// <c>crm.ConversationSummary</c> row with source "timeline" — which means a
    /// summary is only remembered once the timeline resolves to a CRM contact
    /// (an unmatched phone still gets a summary, it just isn't cached).
    /// The generation metadata the contact page renders (event_count/as_of) rides
    /// in Facts[0]; Sentiment records whether the text came from the LLM.
    /// </summary>
    /// <remarks>A summary is shown only to someone who may see EVERYTHING it was written
    /// from (its <c>thread_ids</c> / <c>call_ids</c> ⊆ what the caller sees now) — a brief
    /// another company's view produced never reaches this caller. An older brief that
    /// recorded no scope is shown to the organization-wide view only.</remarks>
    private static Dictionary<string, object?>? CachedSummary(AppDbContext db, int contactId, TimelineSeen seen,
        bool unbound)
    {
        try
        {
            var rows = db.ConversationSummaries.AsNoTracking()
                .Where(s => s.ContactId == contactId && s.Source == "timeline")
                .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
                .Take(20).ToList();
            var row = rows.FirstOrDefault(r => SummaryCovered(r, seen, unbound));
            if (row == null) return null;

            var meta = row.Facts.FirstOrDefault();
            int eventCount = 0;
            var asOf = "";
            if (meta is JsonElement el && el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty("event_count", out var ec) && ec.TryGetInt32(out var n))
                    eventCount = n;
                if (el.TryGetProperty("as_of", out var a) && a.ValueKind == JsonValueKind.String)
                    asOf = a.GetString() ?? "";
            }
            return new Dictionary<string, object?>
            {
                ["summary"] = row.Summary,
                ["heuristic"] = row.Sentiment == "heuristic",
                ["incremental"] = false,
                ["event_count"] = eventCount,
                ["as_of"] = asOf,
                ["generated_at"] = Iso(row.CreatedAt),
            };
        }
        catch { return null; }
    }

    /// <summary>Was this cached timeline brief written only from what <paramref name="seen"/> covers?</summary>
    private static bool SummaryCovered(ConversationSummary row, TimelineSeen seen, bool unbound)
    {
        if (row.Facts.FirstOrDefault() is not JsonElement el || el.ValueKind != JsonValueKind.Object
            || !el.TryGetProperty("thread_ids", out var tids) || tids.ValueKind != JsonValueKind.Array)
            return unbound;
        foreach (var t in tids.EnumerateArray())
            if (!t.TryGetInt32(out var id) || !seen.ThreadIds.Contains(id)) return false;
        if (el.TryGetProperty("call_ids", out var cids) && cids.ValueKind == JsonValueKind.Array)
            foreach (var c in cids.EnumerateArray())
                if (c.ValueKind != JsonValueKind.String || !seen.CallIds.Contains(c.GetString() ?? "")) return false;
        return true;
    }

    private static async Task<Dictionary<string, object?>> GenerateSummary(AppDbContext db,
        ILlmClient llm, string name, string phone, string email, string record,
        TimelineSeen seen, CancellationToken ct)
    {
        var events = seen.Events;
        var contact = seen.Contact;
        var heuristic = true;
        var text = HeuristicSummary(name, events);

        if (llm.IsConfigured && events.Count > 0)
        {
            // Full pass every time — Django's rolling "previous summary + only
            // the newer events" optimization is not ported.
            var header = $"Contact: {name} · phone {phone}"
                         + (record.Length > 0 ? $" · {record}" : "") + ".\n\n";
            var prompt = header
                + "Communication log (oldest→newest):\n"
                + string.Join("\n", EventLines(events.TakeLast(40)))
                + "\n\nWrite a 4-6 sentence relationship summary: engagement level per channel, "
                + "any commitments or complaints, contact sentiment, and ONE recommended next "
                + "action. Factual — no speculation presented as fact.";
            try
            {
                var result = await llm.CompleteAsync(
                    "You are a contact-conversation analyst. Be concise and factual.",
                    new[] { ("user", prompt) }, ct);
                if (!string.IsNullOrWhiteSpace(result.Text))
                {
                    text = result.Text.Trim();
                    heuristic = false;
                }
                try
                {
                    // metered like every other LLM call (the bill, the caller's AI quota)
                    db.LlmUsage.Add(new LlmUsage
                    {
                        Feature = "timeline", Provider = result.Provider, Model = result.Model,
                        ContactId = contact?.Id, Ref = "timeline", UserName = ChatBranch.Data.Ai.AiQuota.CurrentUser(),
                        PromptTokens = result.PromptTokens, CompletionTokens = result.CompletionTokens,
                        CostUsd = result.CostUsd, CreatedAt = DateTime.UtcNow,
                    });
                    await db.SaveChangesAsync(ct);
                }
                catch { /* metering never breaks the summary */ }
            }
            catch (Exception e)
            {
                // Keep serving a usable summary through a quota/network hiccup.
                var detail = e.Message.Split('\n')[0];
                text += $" [AI error: {(detail.Length > 140 ? detail[..140] : detail)}]";
            }
        }

        var asOf = events.Count > 0 ? (string)(events[^1]["ts"] ?? "") : "";
        var payload = new Dictionary<string, object?>
        {
            ["summary"] = text,
            ["heuristic"] = heuristic,
            ["incremental"] = false,
            ["event_count"] = events.Count,
            ["as_of"] = asOf,          // staleness anchor: the newest event seen
            ["generated_at"] = Iso(DateTime.UtcNow),
        };

        if (contact != null)
        {
            try
            {
                db.ConversationSummaries.Add(new ConversationSummary
                {
                    ContactId = contact.Id,
                    Source = "timeline",
                    Channel = "",
                    Ref = phone.Length > 0 ? phone : email,
                    Summary = text,
                    Sentiment = heuristic ? "heuristic" : "ai",
                    Facts = new List<object?>
                    {
                        new Dictionary<string, object?>
                        {
                            ["event_count"] = events.Count,
                            ["as_of"] = asOf,
                            // what it was written from: only a caller who sees all of it gets it back
                            ["thread_ids"] = seen.ThreadIds.OrderBy(i => i).ToList(),
                            ["call_ids"] = seen.CallIds.OrderBy(i => i).ToList(),
                        },
                    },
                    CreatedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync(ct);
            }
            catch { /* the summary is still returned — caching is best-effort */ }
        }
        return payload;
    }

    private static IEnumerable<string> EventLines(IEnumerable<Dictionary<string, object?>> events) =>
        events.Select(e =>
        {
            var ts = (string)(e["ts"] ?? "");
            var text = (string)(e["text"] ?? "");
            var media = e.ContainsKey("media") ? "[media] " : "";
            return $"[{(ts.Length > 16 ? ts[..16] : ts)}] {e["channel"]}/{e.GetValueOrDefault("source")} "
                   + ((string?)e["dir"] == MessageDirection.In ? "←contact" : "→outbound") + ": "
                   + media + (text.Length > 300 ? text[..300] : text);
        });

    /// <summary>timeline._heuristic_summary — the zero-credential fallback.</summary>
    private static string HeuristicSummary(string name, List<Dictionary<string, object?>> events)
    {
        if (events.Count == 0)
            return $"No recorded communications with {(name.Length > 0 ? name : "this contact")} yet.";

        var byChannel = new Dictionary<string, int>();
        var replies = 0;
        Dictionary<string, object?>? lastIn = null;
        foreach (var e in events)
        {
            var channel = (string)(e["channel"] ?? "");
            byChannel[channel] = byChannel.GetValueOrDefault(channel) + 1;
            if ((string?)e["dir"] == MessageDirection.In &&
                (string?)e.GetValueOrDefault("source") == MessageSource.Customer)
            {
                replies++;
                lastIn = e;
            }
        }

        var parts = new List<string>
        {
            $"{events.Count} contacts on record " +
            $"({string.Join(", ", byChannel.Select(kv => $"{kv.Value}× {kv.Key}"))}); " +
            $"{replies} contact replies.",
        };
        var outcomes = events
            .Where(e => (string?)e["channel"] == "voice" && e.GetValueOrDefault("extra") is Dictionary<string, object?>)
            .Select(e => (string?)((Dictionary<string, object?>)e["extra"]!).GetValueOrDefault("outcome"))
            .Where(o => !string.IsNullOrEmpty(o)).ToList();
        if (outcomes.Count > 0) parts.Add($"Last call outcome: {outcomes[^1]}.");
        if (lastIn != null)
        {
            var t = (string)(lastIn["text"] ?? "");
            parts.Add($"Last contact message: \"{(t.Length > 120 ? t[..120] : t)}\".");
        }
        parts.Add("(Heuristic summary — add an OpenAI/OpenRouter key in " +
                  "Settings → AI & Providers for AI analysis.)");
        return string.Join(" ", parts);
    }
}
