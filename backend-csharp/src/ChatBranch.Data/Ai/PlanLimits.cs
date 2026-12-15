using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;

namespace ChatBranch.Data.Ai;

/// <summary>The features a plan can leave out (<see cref="PlanLimits"/>).</summary>
public static class PlanFeatures
{
    /// <summary>Calendar bookings made by the AI (the calendar app skill).</summary>
    public const string Bookings = "bookings";
    /// <summary>Journeys (the flow builder) going live.</summary>
    public const string Journeys = "journeys";
    /// <summary>AI voice calls (SIP and WhatsApp calls placed by the voice agent).</summary>
    public const string VoiceCalls = "voice_calls";
    /// <summary>The REST API with API keys, and MCP (ChatBranch reached from other apps and AI tools).</summary>
    public const string Api = "api";

    public static readonly string[] All = { Bookings, Journeys, VoiceCalls, Api };

    public static string Label(string feature) => feature switch
    {
        Bookings => "bookings",
        Journeys => "journeys",
        VoiceCalls => "AI voice calls",
        Api => "API and MCP access",
        _ => feature,
    };
}

/// <summary>
/// What a plan lets a company use. Every number is a MAXIMUM; null = no limit.
/// A feature left null (or true) is included; only <c>false</c> leaves it out.
/// An EMPTY set of limits = no limits at all — what a usage-priced plan carries,
/// and what every plan made before limits existed carries.
/// </summary>
public sealed class PlanLimits
{
    /// <summary>Connected channels in total (numbers, mailboxes, pages, bots, website chats…).</summary>
    [JsonPropertyName("channels")] public int? Channels { get; set; }
    /// <summary>Per channel kind (<see cref="Domain.Channels"/> values) → the most of that kind; 0 = not included.</summary>
    [JsonPropertyName("per_channel")] public Dictionary<string, int>? PerChannel { get; set; }
    /// <summary>The most of each channel kind NOT listed in <see cref="PerChannel"/> (0 = only the listed kinds).</summary>
    [JsonPropertyName("other_channels")] public int? OtherChannels { get; set; }
    /// <summary>Staff logins bound to the company or its branches.</summary>
    [JsonPropertyName("staff")] public int? Staff { get; set; }
    /// <summary>Branches (entities beneath the one the plan is set on).</summary>
    [JsonPropertyName("branches")] public int? Branches { get; set; }
    /// <summary>AI replies a customer receives per calendar month (UTC, like the bill).</summary>
    [JsonPropertyName("ai_replies")] public int? AiReplies { get; set; }
    [JsonPropertyName("bookings")] public bool? Bookings { get; set; }
    [JsonPropertyName("journeys")] public bool? Journeys { get; set; }
    [JsonPropertyName("voice_calls")] public bool? VoiceCalls { get; set; }
    /// <summary>API keys and MCP: other apps and AI tools reaching ChatBranch.</summary>
    [JsonPropertyName("api")] public bool? Api { get; set; }

    public const int MaxNumber = 1_000_000;

    /// <summary>Every channel kind a plan can count.</summary>
    public static readonly string[] ChannelKinds =
    {
        Domain.Channels.WhatsApp, Domain.Channels.Website, Domain.Channels.Instagram, Domain.Channels.Facebook,
        Domain.Channels.Email, Domain.Channels.Telegram, Domain.Channels.Line, Domain.Channels.Viber,
        Domain.Channels.Sms, Domain.Channels.WeChat, Domain.Channels.TikTok, Domain.Channels.Douyin,
        Domain.Channels.Zalo, Domain.Channels.Shopee, Domain.Channels.Lazada, Domain.Channels.TikTokShop,
        Domain.Channels.Shopify,
    };

    [JsonIgnore]
    public bool IsEmpty => Channels == null && (PerChannel == null || PerChannel.Count == 0) && OtherChannels == null
                           && Staff == null && Branches == null && AiReplies == null
                           && Bookings != false && Journeys != false && VoiceCalls != false && Api != false;

