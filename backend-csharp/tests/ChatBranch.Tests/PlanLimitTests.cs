using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ChatBranch.Data;
using ChatBranch.Data.Ai;
using ChatBranch.Domain;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Thread = ChatBranch.Domain.Thread;

namespace ChatBranch.Tests;

/// <summary>
/// PLAN LIMITS: what a company may use under its plan (Data/Ai/PlanLimits.cs).
///
/// What is proved here: no plan (or a plan without limits) = no limits, so every
/// client billed by usage keeps working; a plan's channel, staff, branch, feature
/// and AI-reply limits are refused on the SERVER with 402 code plan_limit; a branch
/// counts toward its company's plan; an override replaces a plan's limits for one
/// entity ({} = none, clear = follow the plan again); API and MCP are refused for a
/// company whose plan leaves them out; and a plan without limits snapshots into the
/// month's terms byte-for-byte as before.
/// </summary>
public class PlanLimitTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _f;
    public PlanLimitTests(ApiFactory f) => _f = f;

    private T With<T>(Func<AppDbContext, T> act) => SettingsTestKit.WithDb(_f, act);

    private static int _n;
    private static string Sfx() => $"{Interlocked.Increment(ref _n)}{Guid.NewGuid():N}"[..7];

    private async Task<int> Entity(HttpClient su, string slug, string? parent = null)
    {
        var res = await su.PostAsJsonAsync("/api/v1/entities", new { name = slug.Replace('-', ' '), slug, parent });
        Assert.True(res.StatusCode == HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return With(db => db.Entities.Single(e => e.Slug == slug).Id);
    }

    private static async Task<int> Plan(HttpClient su, string label, object? limits)
    {
        var res = await su.PostAsJsonAsync("/api/billing/ai/price-books",
            new { label, mode = "markup", markup_pct = 100, limits });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("plan").GetProperty("id").GetInt32();
    }

    private static async Task Assign(HttpClient su, int planId, params int[] entities)
    {
        var res = await su.PostAsJsonAsync("/api/bindings/pricebook-entities",
            new { target = planId, add = entities, remove = Array.Empty<int>() });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> Widget(HttpClient c, string entitySlug) =>
        c.PostAsJsonAsync("/api/widgets", new { name = "site " + entitySlug, entity = entitySlug });

    private static async Task AssertPlanLimit(HttpResponseMessage res, string kind)
    {
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == HttpStatusCode.PaymentRequired, $"{res.StatusCode}: {text}");
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal("plan_limit", body.GetProperty("code").GetString());
        Assert.Equal(kind, body.GetProperty("limit").GetProperty("kind").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("detail").GetString()));
    }

    // ---- channels -----------------------------------------------------------------------

    [Fact]
    public async Task No_plan_means_no_limits()
    {
        var su = await Platform.As(_f, "superadmin", "super123");
        var co = $"free-{Sfx()}";
        await Entity(su, co);
        for (var i = 0; i < 3; i++)
            Assert.True((await Widget(su, co)).IsSuccessStatusCode);
        var usage = await su.GetFromJsonAsync<JsonElement>($"/api/plan/usage?entity={co}");
        Assert.False(usage.GetProperty("limited").GetBoolean());
    }

    [Fact]
    public async Task A_plan_caps_channels_across_the_company_and_its_branches()
    {
        var su = await Platform.As(_f, "superadmin", "super123");
        var sfx = Sfx();
        var co = await Entity(su, $"starter-{sfx}");
        await Entity(su, $"starter-br-{sfx}", $"starter-{sfx}");
        var plan = await Plan(su, $"Starter {sfx}", new { channels = 1 });
        await Assign(su, plan, co);

        // the branch's first channel uses the company's one channel
        Assert.True((await Widget(su, $"starter-br-{sfx}")).IsSuccessStatusCode);
        await AssertPlanLimit(await Widget(su, $"starter-{sfx}"), "channels");
        // a mailbox is a channel too
        var mail = await su.PostAsJsonAsync("/api/messaging/accounts", new
        {
            channel = "email", entity = $"starter-{sfx}", host = "smtp.example.com", username = "u",
            password = "p", from_email = "hello@example.com",
        });
        await AssertPlanLimit(mail, "channels");
        // the refusal is in the activity log
        Assert.True(With(db => db.AuditLogs.Any(a => a.Action == "plan.limit" && a.Target == $"entity:{co}")));

        var usage = await su.GetFromJsonAsync<JsonElement>($"/api/plan/usage?entity=starter-{sfx}");
        Assert.True(usage.GetProperty("limited").GetBoolean());
        var p = usage.GetProperty("plans")[0];
        Assert.Equal(1, p.GetProperty("limits").GetProperty("channels").GetInt32());
        Assert.Equal(1, p.GetProperty("used").GetProperty("channels").GetInt32());
    }

    [Fact]
    public async Task Per_channel_limits_and_overrides()
    {
        var su = await Platform.As(_f, "superadmin", "super123");
        var sfx = Sfx();
        var co = await Entity(su, $"kinds-{sfx}");
        var plan = await Plan(su, $"Kinds {sfx}", new { per_channel = new { website = 1 }, other_channels = 0 });
        await Assign(su, plan, co);
        Assert.True((await Widget(su, $"kinds-{sfx}")).IsSuccessStatusCode);
        await AssertPlanLimit(await Widget(su, $"kinds-{sfx}"), "channel");
        var tg = await su.PostAsJsonAsync("/api/messaging/accounts", new
        {
            channel = "telegram", entity = $"kinds-{sfx}", access_token = "123:abc",
        });
        await AssertPlanLimit(tg, "channel");

        // {} = no limits for this client (grandfathered)
        var ov = await su.PutAsJsonAsync($"/api/billing/plan-limits/kinds-{sfx}", new { limits = new { } });
        Assert.True(ov.IsSuccessStatusCode, await ov.Content.ReadAsStringAsync());
        Assert.True((await Widget(su, $"kinds-{sfx}")).IsSuccessStatusCode);
        // clear = the plan applies again (2 widgets now; nothing is removed, the next one is refused)
        Assert.True((await su.PutAsJsonAsync($"/api/billing/plan-limits/kinds-{sfx}", new { clear = true })).IsSuccessStatusCode);
        await AssertPlanLimit(await Widget(su, $"kinds-{sfx}"), "channel");
        Assert.True(With(db => db.AuditLogs.Count(a => a.Action == "billing.plan.override" && a.Target == $"entity:{co}")) >= 2);

        // the override list names the entity
        var list = await su.GetFromJsonAsync<JsonElement>("/api/billing/plan-limits");
        Assert.Contains(list.GetProperty("companies").EnumerateArray(),
            c => c.GetProperty("slug").GetString() == $"kinds-{sfx}");
    }

    // ---- staff, branches, features -------------------------------------------------------

    [Fact]
    public async Task Staff_logins_are_capped_and_a_freed_seat_can_be_used()
    {
        var su = await Platform.As(_f, "superadmin", "super123");
        var sfx = Sfx();
        var co = await Entity(su, $"seats-{sfx}");
        var plan = await Plan(su, $"Seats {sfx}", new { staff = 2 });
        await Assign(su, plan, co);
        async Task<HttpResponseMessage> NewAgent(string name) => await su.PostAsJsonAsync("/api/v1/users",
            new { username = name + sfx, password = "password123", role = "agent", entity_ids = new[] { co } });

        Assert.Equal(HttpStatusCode.Created, (await NewAgent("seata")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await NewAgent("seatb")).StatusCode);
        await AssertPlanLimit(await NewAgent("seatc"), "staff");

        // deactivating one frees a seat; reactivating it while the seat is taken is refused
        var b = With(db => db.Users.Single(u => u.Username == "seatb" + sfx).Id);
        Assert.True((await su.PostAsJsonAsync($"/api/v1/users/{b}", new { active = false })).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Created, (await NewAgent("seatc")).StatusCode);
        await AssertPlanLimit(await su.PostAsJsonAsync($"/api/v1/users/{b}", new { active = true }), "staff");

        // binding another login through the bindings page counts too
        var outsider = await su.PostAsJsonAsync("/api/v1/users",
            new { username = "seatd" + sfx, password = "password123", role = "agent" });
        Assert.Equal(HttpStatusCode.Created, outsider.StatusCode);
        var d = With(db => db.Users.Single(u => u.Username == "seatd" + sfx).Id);
        await AssertPlanLimit(await su.PostAsJsonAsync("/api/bindings/user-entities",
            new { target = d, add = new[] { co }, remove = Array.Empty<int>() }), "staff");
    }

    [Fact]
    public async Task Branches_are_capped()
    {
        var su = await Platform.As(_f, "superadmin", "super123");
        var sfx = Sfx();
        var co = await Entity(su, $"tree-{sfx}");
        var plan = await Plan(su, $"Tree {sfx}", new { branches = 1 });
        await Assign(su, plan, co);
        await Entity(su, $"tree-a-{sfx}", $"tree-{sfx}");
        await AssertPlanLimit(await su.PostAsJsonAsync("/api/v1/entities",
            new { name = "b", slug = $"tree-b-{sfx}", parent = $"tree-{sfx}" }), "branches");
    }

    [Fact]
    public async Task Journeys_and_api_keys_follow_the_plan_features()
    {
        var su = await Platform.As(_f, "superadmin", "super123");
        var sfx = Sfx();
        var co = await Entity(su, $"feat-{sfx}");
        // a company admin with an API key made BEFORE the plan
        var res = await su.PostAsJsonAsync("/api/v1/users",
            new { username = "featadm" + sfx, password = "password123", role = "admin", entity_ids = new[] { co } });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var admin = await Platform.As(_f, "featadm" + sfx, "password123");
        var key = await admin.PostAsJsonAsync("/api/developers/keys", new { name = "before" });
        Assert.True(key.IsSuccessStatusCode, await key.Content.ReadAsStringAsync());
        var token = (await key.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var viaKey = _f.CreateClient();
        viaKey.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.True((await viaKey.GetAsync("/api/auth/whoami")).IsSuccessStatusCode);

        var plan = await Plan(su, $"Feat {sfx}", new { journeys = false, api = false });
        await Assign(su, plan, co);

        await AssertPlanLimit(await admin.PostAsJsonAsync("/api/developers/keys", new { name = "after" }), "feature");
        await AssertPlanLimit(await viaKey.GetAsync("/api/auth/whoami"), "feature");

        var flow = await su.PutAsJsonAsync("/api/flows/library", new
        {
            workflows = new[]
            {
                new { flowId = "pl-" + sfx, name = "Welcome", active = true, entities = new[] { $"feat-{sfx}" },
                      nodes = Array.Empty<object>(), edges = Array.Empty<object>(), position = 0 },
            },
            entity = $"feat-{sfx}",
        });
        await AssertPlanLimit(flow, "feature");
        // a paused journey can still be built and kept
        var paused = await su.PutAsJsonAsync("/api/flows/library", new
        {
            workflows = new[]
            {
                new { flowId = "pl-" + sfx, name = "Welcome", active = false, entities = new[] { $"feat-{sfx}" },
                      nodes = Array.Empty<object>(), edges = Array.Empty<object>(), position = 0 },
            },
            entity = $"feat-{sfx}",
        });
        Assert.True(paused.IsSuccessStatusCode, await paused.Content.ReadAsStringAsync());
    }

    // ---- AI replies a month ---------------------------------------------------------------

    [Fact]
    public async Task The_months_ai_replies_switch_the_ai_off_with_a_handover_reason()
    {
        var su = await Platform.As(_f, "superadmin", "super123");
        var sfx = Sfx();
        var co = await Entity(su, $"replies-{sfx}");
        var plan = await Plan(su, $"Replies {sfx}", new { ai_replies = 2 });
        await Assign(su, plan, co);

        var threadId = With(db =>
        {
            var t = new Thread
            {
                Channel = "website", Key = "pl-" + sfx, EntityId = co, AiEnabled = true,
                AiOverrides = new Dictionary<string, object?> { ["thread"] = true },
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            db.Threads.Add(t);
            db.SaveChanges();
            return t.Id;
        });
        bool On() => With(db =>
        {
            AiQuota.Invalidate();
            var t = db.Threads.Single(x => x.Id == threadId);
            return AiEligibility.Decide(db, new ScopingService(db), t, null).Enabled;
        });
        Assert.True(On());

        With(db =>
        {
            for (var i = 0; i < 2; i++)
                db.AiDrafts.Add(new AiDraft
                {
                    ThreadId = threadId, EntityId = co, Channel = "website", Status = AiDraftStatus.AutoSent,
                    Content = "hi", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                });
            // a rejected draft never reached the customer and never counts
            db.AiDrafts.Add(new AiDraft
            {
                ThreadId = threadId, EntityId = co, Channel = "website", Status = AiDraftStatus.Rejected,
                Content = "no", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
            return 0;
        });
        Assert.False(On());
        var reason = With(db =>
        {
            AiQuota.Invalidate();
            return AiEligibility.Decide(db, new ScopingService(db), db.Threads.Single(x => x.Id == threadId), null).Reason;
        });
        Assert.Contains("AI reply limit", reason);

        var usage = await su.GetFromJsonAsync<JsonElement>($"/api/plan/usage?entity=replies-{sfx}");
        Assert.Equal(2, usage.GetProperty("plans")[0].GetProperty("used").GetProperty("ai_replies").GetInt32());

        // extra replies for this client: an override with a higher number
        Assert.True((await su.PutAsJsonAsync($"/api/billing/plan-limits/replies-{sfx}",
            new { limits = new { ai_replies = 500 } })).IsSuccessStatusCode);
        Assert.True(On());
    }

    // ---- the rules, pure -------------------------------------------------------------------

    [Fact]
    public void Every_plan_along_the_chain_applies_and_the_default_only_where_nothing_is_assigned()
    {
        var starter = new PricePlan { Slug = "starter", Label = "Starter", Limits = new PlanLimits { Channels = 1 } };
        var pro = new PricePlan { Slug = "pro", Label = "Pro", Limits = new PlanLimits { Channels = 10 } };
        var usage = new PricePlan { Slug = "usage", Label = "Usage" };
        var terms = new BillingTerms
        {
            Plans = new List<PricePlan> { starter, pro, usage },
            EntityPlans = new Dictionary<string, string> { ["2"] = "starter", ["1"] = "pro", ["10"] = "usage" },
            DefaultPlan = "starter",
        };
        var none = new Dictionary<string, PlanLimits>();
        // branch 2 on Starter under company 1 on Pro: both apply, nearest first
        var points = PlanLimitRules.Points(terms, none, new[] { 2, 1 });
        Assert.Equal(new[] { 2, 1 }, points.Select(p => p.EntityId));
        // a company on a usage plan: no limits, and the default does not sneak in
        Assert.Empty(PlanLimitRules.Points(terms, none, new[] { 10 }));
        // a company with nothing assigned: the organization default
        Assert.Equal("starter", Assert.Single(PlanLimitRules.Points(terms, none, new[] { 20 })).PlanSlug);
        // an empty override = no limits there
        var grandfathered = new Dictionary<string, PlanLimits> { ["20"] = new PlanLimits() };
        Assert.Empty(PlanLimitRules.Points(terms, grandfathered, new[] { 20 }));
    }

    [Fact]
    public void A_plan_without_limits_snapshots_as_before()
    {
        var plan = PricePlan.From(new AiPriceBook { Slug = "old", Label = "Old", Mode = "markup", MarkupPct = 10 });
        Assert.DoesNotContain("limits", JsonSerializer.Serialize(plan));
        var limited = PricePlan.From(new AiPriceBook
        {
            Slug = "new", Label = "New", Mode = "markup", Limits = new PlanLimits { Staff = 2, Api = true }.ToJson(),
        });
        Assert.Contains("\"limits\"", JsonSerializer.Serialize(limited));
        // api: true is the default, so it is not stored
        Assert.Null(limited.Limits!.Api);
    }

    [Fact]
    public void Limits_are_validated()
    {
        static (bool Ok, string? Error) Read(string json)
        {
            var ok = PlanLimits.TryRead(JsonDocument.Parse(json).RootElement, out _, out var err);
            return (ok, err);
        }
        Assert.True(Read("""{"channels": 3, "staff": 5, "ai_replies": 1500, "api": true}""").Ok);
        Assert.False(Read("""{"channels": -1}""").Ok);
        Assert.False(Read("""{"per_channel": {"fax": 1}}""").Ok);
        Assert.False(Read("""{"seats": 2}""").Ok);
        Assert.True(Read("""{"channels": null}""").Ok);
        // an object sent as its JSON text (an MCP client with an older tool list)
        var ok = PlanLimits.TryRead(JsonDocument.Parse("\"{\\\"channels\\\": 1, \\\"api\\\": false}\"").RootElement,
            out var fromText, out _);
        Assert.True(ok);
        Assert.Equal(1, fromText!.Channels);
        Assert.False(fromText.Api);
        Assert.False(Read("\"not json\"").Ok);
        Assert.False(Read("\"{\\\"seats\\\": 2}\"").Ok);
    }
}
