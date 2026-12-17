using System.Security.Claims;
using System.Text.Json;
using ChatBranch.Api.Auth;
using ChatBranch.Data;
using ChatBranch.Data.Ai;
using ChatBranch.Data.Integrations;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;

namespace ChatBranch.Api.Endpoints;

/// <summary>
/// Monthly plans, bought online (<see cref="PlanSubscriptions"/>). The gate is the one
/// buying AI credit uses — <c>billing.topup</c> (a company admin, for their own companies)
/// or <c>billing.manage</c> — and the same rule picks the companies the caller may buy for.
/// <list type="bullet">
/// <item><c>GET /api/billing/plan</c> — the plans for sale, and per company: the plan
/// it is on, whether it renews, the open checkout and the receipts.</item>
/// <item><c>POST /api/billing/plan/checkout</c> — open a Stripe Checkout for one plan
/// (spends money: no MCP tool).</item>
/// <item><c>POST /api/billing/plan/cancel</c> / <c>…/resume</c> — stop or keep renewing
/// at the end of the paid month.</item>
/// <item><c>POST /api/billing/plan/refresh</c> — re-read the caller's subscriptions from
/// Stripe now (the billing page calls it when Stripe sends the buyer back).</item>
/// </list>
/// The webhook is the existing <c>POST /api/integrations/webhooks/stripe</c>.
/// </summary>
public static class PlanSubscriptionEndpoints
{
    private const string Note =
        "Plans are paid monthly on Stripe's own checkout page, by card. The plan starts as soon as Stripe confirms "
        + "the first payment and renews every month until it is cancelled; cancelling keeps it until the end of the "
        + "paid month. Each payment's receipt is listed under the company.";

    public static void MapPlanSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        var caps = new[] { AiCreditTopupEndpoints.TopupCap, AiCreditTopupEndpoints.ManageCap };