    /// <summary>The most of this channel kind, or null for no limit on the kind itself.</summary>
    public int? ChannelMax(string channel)
    {
        var key = (channel ?? "").Trim().ToLowerInvariant();
        if (PerChannel != null && PerChannel.TryGetValue(key, out var max)) return max;
        return OtherChannels;
    }

    /// <summary>False only when the plan leaves the feature out.</summary>
    public bool Allows(string feature) => feature switch
    {
        PlanFeatures.Bookings => Bookings != false,
        PlanFeatures.Journeys => Journeys != false,
        PlanFeatures.VoiceCalls => VoiceCalls != false,
        PlanFeatures.Api => Api != false,
        _ => true,
    };

    public PlanLimits Copy() => new()
    {
        Channels = Channels,
        PerChannel = PerChannel == null ? null : new Dictionary<string, int>(PerChannel),
        OtherChannels = OtherChannels, Staff = Staff, Branches = Branches, AiReplies = AiReplies,
        Bookings = Bookings, Journeys = Journeys, VoiceCalls = VoiceCalls, Api = Api,
    };

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>The canonical JSON ("" for no limits), keys sorted so two equal sets compare equal.</summary>
    public string ToJson()
    {
        var c = Normalized();
        return c.IsEmpty ? "" : JsonSerializer.Serialize(c, Json);
    }

