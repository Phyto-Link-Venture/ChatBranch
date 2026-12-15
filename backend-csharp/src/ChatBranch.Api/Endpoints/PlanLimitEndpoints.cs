using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using ChatBranch.Api.Auth;
using ChatBranch.Data;
using ChatBranch.Data.Ai;
using Microsoft.EntityFrameworkCore;

namespace ChatBranch.Api.Endpoints;

/// <summary>
/// PLAN LIMITS — what each company may use under its plan, how much of it is in
/// use, and the per-entity overrides (<see cref="PlanLimitRules"/>).
///
/// <list type="bullet">
/// <item><c>GET /api/plan/usage?entity=</c> — one entity's limits and usage, for
/// the screens that show "2 of 3 channels" (Channels, Users, Developers, Billing).
/// A bound person sees their own companies only.</item>
/// <item><c>GET /api/billing/plan-limits</c> — every company with the plan that
/// limits it, its usage, and the overrides (billing managers).</item>
/// <item><c>PUT /api/billing/plan-limits/{entity}</c> — set or clear one entity's
/// override: custom limits for one client, or <c>{}</c> = no limits there
/// (grandfather an existing client). Audited with before → after.</item>
/// </list>
///
/// The limits themselves are set on a plan: <c>POST /api/billing/ai/price-books</c>
/// with <c>limits</c>.
/// </summary>
public static class PlanLimitEndpoints
{
    public static readonly string[] UsageCaps =
    {
        AiBillingEndpoints.ViewCap, AiBillingEndpoints.ManageCap, "channels.view", "users.manage", "api_keys.manage",
    };

    public static void MapPlanLimitEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/plan/usage", async (string? entity, AppDbContext db, ScopingService sc, ClaimsPrincipal me) =>
        {
            var roots = ShellScope.ScopeRoots(db, me);
            int? id = string.IsNullOrWhiteSpace(entity) ? null : await EntityRef(db, entity);
            if (!string.IsNullOrWhiteSpace(entity) && id == null)
                return Results.NotFound(new { detail = "No such entity." });
            if (id == null && roots.Count > 0) id = roots[0];
            if (id is int pick && roots.Count > 0 && !sc.EntitySubtreeIds(roots).Contains(pick))
                return Results.NotFound(new { detail = "No such entity." });
            if (id is not int target)
                return Results.Ok(new
                {
                    entity_id = (int?)null, limited = false, plans = Array.Empty<object>(),
                    note = "Pick an entity to see the limits of its plan. Organization-wide work has no plan limits.",
                });
            var ctx = PlanLimitRules.Context.For(db, sc);
            return Results.Ok(PlanLimitRules.Usage(ctx, target));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability(UsageCaps);

        app.MapGet("/api/billing/plan-limits", async (AppDbContext db, ScopingService sc) =>
        {
            var ctx = PlanLimitRules.Context.For(db, sc);
            var companies = await db.Entities.AsNoTracking().Where(e => e.ParentId == null)
                .OrderBy(e => e.Name).Select(e => new { e.Id, e.Name, e.Slug }).Take(500).ToListAsync();
            var names = await db.Entities.AsNoTracking().ToDictionaryAsync(e => e.Id, e => new { e.Name, e.Slug });
            return Results.Ok(new
            {
                companies = companies.Select(c => new { slug = c.Slug, usage = PlanLimitRules.Usage(ctx, c.Id) }).ToList(),
                overrides = ctx.Overrides.Select(kv =>
                {
                    var eid = int.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
                    return new
                    {
                        entity_id = eid,
                        entity = names.TryGetValue(eid, out var e) ? e.Name : $"#{kv.Key}",
                        slug = names.TryGetValue(eid, out var e2) ? e2.Slug : null,
                        no_limits = kv.Value.IsEmpty,
                        limits = PlanLimitRules.LimitsPayload(kv.Value),
                        summary = kv.Value.Describe(),
                    };
                }).ToList(),
                features = PlanFeatures.All,
                channel_kinds = PlanLimits.ChannelKinds,
                note = "Limits come from the plan assigned to an entity or to its nearest parent (else the organization "
                       + "default plan). An override replaces them for one entity; an empty override = no limits there. "
                       + "Limits only refuse NEW channels, logins, branches and AI replies past the month's allowance — "
                       + "nothing that exists is switched off.",
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability(AiBillingEndpoints.ManageCap);

        app.MapPut("/api/billing/plan-limits/{entity}", async (string entity, JsonElement body, AppDbContext db,
            ScopingService sc) =>
        {
            if (await EntityRef(db, entity) is not int id) return Results.NotFound(new { detail = "No such entity." });
            if (body.ValueKind != JsonValueKind.Object)
                return Results.BadRequest(new { detail = "Send {limits: {...}} to set custom limits, {limits: {}} for no limits, or {clear: true}." });
            var overrides = PlanLimitRules.LoadOverrides(sc);
            var key = id.ToString(CultureInfo.InvariantCulture);
            var before = overrides.TryGetValue(key, out var old) ? old : null;
            var clear = body.TryGetProperty("clear", out var c) && c.ValueKind == JsonValueKind.True;
            string detail;
            if (clear)
            {
                if (before == null) return Results.Ok(new { ok = true, cleared = false });
                overrides.Remove(key);
                detail = $"Override removed (was: {before.Describe()}); the plan's limits apply again.";
            }
            else
            {
                if (!body.TryGetProperty("limits", out var limitsJson))
                    return Results.BadRequest(new { detail = "limits is required (or clear: true)." });
                // {} and null both mean "no limits here" for an override
                PlanLimits? limits = null;
                if (limitsJson.ValueKind != JsonValueKind.Null
                    && !PlanLimits.TryRead(limitsJson, out limits, out var err))
                    return Results.BadRequest(new { detail = err });
                var next = limits ?? new PlanLimits();
                overrides[key] = next;
                detail = $"Override: {(before == null ? "the plan's limits" : before.Describe())} → "
                         + (next.IsEmpty ? "no limits" : next.Describe());
            }
            PlanLimitRules.SaveOverrides(sc, overrides);
            var name = await db.Entities.AsNoTracking().Where(e => e.Id == id).Select(e => e.Name).FirstOrDefaultAsync();
            ChatBranch.Data.Audit.AuditTrail.Write(db, "billing.plan.override", $"entity:{id}", $"{name}: {detail}",
                entityId: id);
            return Results.Ok(new
            {
                ok = true,
                usage = PlanLimitRules.Usage(PlanLimitRules.Context.For(db, sc), id),
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability(AiBillingEndpoints.ManageCap);
    }

    /// <summary>An entity by id or slug.</summary>
    private static async Task<int?> EntityRef(AppDbContext db, string raw)
    {
        var s = raw.Trim();
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            && await db.Entities.AnyAsync(e => e.Id == n)) return n;
        return await InboxEndpoints.EntityId(db, s);
    }
}