        app.MapGet("/api/billing/plan", async (string? company, AppDbContext db, ScopingService sc, ClaimsPrincipal me) =>
        {
            var (snap, buyable, error) = await ScopeAsync(db, sc, me, company);
            if (error != null) return error;
            var ids = buyable.ToList();
            var rows = await db.PlanSubscriptions.AsNoTracking().Where(s => ids.Contains(s.EntityId))
                .OrderByDescending(s => s.Id).ToListAsync();
            var invoices = await db.PlanInvoices.AsNoTracking().Where(i => ids.Contains(i.EntityId))
                .OrderByDescending(i => i.PeriodStart ?? i.CreatedAt).ToListAsync();
            var now = DateTime.UtcNow;
            return Results.Ok(new
            {
                ready = PlanSubscriptions.NotReady(sc) == null,
                reason = PlanSubscriptions.NotReady(sc),
                mode = StripeConfig.Mode(sc),
                currency = snap.Currency.Trim().ToUpperInvariant(),
                plans = PlanSubscriptions.ForSale(db, sc).Select(OfferJson).ToList(),
                companies = ids.Select(id => (Id: id, Info: snap.Entities[id]))
                    .OrderBy(c => c.Info.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(c =>
                    {
                        var mine = rows.Where(r => r.EntityId == c.Id).ToList();
                        var current = mine.FirstOrDefault(r => PlanSubscriptionStatuses.Running.Contains(r.Status));
                        var pending = mine.FirstOrDefault(r => r.Status == PlanSubscriptionStatuses.Created
                                                               && r.CheckoutUrl.Length > 0
                                                               && r.CreatedAt > now - PlanSubscriptions.SessionLifetime);
                        return new
                        {
                            id = c.Id,
                            name = c.Info.Name,
                            slug = c.Info.Slug,
                            current = current == null ? null : RowJson(current),
                            pending = pending == null ? null : RowJson(pending),
                            history = mine.Take(10).Select(RowJson).ToList(),
                            invoices = invoices.Where(i => i.EntityId == c.Id).Take(24).Select(InvoiceJson).ToList(),
                        };
                    }).ToList(),
                note = Note,
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability(caps);

        app.MapPost("/api/billing/plan/checkout", async (JsonElement body, HttpContext ctx, AppDbContext db,
            ScopingService sc, ClaimsPrincipal me) =>
        {
            if (body.ValueKind != JsonValueKind.Object) return Bad("Send {company, plan}.");
            var (companyId, name, err) = await OneCompanyAsync(db, sc, me, Str(body, "company"));
            if (err != null) return err;
            var plan = Str(body, "plan");
            var username = me.Identity?.Name ?? "";
            var user = await db.Users.AsNoTracking().Where(u => u.Username == username)
                .Select(u => new { u.Id, u.Email }).FirstOrDefaultAsync();
            var result = await PlanSubscriptions.CreateCheckoutAsync(db, sc, Stripe(ctx),
                new PlanSubscriptions.CheckoutRequest(companyId, name, plan, user?.Email ?? "",
                    AiCreditTopupEndpoints.SafeReturn(ctx, Str(body, "success_url"), "/billing?plan_checkout=success"),
                    AiCreditTopupEndpoints.SafeReturn(ctx, Str(body, "cancel_url"), "/billing?plan_checkout=cancel"),
                    user?.Id, username));
            if (!result.Ok) return Results.Json(new { detail = result.Error }, statusCode: result.Status);
            return Results.Ok(new { ok = true, replayed = result.Replayed, url = result.Row!.CheckoutUrl, subscription = RowJson(result.Row) });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability(caps);

        foreach (var (path, cancel) in new[] { ("/api/billing/plan/cancel", true), ("/api/billing/plan/resume", false) })
            app.MapPost(path, async (JsonElement body, HttpContext ctx, AppDbContext db, ScopingService sc,
                ClaimsPrincipal me) =>
            {
                var (companyId, name, err) = await OneCompanyAsync(db, sc, me,
                    body.ValueKind == JsonValueKind.Object ? Str(body, "company") : "");
                if (err != null) return err;
                var running = await PlanSubscriptions.RunningAsync(db, companyId);
                var row = running.FirstOrDefault();
                if (row == null)
                    return Results.Json(new { detail = $"{name} has no plan running." }, statusCode: 409);
                var result = await PlanSubscriptions.SetCancelAsync(db, sc, Stripe(ctx), row, cancel, me.Identity?.Name ?? "");
                if (!result.Ok) return Results.Json(new { detail = result.Error }, statusCode: result.Status);
                return Results.Ok(new { ok = true, subscription = RowJson(result.Row!) });
            }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability(caps);

        app.MapPost("/api/billing/plan/refresh", async (JsonElement body, HttpContext ctx, AppDbContext db,
            ScopingService sc, ClaimsPrincipal me) =>
        {
            var company = body.ValueKind == JsonValueKind.Object ? Str(body, "company") : "";
            var (_, buyable, error) = await ScopeAsync(db, sc, me, company);
            if (error != null) return error;
            var ids = buyable.ToList();
            var since = DateTime.UtcNow - TimeSpan.FromHours(25);
            var throttle = DateTime.UtcNow - TimeSpan.FromSeconds(20);
            var rows = await db.PlanSubscriptions.AsNoTracking()
                .Where(s => ids.Contains(s.EntityId)
                            && (PlanSubscriptionStatuses.Running.Contains(s.Status)
                                || (s.Status == PlanSubscriptionStatuses.Created && s.SessionId != "" && s.CreatedAt > since))
                            && (s.LastSyncedAt == null || s.LastSyncedAt < throttle))
                .OrderByDescending(s => s.Id).Take(10).ToListAsync();
            var stripe = Stripe(ctx);
            foreach (var row in rows)
            {
                try { await PlanSubscriptions.SyncAsync(db, sc, stripe, row); }
                catch (Exception ex) when (ex is not OperationCanceledException) { db.ChangeTracker.Clear(); }
            }
            return Results.Ok(new { ok = true, refreshed = rows.Count });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireAnyCapability(caps);
    }

    // ---- helpers ----------------------------------------------------------------------

    internal static IStripeGateway Stripe(HttpContext ctx) =>
        ctx.RequestServices.GetService<IStripeGateway>()
        ?? new StripeHttpGateway(ctx.RequestServices.GetRequiredService<IHttpClientFactory>());

    private static async Task<(AiCredit.Snapshot Snap, HashSet<int> Buyable, IResult? Error)> ScopeAsync(
        AppDbContext db, ScopingService sc, ClaimsPrincipal me, string? company)
    {
        var who = await AiCreditTopupEndpoints.CallerAsync(db, me);
        var snap = await AiCredit.LoadAsync(db, sc);
        var buyable = AiCreditTopupEndpoints.Buyable(db, me, who, snap);
        if (!string.IsNullOrWhiteSpace(company))
        {
            var id = AiCreditTopupEndpoints.ResolveEntity(snap, company);
            if (id == null || snap.Entities[id.Value].ParentId != null)
                return (snap, buyable, Bad($"Unknown company '{company}' — use a top-level entity slug or id."));
            if (!buyable.Contains(id.Value))
                return (snap, buyable, Results.Json(new { detail = "That company is outside your scope." }, statusCode: 403));
            buyable = new HashSet<int> { id.Value };
        }
        return (snap, buyable, null);
    }

    private static async Task<(int Id, string Name, IResult? Error)> OneCompanyAsync(AppDbContext db, ScopingService sc,
        ClaimsPrincipal me, string company)
    {
        var who = await AiCreditTopupEndpoints.CallerAsync(db, me);
        if (who.IsCustomer)
            return (0, "", Results.Json(new { detail = "A customer login cannot buy a plan." }, statusCode: 403));
        var (snap, buyable, error) = await ScopeAsync(db, sc, me, company);
        if (error != null) return (0, "", error);
        if (company.Length == 0 && buyable.Count != 1)
            return (0, "", Bad("Which company? Send company (a top-level entity's slug or id)."));
        var id = buyable.First();
        return (id, snap.NameOf(id), null);
    }

    internal static object OfferJson(PlanSubscriptions.Offer o) => new
    {
        slug = o.Slug,
        label = o.Label,
        price = o.Price,
        currency = o.Currency,
        limits = o.Limits,
        limits_summary = o.LimitsSummary,
    };

    private static double Major(int minor, string currency) =>
        minor / (double)(StripeConfig.MinorFactor(currency) ?? 100);

    private static object RowJson(PlanSubscription s) => new
    {
        id = s.Id,
        plan = s.PlanSlug,
        plan_label = s.PlanLabel,
        status = s.Status,
        stripe_status = s.StripeStatus,
        detail = s.StatusDetail,
        mode = s.Mode,
        price = Major(s.AmountMinor, s.Currency),
        currency = s.Currency,
        cancel_at_period_end = s.CancelAtPeriodEnd,
        current_period_end = s.CurrentPeriodEnd,
        checkout_url = s.Status == PlanSubscriptionStatuses.Created ? s.CheckoutUrl : "",
        started_at = s.StartedAt,
        ended_at = s.EndedAt,
        created_at = s.CreatedAt,
        created_by = s.CreatedBy,
    };

    private static object InvoiceJson(PlanInvoice i) => new
    {
        id = i.Id,
        number = i.Number,
        status = i.Status,
        amount = Major(i.AmountMinor, i.Currency),
        currency = i.Currency,
        hosted_url = i.HostedUrl,
        pdf_url = i.PdfUrl,
        period_start = i.PeriodStart,
        period_end = i.PeriodEnd,
        paid_at = i.PaidAt,
    };

    private static string Str(JsonElement body, string name) =>
        body.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => (v.GetString() ?? "").Trim(),
                JsonValueKind.Number => v.ToString(),
                _ => "",
            }
            : "";

    private static IResult Bad(string detail) => Results.BadRequest(new { detail });
}