    /// <summary>The limits stored as JSON, or null for none / unreadable (never throws: a bad row = no limits).</summary>
    public static PlanLimits? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var l = JsonSerializer.Deserialize<PlanLimits>(json, Json);
            if (l == null) return null;
            l = l.Normalized();
            return l.IsEmpty ? null : l;
        }
        catch { return null; }
    }

    /// <summary>Lower-case keys sorted; a feature set to true is the default (null).</summary>
    public PlanLimits Normalized()
    {
        var c = Copy();
        c.PerChannel = PerChannel is { Count: > 0 }
            ? PerChannel.GroupBy(kv => kv.Key.Trim().ToLowerInvariant())
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last().Value)
            : null;
        if (c.Bookings == true) c.Bookings = null;
        if (c.Journeys == true) c.Journeys = null;
        if (c.VoiceCalls == true) c.VoiceCalls = null;
        if (c.Api == true) c.Api = null;
        return c;
    }

    /// <summary>What is wrong with these limits, or null when they are fine.</summary>
    public string? Validate()
    {
        foreach (var (name, value) in new[]
                 {
                     ("channels", Channels), ("other_channels", OtherChannels), ("staff", Staff),
                     ("branches", Branches), ("ai_replies", AiReplies),
                 })
            if (value is < 0 or > MaxNumber) return $"{name} must be between 0 and {MaxNumber:N0} (leave it out for no limit).";
        if (PerChannel != null)
            foreach (var (kind, max) in PerChannel)
            {
                if (!ChannelKinds.Contains(kind.Trim().ToLowerInvariant()))
                    return $"'{kind}' is not a channel. Use one of: {string.Join(", ", ChannelKinds)}.";
                if (max is < 0 or > MaxNumber) return $"The limit for {kind} must be between 0 and {MaxNumber:N0}.";
            }
        return null;
    }

    /// <summary>
    /// Read limits from a request body's <c>limits</c> object. Returns false with an
    /// error when the shape is wrong. A JSON null (or {}) = no limits.
    /// </summary>
    public static bool TryRead(JsonElement value, out PlanLimits? limits, out string? error)
    {
        limits = null;
        error = null;
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return true;
        // Some MCP clients send an object argument as its JSON text (a tool list
        // cached from before `limits` existed does); read the text as the object.
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()?.Trim() ?? "";
            if (text.Length == 0) return true;
            if (text.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    return TryRead(doc.RootElement.Clone(), out limits, out error);
                }
                catch (JsonException)
                {
                    // falls through to the shape error below
                }
            }
        }
        if (value.ValueKind != JsonValueKind.Object)
        {
            error = "limits must be an object: {channels, per_channel: {whatsapp: 1}, other_channels, staff, branches, ai_replies, bookings, journeys, voice_calls, api}.";
            return false;
        }
        var l = new PlanLimits();
        foreach (var p in value.EnumerateObject())
        {
            switch (p.Name)
            {
                case "channels": if (!Int(p.Value, out var a, ref error, p.Name)) return false; l.Channels = a; break;
                case "other_channels": if (!Int(p.Value, out var b, ref error, p.Name)) return false; l.OtherChannels = b; break;
                case "staff": if (!Int(p.Value, out var c, ref error, p.Name)) return false; l.Staff = c; break;
                case "branches": if (!Int(p.Value, out var d, ref error, p.Name)) return false; l.Branches = d; break;
                case "ai_replies": if (!Int(p.Value, out var e, ref error, p.Name)) return false; l.AiReplies = e; break;
                case "bookings": l.Bookings = Flag(p.Value); break;
                case "journeys": l.Journeys = Flag(p.Value); break;
                case "voice_calls": l.VoiceCalls = Flag(p.Value); break;
                case "api": l.Api = Flag(p.Value); break;
                case "per_channel":
                    if (p.Value.ValueKind == JsonValueKind.Null) break;
                    if (p.Value.ValueKind != JsonValueKind.Object)
                    {
                        error = "per_channel must be an object like {\"whatsapp\": 1, \"website\": 1}.";
                        return false;
                    }
                    l.PerChannel = new Dictionary<string, int>();
                    foreach (var ch in p.Value.EnumerateObject())
                    {
                        if (ch.Value.ValueKind == JsonValueKind.Null) continue;   // null = no limit on that kind
                        if (!Int(ch.Value, out var n, ref error, ch.Name) || n == null) return false;
                        l.PerChannel[ch.Name.Trim().ToLowerInvariant()] = n.Value;
                    }
                    break;
                default:
                    error = $"Unknown limit '{p.Name}'.";
                    return false;
            }
        }
        if (l.Validate() is string bad)
        {
            error = bad;
            return false;
        }
        l = l.Normalized();
        limits = l.IsEmpty ? null : l;
        return true;
    }

    private static bool Int(JsonElement v, out int? value, ref string? error, string name)
    {
        value = null;
        if (v.ValueKind == JsonValueKind.Null) return true;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) { value = n; return true; }
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString()?.Trim() ?? "";
            if (s.Length == 0) return true;
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                value = parsed;
                return true;
            }
        }
        error = $"{name} must be a whole number (or null for no limit).";
        return false;
    }

    private static bool? Flag(JsonElement v) =>
        v.ValueKind == JsonValueKind.False ? false : v.ValueKind == JsonValueKind.True ? true : null;

    /// <summary>A short human summary ("1 WhatsApp, 1 website chat · 2 staff · 500 AI replies a month").</summary>
    public string Describe()
    {
        var parts = new List<string>();
        var ch = new List<string>();
        if (PerChannel != null)
            foreach (var (kind, max) in PerChannel.Where(kv => kv.Value > 0))
                ch.Add($"{max} {ChannelLabel(kind)}");
        if (OtherChannels is int other) ch.Add(other == 0 ? "no other channels" : $"{other} of each other channel");
        if (Channels is int total) ch.Add($"{total} channels in total");
        if (ch.Count > 0) parts.Add(string.Join(", ", ch));
        if (Staff is int s) parts.Add($"{s} staff");
        if (Branches is int b) parts.Add(b == 0 ? "no branches" : $"{b} branches");
        if (AiReplies is int r) parts.Add($"{r:N0} AI replies a month");
        var off = PlanFeatures.All.Where(f => !Allows(f)).Select(PlanFeatures.Label).ToList();
        if (off.Count > 0) parts.Add("no " + string.Join(", ", off));
        return parts.Count == 0 ? "no limits" : string.Join(" · ", parts);
    }

    public static string ChannelLabel(string kind) => (kind ?? "").ToLowerInvariant() switch
    {
        Domain.Channels.WhatsApp => "WhatsApp",
        Domain.Channels.Website => "website chat",
        Domain.Channels.Instagram => "Instagram",
        Domain.Channels.Facebook => "Facebook Messenger",
        Domain.Channels.Email => "email",
        Domain.Channels.Telegram => "Telegram",
        Domain.Channels.Line => "LINE",
        Domain.Channels.Viber => "Viber",
        Domain.Channels.Sms => "SMS",
        Domain.Channels.WeChat => "WeChat",
        Domain.Channels.TikTok => "TikTok",
        Domain.Channels.Douyin => "Douyin",
        Domain.Channels.Zalo => "Zalo",
        Domain.Channels.Shopee => "Shopee",
        Domain.Channels.Lazada => "Lazada",
        Domain.Channels.TikTokShop => "TikTok Shop",
        Domain.Channels.Shopify => "Shopify",
        var other => other,
    };
}

