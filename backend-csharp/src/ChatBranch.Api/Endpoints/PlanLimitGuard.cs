using System.Security.Claims;
using ChatBranch.Api.Auth;
using ChatBranch.Data;
using ChatBranch.Data.Ai;

namespace ChatBranch.Api.Endpoints;

/// <summary>
/// The ONE way an endpoint refuses something a plan does not include
/// (<see cref="PlanLimitRules"/>): HTTP 402 with <c>code: "plan_limit"</c>, a
/// sentence an operator can act on, and the numbers — so the dashboard can show
/// an upgrade prompt instead of a bare error. Every refusal leaves an activity
/// row (<c>plan.limit</c>), so who hit which limit is traceable.
/// </summary>
public static class PlanLimitGuard
{
    public const string Code = "plan_limit";

    public static IResult Refuse(AppDbContext db, PlanLimitBreach b)
    {
        try
        {
            // the request is refused: nothing it changed before the check may be saved
            // along with the activity row
            db.ChangeTracker.Clear();
            ChatBranch.Data.Audit.AuditTrail.Write(db, "plan.limit", $"entity:{b.Point.EntityId}", b.Message(),
                entityId: b.Point.EntityId);
        }
        catch { /* a refusal is still a refusal */ }
        return Results.Json(new
        {
            detail = b.Message(),
            code = Code,
            limit = new
            {
                kind = b.Kind,
                channel = b.Kind is PlanLimitBreach.KindChannel or PlanLimitBreach.KindChannels ? b.Channel : null,
                feature = b.Kind == PlanLimitBreach.KindFeature ? b.Channel : null,
                max = b.Max,
                used = b.Used,
                plan = b.Point.PlanSlug,
                plan_label = b.Point.PlanLabel,
                source = b.Point.Source,
                entity_id = b.Point.EntityId,
                entity = b.EntityName,
            },
        }, statusCode: StatusCodes.Status402PaymentRequired);
    }

    /// <summary>One more <paramref name="channel"/> at <paramref name="entityId"/> (null = fine).</summary>
    public static IResult? Channel(AppDbContext db, ScopingService sc, int? entityId, string channel,
        int? exceptAccountId = null)
    {
        if (entityId == null) return null;
        var ctx = PlanLimitRules.Context.For(db, sc);
        if (!ctx.Any) return null;
        return PlanLimitRules.ChannelBreach(ctx, entityId, channel, exceptAccountId) is { } b ? Refuse(db, b) : null;
    }

    /// <summary>User <paramref name="userId"/> (null = new) bound to <paramref name="addedEntityIds"/>.</summary>
    public static IResult? Staff(AppDbContext db, ScopingService sc, IEnumerable<int> addedEntityIds, int? userId)
    {
        var ids = addedEntityIds.ToList();
        if (ids.Count == 0) return null;
        var ctx = PlanLimitRules.Context.For(db, sc);
        if (!ctx.Any) return null;
        return PlanLimitRules.StaffBreach(ctx, ids, userId) is { } b ? Refuse(db, b) : null;
    }

    /// <summary><paramref name="adding"/> new entities under <paramref name="parentId"/>.</summary>
    public static IResult? Branch(AppDbContext db, ScopingService sc, int? parentId, int adding = 1,
        int? movingEntityId = null)
    {
        if (parentId == null) return null;
        var ctx = PlanLimitRules.Context.For(db, sc);
        if (!ctx.Any) return null;
        return PlanLimitRules.BranchBreach(ctx, parentId, adding, movingEntityId) is { } b ? Refuse(db, b) : null;
    }

    /// <summary>A feature (<see cref="PlanFeatures"/>) used at <paramref name="entityId"/>.</summary>
    public static IResult? Feature(AppDbContext db, ScopingService sc, int? entityId, string feature)
    {
        if (entityId == null) return null;
        var ctx = PlanLimitRules.Context.For(db, sc);
        if (!ctx.Any) return null;
        return PlanLimitRules.FeatureBreach(ctx, entityId, feature) is { } b ? Refuse(db, b) : null;
    }

    /// <summary>
    /// API and MCP access (<see cref="PlanFeatures.Api"/>) for this caller: a person
    /// bound to a company whose plan leaves it out gets no API key, no connected AI app
    /// and no API / MCP request. Unbound callers (the operator's own admins) always may.
    /// </summary>
    public static PlanLimitBreach? ApiBreach(AppDbContext db, ScopingService sc, ClaimsPrincipal me)
    {
        try
        {
            var roots = ShellScope.ScopeRoots(db, me);
            if (roots.Count == 0) return null;
            var ctx = PlanLimitRules.Context.For(db, sc);
            if (!ctx.Any) return null;
            return PlanLimitRules.FeatureBreach(ctx, roots, PlanFeatures.Api);
        }
        catch { return null; }   // fail open
    }

    public static IResult? Api(AppDbContext db, ScopingService sc, ClaimsPrincipal me) =>
        ApiBreach(db, sc, me) is { } b ? Refuse(db, b) : null;

    /// <summary>
    /// After UseKeyScopes: a request made WITH an API key or a connected app's token
    /// (REST or MCP) is refused when the key owner's plan leaves API and MCP out.
    /// </summary>
    public static IApplicationBuilder UsePlanApiGate(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            if (ctx.User.Identity?.IsAuthenticated == true && ApiKeyAuth.IsApiKey(ctx.User))
            {
                var db = ctx.RequestServices.GetRequiredService<AppDbContext>();
                var sc = ctx.RequestServices.GetRequiredService<ScopingService>();
                if (ApiBreach(db, sc, ctx.User) is { } b)
                {
                    await Refuse(db, b).ExecuteAsync(ctx);
                    return;
                }
            }
            await next(ctx);
        });
}