/// <summary>
/// One place in the entity tree where limits apply: the entity they were set on
/// (a plan assigned there, an override typed there, or the company under the
/// organization default plan) and the limits. They count over that entity's
/// WHOLE subtree.
/// </summary>
public sealed record PlanLimitPoint(int EntityId, PlanLimits Limits, string Source, string? PlanSlug, string? PlanLabel)
{
    public const string FromPlan = "plan";
    public const string FromOverride = "override";
    public const string FromOrgDefault = "org_default_plan";

    /// <summary>"the Starter plan" / "custom limits".</summary>
    public string Describe() => Source == FromOverride
        ? "custom limits"
        : $"the {(string.IsNullOrWhiteSpace(PlanLabel) ? PlanSlug : PlanLabel)} plan";
}

/// <summary>A limit that a change would cross (or has reached).</summary>
public sealed record PlanLimitBreach(string Kind, string? Channel, int Max, int Used, PlanLimitPoint Point, string EntityName)
{
    public const string KindChannel = "channel";
    public const string KindChannels = "channels";
    public const string KindStaff = "staff";
    public const string KindBranches = "branches";
    public const string KindAiReplies = "ai_replies";
    public const string KindFeature = "feature";

    /// <summary>The sentence an operator reads.</summary>
    public string Message() => Kind switch
    {
        KindChannel when Max == 0 =>
            $"{Cap(Point.Describe())} for {EntityName} doesn't include {PlanLimits.ChannelLabel(Channel ?? "")}. Upgrade the plan to connect it.",
        KindChannel =>
            $"{Cap(Point.Describe())} for {EntityName} allows {Max} {PlanLimits.ChannelLabel(Channel ?? "")} {(Max == 1 ? "connection" : "connections")}, and {Used} {(Used == 1 ? "is" : "are")} connected. Upgrade the plan or remove one first.",
        KindChannels =>
            $"{Cap(Point.Describe())} for {EntityName} allows {Max} {(Max == 1 ? "channel" : "channels")} in total, and {Used} {(Used == 1 ? "is" : "are")} connected. Upgrade the plan or remove one first.",
        KindStaff =>
            $"{Cap(Point.Describe())} for {EntityName} allows {Max} staff {(Max == 1 ? "login" : "logins")}, and {Used} {(Used == 1 ? "is" : "are")} in use. Upgrade the plan or deactivate a login first.",
        KindBranches when Max == 0 =>
            $"{Cap(Point.Describe())} for {EntityName} doesn't include branches. Upgrade the plan to add one.",
        KindBranches =>
            $"{Cap(Point.Describe())} for {EntityName} allows {Max} {(Max == 1 ? "branch" : "branches")}, and {Used} {(Used == 1 ? "exists" : "exist")}. Upgrade the plan or remove one first.",
        KindAiReplies =>
            $"{EntityName} has used {Used:N0} of the {Max:N0} AI replies {Point.Describe()} includes this month.",
        KindFeature =>
            $"{Cap(Point.Describe())} for {EntityName} doesn't include {PlanFeatures.Label(Channel ?? "")}. Upgrade the plan to use it.",
        _ => $"{Cap(Point.Describe())} for {EntityName} doesn't allow this.",
    };

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}

/// <summary>
/// PLAN LIMITS — what a company (or a branch) may use under the plan that prices it.
///
/// <para><b>Two ways to bill, per entity.</b> An entity priced by usage (no plan, or
/// a plan with no limits) uses as much as it likes and pays as it goes. An entity
/// on a plan with limits — Starter, Growth, Pro — gets that plan's channels, staff
/// logins, branches, AI replies a month and features. Each entity can be on a
/// different one: a branch with no plan of its own follows its nearest parent's,
/// exactly as the price does (<see cref="AiPriceBooks.Resolve"/>).</para>
///
/// <para><b>Where limits apply.</b> Every plan set ALONG an entity's chain applies,
/// each counted over the subtree of the entity it was set on: a branch on Starter
/// under a company on Pro must fit both. A per-entity OVERRIDE (Setting
/// <c>plan_limit_overrides</c>) replaces the plan's limits at that entity — an
/// empty override means "no limits here" (grandfathering an existing client). The
/// organization default plan applies at a company with no plan anywhere in its tree.</para>
///
/// <para><b>Grandfathered by default.</b> No plan and no override = no limits, so a
/// database without limits behaves exactly as before. Limits only REFUSE NEW things
/// (a channel, a login, a branch, going over the month's AI replies); nothing that
/// already exists is switched off or deleted.</para>
///
/// <para>Limits come from the CURRENT month's terms snapshot (written by
/// <see cref="AiPriceBooks.SyncTerms"/> on every plan change) — the one place the
/// plans and their assignments are resolved.</para>
/// </summary>
public static class PlanLimitRules
{
    public const string OverridesKey = "plan_limit_overrides";

    // ---- configuration -------------------------------------------------------------

    /// <summary>Entity id (string) → the limits typed for it (an empty set = no limits there).</summary>
    public static Dictionary<string, PlanLimits> LoadOverrides(ScopingService sc)
    {
        try
        {
            var raw = sc.SettingValue(OverridesKey);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var map = JsonSerializer.Deserialize<Dictionary<string, PlanLimits>>(raw,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (map != null)
                    return map.Where(kv => kv.Value != null)
                        .ToDictionary(kv => kv.Key, kv => kv.Value.Normalized());
            }
        }
        catch { /* unreadable = no overrides */ }
        return new Dictionary<string, PlanLimits>();
    }

    public static void SaveOverrides(ScopingService sc, Dictionary<string, PlanLimits> overrides)
    {
        var clean = overrides.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value.Normalized());
        sc.SetSetting(OverridesKey, JsonSerializer.Serialize(clean,
            new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));
        AiQuota.Invalidate();   // AI reply limits are enforced from the quota snapshot
    }

    /// <summary>The terms that hold the plans in force now.</summary>
    public static BillingTerms CurrentTerms(ScopingService sc, DateTime? nowUtc = null) =>
        AiBilling.Load(sc).TermsFor(AiBilling.MonthKey(nowUtc ?? DateTime.UtcNow));

    // ---- resolution (pure) ---------------------------------------------------------

    /// <summary>
    /// Every place along <paramref name="chain"/> (nearest first; its last element is
    /// the company) where limits apply. Empty = no limits for this entity.
    /// </summary>
    public static List<PlanLimitPoint> Points(BillingTerms terms, IReadOnlyDictionary<string, PlanLimits> overrides,
        IReadOnlyList<int>? chain)
    {
        var points = new List<PlanLimitPoint>();
        if (chain == null || chain.Count == 0) return points;
        var anyAssigned = false;
        foreach (var id in chain)
        {
            var key = id.ToString(CultureInfo.InvariantCulture);
            PricePlan? plan = null;
            if (terms.EntityPlans.TryGetValue(key, out var slug) && terms.Plan(slug) is { Active: true } hit)
            {
                plan = hit;
                anyAssigned = true;
            }
            if (overrides.TryGetValue(key, out var own))
            {
                if (!own.IsEmpty)
                    points.Add(new PlanLimitPoint(id, own, PlanLimitPoint.FromOverride, plan?.Slug, plan?.Label));
                continue;
            }
            if (plan?.Limits is { IsEmpty: false } limits)
                points.Add(new PlanLimitPoint(id, limits, PlanLimitPoint.FromPlan, plan.Slug, plan.Label));
        }
        var company = chain[^1];
        if (!anyAssigned && !overrides.ContainsKey(company.ToString(CultureInfo.InvariantCulture))
            && terms.Plan(terms.DefaultPlan) is { Active: true, Limits: { IsEmpty: false } dl } def)
            points.Add(new PlanLimitPoint(company, dl, PlanLimitPoint.FromOrgDefault, def.Slug, def.Label));
        return points;
    }

    /// <summary>
    /// What the plan in force at one entity is ("Starter", "custom limits", or none),
    /// with the nearest limits: the answer a settings screen shows.
    /// </summary>
    public static PlanLimitPoint? Governing(BillingTerms terms, IReadOnlyDictionary<string, PlanLimits> overrides,
        IReadOnlyList<int>? chain) => Points(terms, overrides, chain).FirstOrDefault();

    /// <summary>Does any plan anywhere carry AI reply limits? (Skips the reply count when none does.)</summary>
    public static bool AnyReplyLimits(BillingTerms terms, IReadOnlyDictionary<string, PlanLimits> overrides) =>
        terms.Plans.Any(p => p.Active && p.Limits?.AiReplies != null)
        || overrides.Values.Any(o => o.AiReplies != null);

    // ---- checks (database) ---------------------------------------------------------

    /// <summary>A cached bundle for one request: terms, overrides and the tree.</summary>
    public sealed class Context
    {
        public required AppDbContext Db { get; init; }
        public required ScopingService Sc { get; init; }
        public required BillingTerms Terms { get; init; }
        public required Dictionary<string, PlanLimits> Overrides { get; init; }

        public static Context For(AppDbContext db, ScopingService sc) => new()
        {
            Db = db, Sc = sc, Terms = CurrentTerms(sc), Overrides = LoadOverrides(sc),
        };

        public bool Any => Overrides.Count > 0 || Terms.Plans.Any(p => p.Active && p.Limits is { IsEmpty: false });

        public List<PlanLimitPoint> PointsFor(int? entityId) =>
            entityId is int id && Any ? Points(Terms, Overrides, Sc.EntityChain(id)) : new List<PlanLimitPoint>();

        private readonly Dictionary<int, string> _names = new();

        public string Name(int entityId)
        {
            if (_names.TryGetValue(entityId, out var n)) return n;
            n = Db.Entities.AsNoTracking().Where(e => e.Id == entityId).Select(e => e.Name).FirstOrDefault()
                ?? $"#{entityId}";
            return _names[entityId] = n;
        }

        private readonly Dictionary<int, List<int>> _subtrees = new();

        public List<int> Subtree(int entityId)
        {
            if (_subtrees.TryGetValue(entityId, out var s)) return s;
            return _subtrees[entityId] = Sc.EntitySubtreeIds(entityId);
        }
    }

    /// <summary>The channels connected inside a subtree, by kind (a removed managed connection does not count).</summary>
    public static Dictionary<string, int> ChannelCounts(AppDbContext db, IReadOnlyCollection<int> subtree, int? exceptAccountId = null)
    {
        var rows = db.ChannelAccounts.AsNoTracking()
            .Where(a => a.EntityId != null && subtree.Contains(a.EntityId.Value)
                        && (exceptAccountId == null || a.Id != exceptAccountId))
            .Select(a => new { a.Channel, a.Config }).ToList();
        return rows.Where(r => !Removed(r.Config))
            .GroupBy(r => (r.Channel ?? "").ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.Count());
    }

    private static bool Removed(Dictionary<string, object?>? config) =>
        config != null && config.TryGetValue(Zernio.ZernioKeys.StatusKey, out var v) && v != null
        && string.Equals(v.ToString(), "removed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Would connecting one more <paramref name="channel"/> at <paramref name="entityId"/>
    /// cross a limit? Null = fine (also: an org-wide connection, no plan, or a lookup
    /// that failed — limits fail OPEN on errors, never locking a client out by mistake).
    /// <paramref name="exceptAccountId"/> = the account being moved (it does not count twice).
    /// </summary>
    public static PlanLimitBreach? ChannelBreach(Context ctx, int? entityId, string channel, int? exceptAccountId = null) =>
        ChannelBreach(ctx, entityId, new[] { (channel, exceptAccountId) });

    /// <summary>Several channels arriving at once (a bulk move): each existing one moved counts once.</summary>
    public static PlanLimitBreach? ChannelBreach(Context ctx, int? entityId,
        IReadOnlyCollection<(string Channel, int? AccountId)> adding)
    {
        if (adding.Count == 0) return null;
        try
        {
            var moving = adding.Where(a => a.AccountId != null).Select(a => a.AccountId!.Value).ToHashSet();
            foreach (var p in ctx.PointsFor(entityId))
            {
                var subtree = ctx.Subtree(p.EntityId);
                var counts = ctx.Db.ChannelAccounts.AsNoTracking()
                    .Where(a => a.EntityId != null && subtree.Contains(a.EntityId.Value) && !moving.Contains(a.Id))
                    .Select(a => new { a.Channel, a.Config }).ToList()
                    .Where(r => !Removed(r.Config))
                    .GroupBy(r => (r.Channel ?? "").ToLowerInvariant())
                    .ToDictionary(g => g.Key, g => g.Count());
                foreach (var group in adding.GroupBy(a => (a.Channel ?? "").Trim().ToLowerInvariant()))
                {
                    var max = p.Limits.ChannelMax(group.Key);
                    var used = counts.GetValueOrDefault(group.Key);
                    if (max is int m && used + group.Count() > m)
                        return new PlanLimitBreach(PlanLimitBreach.KindChannel, group.Key, m, used, p, ctx.Name(p.EntityId));
                }
                var total = counts.Values.Sum();
                if (p.Limits.Channels is int t && total + adding.Count > t)
                    return new PlanLimitBreach(PlanLimitBreach.KindChannels, adding.First().Channel, t, total, p,
                        ctx.Name(p.EntityId));
            }
        }
        catch { /* fail open */ }
        return null;
    }

    /// <summary>The ids of the active staff logins bound inside a subtree (a superadmin and a customer login never count).</summary>
    public static List<int> StaffIds(AppDbContext db, IReadOnlyCollection<int> subtree) =>
        db.Profiles.AsNoTracking()
            .Where(p => p.User != null && p.User.IsActive && p.ContactId == null && p.Role != Roles.SuperAdmin
                        && p.Entities.Any(e => subtree.Contains(e.Id)))
            .Select(p => p.UserId).ToList();

    /// <summary>
    /// Would binding user <paramref name="userId"/> (null = a new login) to
    /// <paramref name="addedEntityIds"/> cross a staff limit? A subtree the person
    /// already counts in is skipped — they don't take a second seat there.
    /// </summary>
    public static PlanLimitBreach? StaffBreach(Context ctx, IEnumerable<int> addedEntityIds, int? userId) =>
        StaffBreach(ctx, addedEntityIds, new[] { userId });

    /// <summary>Several logins (null = a new one) bound to the same entities at once.</summary>
    public static PlanLimitBreach? StaffBreach(Context ctx, IEnumerable<int> addedEntityIds, IReadOnlyCollection<int?> users)
    {
        try
        {
            var seen = new HashSet<int>();
            foreach (var entity in addedEntityIds.Distinct())
                foreach (var p in ctx.PointsFor(entity))
                {
                    if (p.Limits.Staff is not int max || !seen.Add(p.EntityId)) continue;
                    var ids = StaffIds(ctx.Db, ctx.Subtree(p.EntityId));
                    var newcomers = users.Count(u => u == null || !ids.Contains(u.Value));
                    if (newcomers > 0 && ids.Count + newcomers > max)
                        return new PlanLimitBreach(PlanLimitBreach.KindStaff, null, max, ids.Count, p, ctx.Name(p.EntityId));
                }
        }
        catch { /* fail open */ }
        return null;
    }

    /// <summary>
    /// Would putting <paramref name="adding"/> new entities (a new branch = 1; a
    /// moved branch = its whole subtree) under <paramref name="parentId"/> cross a branch limit?
    /// </summary>
    public static PlanLimitBreach? BranchBreach(Context ctx, int? parentId, int adding = 1, int? movingEntityId = null)
    {
        if (parentId is not int parent) return null;   // a new company: no plan yet
        try
        {
            foreach (var p in ctx.PointsFor(parent))
            {
                if (p.Limits.Branches is not int max) continue;
                var subtree = ctx.Subtree(p.EntityId);
                // a branch moved inside the same plan's tree adds nothing there
                if (movingEntityId is int moving && subtree.Contains(moving)) continue;
                var used = subtree.Count - 1;
                if (used + adding > max)
                    return new PlanLimitBreach(PlanLimitBreach.KindBranches, null, max, used, p, ctx.Name(p.EntityId));
            }
        }
        catch { /* fail open */ }
        return null;
    }

    /// <summary>Does the plan at <paramref name="entityId"/> (or any plan above it) leave the feature out?</summary>
    public static PlanLimitBreach? FeatureBreach(Context ctx, int? entityId, string feature)
    {
        try
        {
            foreach (var p in ctx.PointsFor(entityId))
                if (!p.Limits.Allows(feature))
                    return new PlanLimitBreach(PlanLimitBreach.KindFeature, feature, 0, 0, p, ctx.Name(p.EntityId));
        }
        catch { /* fail open */ }
        return null;
    }

    /// <summary>Feature check for several entities (a journey that runs for many): the first that leaves it out.</summary>
    public static PlanLimitBreach? FeatureBreach(Context ctx, IEnumerable<int> entityIds, string feature)
    {
        foreach (var id in entityIds.Distinct())
            if (FeatureBreach(ctx, id, feature) is { } b) return b;
        return null;
    }

    /// <summary>The sentence refusing <paramref name="feature"/> at this entity, or null (no plan, or included).</summary>
    public static string? FeatureRefusal(AppDbContext db, ScopingService sc, int? entityId, string feature)
    {
        if (entityId == null) return null;
        try
        {
            var ctx = Context.For(db, sc);
            return ctx.Any ? FeatureBreach(ctx, entityId, feature)?.Message() : null;
        }
        catch { return null; }
    }

    // ---- usage, for the settings screen and the API ---------------------------------

    /// <summary>One entity's limits and how much of each is in use now.</summary>
    public static object Usage(Context ctx, int entityId)
    {
        var points = ctx.PointsFor(entityId);
        var quota = AiQuota.Current(ctx.Db, ctx.Sc);
        return new
        {
            entity_id = entityId,
            entity = ctx.Name(entityId),
            limited = points.Count > 0,
            plans = points.Select(p =>
            {
                var subtree = ctx.Subtree(p.EntityId);
                var channels = ChannelCounts(ctx.Db, subtree);
                return new
                {
                    at_entity_id = p.EntityId,
                    at_entity = ctx.Name(p.EntityId),
                    source = p.Source,
                    plan = p.PlanSlug,
                    plan_label = p.PlanLabel,
                    limits = LimitsPayload(p.Limits),
                    summary = p.Limits.Describe(),
                    used = new
                    {
                        channels = channels.Values.Sum(),
                        per_channel = channels,
                        staff = StaffIds(ctx.Db, subtree).Count,
                        branches = subtree.Count - 1,
                        ai_replies = quota.Replies(p.EntityId),
                    },
                };
            }).ToList(),
            month = quota.Month,
        };
    }

    public static object LimitsPayload(PlanLimits l) => new
    {
        channels = l.Channels,
        per_channel = l.PerChannel ?? new Dictionary<string, int>(),
        other_channels = l.OtherChannels,
        staff = l.Staff,
        branches = l.Branches,
        ai_replies = l.AiReplies,
        bookings = l.Allows(PlanFeatures.Bookings),
        journeys = l.Allows(PlanFeatures.Journeys),
        voice_calls = l.Allows(PlanFeatures.VoiceCalls),
        api = l.Allows(PlanFeatures.Api),
    };
}
