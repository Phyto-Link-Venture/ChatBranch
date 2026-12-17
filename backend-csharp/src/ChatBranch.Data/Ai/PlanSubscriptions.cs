using System.Globalization;
using System.Text.Json;
using ChatBranch.Data.Audit;
using ChatBranch.Data.Integrations;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;

namespace ChatBranch.Data.Ai;

/// <summary>
/// Monthly plan subscriptions: a company buys one of the organization's flat-priced
/// price books (Starter, Growth, Pro…) with Stripe Checkout in <c>subscription</c> mode,
/// and Stripe charges the card every month after that.
///
/// <para><b>What a paid plan does.</b> Activation ASSIGNS the plan's price book to the
/// company (<see cref="AiPriceBookAssignment"/> + <see cref="AiPriceBooks.SyncTerms"/>), so
/// the plan limits (<c>PlanLimits</c>) and the AI bill follow it with no other wiring, and
/// lifts the AI spending cap a self sign-up starts with (the plan's own AI-reply limit
/// replaces it). Ending takes the assignment off again and puts the cap back.</para>
///
/// <para><b>Three ways the state is learnt</b>, any one of which is enough: the webhook
/// (<c>checkout.session.*</c> with <c>mode = subscription</c>, <c>customer.subscription.*</c>,
/// <c>invoice.*</c> — dispatched from the one Stripe endpoint), the buyer's return to the
/// billing page (which refreshes that company's rows), and <see cref="SyncDueAsync"/> on a
/// timer, which reads each running subscription, its invoices and any checkout still open
/// straight from Stripe. So a renewal, a failed payment or a cancellation is noticed even
/// on a Stripe webhook that was only set up for AI-credit top-ups.</para>
///
/// <para>Every move is a conditional UPDATE on the row's status, so a webhook and a sync
/// that race apply it once.</para>
/// </summary>
public static class PlanSubscriptions
{
    public const string Actor = "stripe";
    /// <summary>How long a plan checkout stays payable (Stripe allows up to 24 h).</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(23);
    /// <summary>A running subscription is re-read from Stripe this often.</summary>
    public static readonly TimeSpan SyncEvery = TimeSpan.FromHours(6);
    /// <summary>An open checkout is re-read this often (a missed webhook still activates).</summary>
    public static readonly TimeSpan OpenSyncEvery = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Sends the receipt email for a paid invoice (set by the API at boot; it owns the
    /// mail transport). Called at most once per invoice. Null = no email.
    /// </summary>
    public static Func<AppDbContext, ScopingService, PlanSubscription, PlanInvoice, Task>? ReceiptSender { get; set; }

    // ======================= what is for sale ================================

    /// <summary>One plan a company can buy online.</summary>
    public sealed record Offer(string Slug, string Label, double Price, string Currency, int AmountMinor,
        PlanLimits? Limits, string LimitsSummary, string Note);

    /// <summary>
    /// The plans for sale: ACTIVE price books priced <c>flat</c> with a price above
    /// zero (flat amount + monthly fee), cheapest first. A usage-priced plan has no fixed
    /// monthly price to charge, so it is never sold online.
    /// </summary>
    public static List<Offer> ForSale(AppDbContext db, ScopingService sc)
    {
        var currency = AiBilling.Load(sc).Currency.Trim().ToUpperInvariant();
        var factor = StripeConfig.MinorFactor(currency) ?? 100;
        return db.AiPriceBooks.AsNoTracking()
            .Where(p => p.IsActive && p.Mode == AiPriceModes.Flat)
            .ToList()
            .Select(p => (Row: p, Price: Math.Round(p.FlatAmount + p.MonthlyFee, 2, MidpointRounding.AwayFromZero)))
            .Where(x => x.Price > 0)
            .OrderBy(x => x.Price).ThenBy(x => x.Row.Slug, StringComparer.Ordinal)
            .Select(x =>
            {
                var limits = PlanLimits.Parse(x.Row.Limits);
                return new Offer(x.Row.Slug, x.Row.Label.Length > 0 ? x.Row.Label : x.Row.Slug, x.Price, currency,
                    (int)Math.Round(x.Price * factor, MidpointRounding.AwayFromZero),
                    limits, limits?.Describe() ?? "", "");
            })
            .ToList();
    }

    /// <summary>Why plans cannot be bought online right now, or null when they can.</summary>
    public static string? NotReady(ScopingService sc)
    {
        var secret = StripeConfig.SecretKey(sc);
        var mode = StripeConfig.Mode(sc);
        if (secret.Length == 0)
            return "Online plan payments are not set up: the platform's Stripe secret key is not configured.";
        if (!StripeConfig.KeyMatchesMode(secret, mode))
            return $"The configured Stripe key is not a {mode}-mode key — plan payments are refused until they agree.";
        if (StripeConfig.WebhookSecret(sc).Length == 0)
            return "Online plan payments are not set up: the Stripe webhook signing secret is not configured.";
        var currency = AiBilling.Load(sc).Currency;
        if (StripeConfig.MinorFactor(currency) == null)
            return $"Stripe does not support the billing currency {currency} for plans.";
        return null;
    }

    /// <summary>The company's running subscriptions (normally one; two for a moment during a plan change).</summary>
    public static Task<List<PlanSubscription>> RunningAsync(AppDbContext db, int companyId, CancellationToken ct = default) =>
        db.PlanSubscriptions.AsNoTracking()
            .Where(s => s.EntityId == companyId && PlanSubscriptionStatuses.Running.Contains(s.Status))
            .OrderByDescending(s => s.Id).ToListAsync(ct);

    // ======================= opening a checkout ==============================

    public sealed record CheckoutRequest(int CompanyId, string CompanyName, string PlanSlug, string Email,
        string SuccessUrl, string CancelUrl, int? UserId, string UserName);

    public sealed record Result(PlanSubscription? Row, string? Error, int Status, bool Replayed = false)
    {
        public bool Ok => Error == null;
    }

    private static Result Fail(int status, string error) => new(null, error, status);

    private static string WithQuery(string url, string key, string value) =>
        $"{url}{(url.Contains('?') ? "&" : "?")}{key}={Uri.EscapeDataString(value)}";

    /// <summary>
    /// Open a Stripe Checkout Session for <paramref name="r"/>'s plan. A company already
    /// on a DIFFERENT plan is changing plan: the new subscription reuses its Stripe
    /// customer, and the old one is cancelled (prorated) once the new one is paid. The
    /// same buyer asking again for the same plan within the session's life gets the
    /// checkout already open (a double click never opens two).
    /// </summary>
    public static async Task<Result> CreateCheckoutAsync(AppDbContext db, ScopingService sc, IStripeGateway stripe,
        CheckoutRequest r, CancellationToken ct = default)
    {
        if (NotReady(sc) is string notReady) return Fail(503, notReady);
        var slug = AiPriceBooks.NormalizeSlug(r.PlanSlug);
        var offer = ForSale(db, sc).FirstOrDefault(o => o.Slug == slug);
        if (offer == null)
            return Fail(400, slug.Length == 0 ? "Choose a plan." : $"The plan '{r.PlanSlug}' isn't for sale.");

        var running = await RunningAsync(db, r.CompanyId, ct);
        if (running.Any(s => s.PlanSlug == slug))
            return Fail(409, $"{r.CompanyName} is already on the {offer.Label} plan.");
        var replaces = running.FirstOrDefault();

        var now = DateTime.UtcNow;
        var recent = now - SessionLifetime + TimeSpan.FromMinutes(30);
        var open = await db.PlanSubscriptions.AsNoTracking()
            .Where(s => s.EntityId == r.CompanyId && s.PlanSlug == slug && s.Status == PlanSubscriptionStatuses.Created
                        && s.CheckoutUrl != "" && s.CreatedAt > recent && s.CreatedByUserId == r.UserId)
            .OrderByDescending(s => s.Id).FirstOrDefaultAsync(ct);
        if (open != null && open.AmountMinor == offer.AmountMinor && open.ReplacesId == replaces?.Id)
            return new Result(open, null, 200, Replayed: true);

        var customer = replaces?.CustomerId ?? "";
        if (customer.Length == 0)
            customer = await db.PlanSubscriptions.AsNoTracking()
                .Where(s => s.EntityId == r.CompanyId && s.CustomerId != "")
                .OrderByDescending(s => s.Id).Select(s => s.CustomerId).FirstOrDefaultAsync(ct) ?? "";

        var row = new PlanSubscription
        {
            Uuid = Guid.NewGuid().ToString("N"),
            EntityId = r.CompanyId,
            PlanSlug = offer.Slug,
            PlanLabel = offer.Label,
            Mode = StripeConfig.Mode(sc),
            AmountMinor = offer.AmountMinor,
            Currency = offer.Currency,
            Status = PlanSubscriptionStatuses.Created,
            CustomerId = customer,
            ReplacesId = replaces?.Id,
            CreatedByUserId = r.UserId,
            CreatedBy = r.UserName ?? "",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.PlanSubscriptions.Add(row);
        await db.SaveChangesAsync(ct);
        db.Entry(row).State = EntityState.Detached;

        var id = row.Id.ToString(CultureInfo.InvariantCulture);
        var company = r.CompanyId.ToString(CultureInfo.InvariantCulture);
        var name = $"ChatBranch {offer.Label} plan";
        var form = new Dictionary<string, string>
        {
            ["mode"] = "subscription",
            ["client_reference_id"] = row.Uuid,
            ["success_url"] = WithQuery(r.SuccessUrl, "subscription", id),
            ["cancel_url"] = WithQuery(r.CancelUrl, "subscription", id),
            ["expires_at"] = new DateTimeOffset(DateTime.SpecifyKind(now + SessionLifetime, DateTimeKind.Utc))
                .ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            ["line_items[0][quantity]"] = "1",
            ["line_items[0][price_data][currency]"] = row.Currency.ToLowerInvariant(),
            ["line_items[0][price_data][unit_amount]"] = row.AmountMinor.ToString(CultureInfo.InvariantCulture),
            ["line_items[0][price_data][recurring][interval]"] = "month",
            ["line_items[0][price_data][product_data][name]"] = name.Length <= 200 ? name : name[..200],
            ["metadata[plan_subscription]"] = row.Uuid,
            ["metadata[entity_id]"] = company,
            ["metadata[plan]"] = offer.Slug,
            ["subscription_data[metadata][plan_subscription]"] = row.Uuid,
            ["subscription_data[metadata][entity_id]"] = company,
            ["subscription_data[metadata][plan]"] = offer.Slug,
            ["subscription_data[description]"] = $"{name} — {r.CompanyName}".Length <= 500
                ? $"{name} — {r.CompanyName}" : name,
        };
        if (offer.LimitsSummary.Length > 0)
            form["line_items[0][price_data][product_data][description]"] =
                offer.LimitsSummary.Length <= 300 ? offer.LimitsSummary : offer.LimitsSummary[..300];
        if (customer.Length > 0) form["customer"] = customer;
        else if (r.Email.Length is > 3 and <= 254 && r.Email.Contains('@')) form["customer_email"] = r.Email;

        var res = await stripe.CreateCheckoutSessionAsync(StripeConfig.SecretKey(sc), form, "chatbranch-plan-" + row.Uuid, ct);
        var sessionId = res.Ok ? ProviderHttp.JsonField(res.Body, "id") : "";
        var url = res.Ok ? ProviderHttp.JsonField(res.Body, "url") : "";
        now = DateTime.UtcNow;
        if (!res.Ok || sessionId.Length == 0 || url.Length == 0)
        {
            var detail = res.Ok ? "Stripe answered without a session id or URL." : res.Body;
            await db.PlanSubscriptions.Where(s => s.Id == row.Id && s.Status == PlanSubscriptionStatuses.Created)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, res.Refused ? PlanSubscriptionStatuses.Failed : PlanSubscriptionStatuses.Created)
                    .SetProperty(x => x.StatusDetail, AuditTrail.Cap(detail, 500))
                    .SetProperty(x => x.UpdatedAt, now), ct);
            AuditTrail.Write(db, "billing.plan.checkout_failed", $"plan_subscription:{id}",
                $"Stripe could not open a checkout for the {offer.Label} plan for {r.CompanyName}: {detail}",
                entityId: r.CompanyId);
            return Fail(502, $"Stripe could not open the checkout: {detail}");
        }
        await db.PlanSubscriptions.Where(s => s.Id == row.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.SessionId, sessionId)
                .SetProperty(x => x.CheckoutUrl, url)
                .SetProperty(x => x.UpdatedAt, now), ct);
        AuditTrail.Write(db, "billing.plan.checkout", $"plan_subscription:{id}",
            $"Opened a {row.Mode}-mode Stripe checkout for the {offer.Label} plan "
            + $"({AiCredit.Money(row.Currency, offer.Price)} a month) for {r.CompanyName}"
            + (replaces != null ? $", replacing {replaces.PlanLabel}" : "") + $" ({sessionId})",
            entityId: r.CompanyId);
        return new Result(await db.PlanSubscriptions.AsNoTracking().FirstAsync(s => s.Id == row.Id, ct), null, 200);
    }

    // ======================= JSON helpers ====================================

    internal static string Str(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? "",
                JsonValueKind.Number => v.ToString(),
                JsonValueKind.Object => v.TryGetProperty("id", out var inner) && inner.ValueKind == JsonValueKind.String
                    ? inner.GetString() ?? "" : "",
                _ => "",
            }
            : "";

    internal static long Long(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
        && v.TryGetInt64(out var n) ? n : -1;

    private static bool Bool(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static JsonElement Obj(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object
            ? v : default;

    private static JsonElement FirstOf(JsonElement list) =>
        list.ValueKind == JsonValueKind.Object && list.TryGetProperty("data", out var d)
        && d.ValueKind == JsonValueKind.Array && d.GetArrayLength() > 0 ? d[0] : default;

    private static DateTime? Unix(long seconds) =>
        seconds > 0 ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : null;

    /// <summary>A subscription's period end: top level on older API versions, on its first item on newer ones.</summary>
    internal static DateTime? PeriodEnd(JsonElement sub)
    {
        var top = Long(sub, "current_period_end");
        if (top > 0) return Unix(top);
        return Unix(Long(FirstOf(Obj(sub, "items")), "current_period_end"));
    }

    /// <summary>An invoice's subscription id: top level on older API versions, under parent on newer ones.</summary>
    internal static string InvoiceSubscription(JsonElement inv)
    {
        var top = Str(inv, "subscription");
        if (top.Length > 0) return top;
        return Str(Obj(Obj(inv, "parent"), "subscription_details"), "subscription");
    }

    private static string MetaUuid(JsonElement o) => Str(Obj(o, "metadata"), "plan_subscription");

    // ======================= finding rows ====================================

    private static async Task<PlanSubscription?> BySessionAsync(AppDbContext db, string sessionId, string reference,
        CancellationToken ct)
    {
        if (sessionId.Length > 0
            && await db.PlanSubscriptions.AsNoTracking().FirstOrDefaultAsync(s => s.SessionId == sessionId, ct)
                is PlanSubscription byId)
            return byId;
        return reference.Length == 0 ? null
            : await db.PlanSubscriptions.AsNoTracking().FirstOrDefaultAsync(s => s.Uuid == reference, ct);
    }

    private static async Task<PlanSubscription?> BySubscriptionAsync(AppDbContext db, string subscriptionId, string uuid,
        CancellationToken ct)
    {
        if (subscriptionId.Length > 0
            && await db.PlanSubscriptions.AsNoTracking().Where(s => s.SubscriptionId == subscriptionId)
                .OrderByDescending(s => s.Id).FirstOrDefaultAsync(ct) is PlanSubscription bySub)
            return bySub;
        return uuid.Length == 0 ? null
            : await db.PlanSubscriptions.AsNoTracking().FirstOrDefaultAsync(s => s.Uuid == uuid, ct);
    }

    private static string CompanyName(AppDbContext db, int entityId) =>
        db.Entities.AsNoTracking().Where(e => e.Id == entityId).Select(e => e.Name).FirstOrDefault()
        ?? $"#{entityId.ToString(CultureInfo.InvariantCulture)}";

    // ======================= the moves =======================================

    /// <summary>
    /// A paid checkout: <c>created → active</c> (once), then the plan is assigned to the
    /// company, the sign-up AI cap lifted, and a plan this one replaces cancelled.
    /// </summary>
    public static async Task<bool> ActivateAsync(AppDbContext db, ScopingService sc, IStripeGateway stripe,
        PlanSubscription row, string subscriptionId, string customerId, DateTime? periodEnd, string evt,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var sub = subscriptionId.Length > 0 ? subscriptionId : row.SubscriptionId;
        var cus = customerId.Length > 0 ? customerId : row.CustomerId;
        var flipped = await db.PlanSubscriptions
            .Where(s => s.Id == row.Id && s.Status == PlanSubscriptionStatuses.Created)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, PlanSubscriptionStatuses.Active)
                .SetProperty(x => x.StripeStatus, "active")
                .SetProperty(x => x.SubscriptionId, sub)
                .SetProperty(x => x.CustomerId, cus)
                .SetProperty(x => x.CurrentPeriodEnd, periodEnd ?? now.AddMonths(1))
                .SetProperty(x => x.StatusDetail, "")
                .SetProperty(x => x.LastEventId, evt)
                .SetProperty(x => x.StartedAt, now)
                .SetProperty(x => x.UpdatedAt, now), ct);
        if (flipped == 0) return false;

        var who = CompanyName(db, row.EntityId);
        AssignPlan(db, sc, row.EntityId, row.PlanSlug);
        var lifted = LiftSignupCap(sc, db, row.EntityId);
        if (lifted != null)
            await db.PlanSubscriptions.Where(s => s.Id == row.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LiftedAiCap, lifted), ct);

        string replacedNote = "";
        if (row.ReplacesId is int oldId
            && await db.PlanSubscriptions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == oldId, ct) is { } old
            && PlanSubscriptionStatuses.Running.Contains(old.Status))
        {
            var ok = old.SubscriptionId.Length == 0 || (await stripe.RequestAsync(StripeConfig.SecretKey(sc),
                HttpMethod.Delete, $"/v1/subscriptions/{Uri.EscapeDataString(old.SubscriptionId)}",
                new Dictionary<string, string> { ["prorate"] = "true" }, ct: ct)).Ok;
            if (ok)
            {
                await db.PlanSubscriptions.Where(s => s.Id == old.Id && PlanSubscriptionStatuses.Running.Contains(s.Status))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Status, PlanSubscriptionStatuses.Ended)
                        .SetProperty(x => x.StripeStatus, "canceled")
                        .SetProperty(x => x.StatusDetail, $"Replaced by the {row.PlanLabel} plan.")
                        .SetProperty(x => x.EndedAt, now)
                        .SetProperty(x => x.UpdatedAt, now), ct);
                // the lifted cap moves to the new subscription, so ending THAT one puts it back
                if (old.LiftedAiCap is double cap)
                    await db.PlanSubscriptions.Where(s => s.Id == row.Id && s.LiftedAiCap == null)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.LiftedAiCap, cap), ct);
                replacedNote = $", replacing {old.PlanLabel} (cancelled at Stripe, unused time credited)";
            }
            else
            {
                replacedNote = $". The old {old.PlanLabel} subscription ({old.SubscriptionId}) could NOT be cancelled "
                               + "at Stripe — cancel it there by hand so the company is not charged twice";
                Notify(db, row.EntityId, $"Cancel {who}'s old plan in Stripe",
                    $"{who} moved to {row.PlanLabel}, but Stripe did not cancel the old {old.PlanLabel} subscription "
                    + $"{old.SubscriptionId}. Cancel it in the Stripe dashboard.", superadminsOnly: true,
                    refKey: $"plan-replace:{old.Id}");
            }
        }

        AuditTrail.Write(db, "billing.plan.activated", $"plan_subscription:{row.Id}",
            $"{who} subscribed to the {row.PlanLabel} plan ({AiCredit.Money(row.Currency, row.AmountMinor / (double)(StripeConfig.MinorFactor(row.Currency) ?? 100))} "
            + $"a month, Stripe {row.Mode} {sub}){replacedNote}"
            + (lifted != null ? $"; the sign-up AI cap ({lifted:0.##}) was lifted — the plan's limits apply" : ""),
            actor: Actor, source: AuditSources.Webhook, entityId: row.EntityId);
        Notify(db, row.EntityId, $"{who} is on the {row.PlanLabel} plan",
            $"Payment received: {who} subscribed to {row.PlanLabel} "
            + $"({AiCredit.Money(row.Currency, row.AmountMinor / (double)(StripeConfig.MinorFactor(row.Currency) ?? 100))} a month).",
            refKey: $"plan:{row.Id}");
        return true;
    }

    /// <summary>Running → ended: take the plan off (unless another running plan holds it) and restore the sign-up cap.</summary>
    public static async Task<bool> EndAsync(AppDbContext db, ScopingService sc, PlanSubscription row, string stripeStatus,
        string detail, string evt, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var flipped = await db.PlanSubscriptions
            .Where(s => s.Id == row.Id && PlanSubscriptionStatuses.Running.Contains(s.Status))
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, PlanSubscriptionStatuses.Ended)
                .SetProperty(x => x.StripeStatus, stripeStatus)
                .SetProperty(x => x.StatusDetail, AuditTrail.Cap(detail, 500))
                .SetProperty(x => x.LastEventId, evt)
                .SetProperty(x => x.EndedAt, now)
                .SetProperty(x => x.UpdatedAt, now), ct);
        if (flipped == 0) return false;
        var others = await db.PlanSubscriptions.AsNoTracking()
            .AnyAsync(s => s.EntityId == row.EntityId && s.Id != row.Id
                           && PlanSubscriptionStatuses.Running.Contains(s.Status), ct);
        var who = CompanyName(db, row.EntityId);
        if (!others)
        {
            UnassignPlan(db, sc, row.EntityId, row.PlanSlug);
            if (row.LiftedAiCap is double cap && cap > 0) RestoreSignupCap(sc, row.EntityId, cap);
        }
        AuditTrail.Write(db, "billing.plan.ended", $"plan_subscription:{row.Id}",
            $"{who}'s {row.PlanLabel} plan ended ({detail})"
            + (!others ? " — the plan was taken off the company" : "")
            + (!others && row.LiftedAiCap is double c2 && c2 > 0 ? $" and its AI cap ({c2:0.##}) restored" : ""),
            actor: Actor, source: AuditSources.Webhook, entityId: row.EntityId);
        Notify(db, row.EntityId, $"{who}'s {row.PlanLabel} plan has ended",
            $"{detail} Choose a plan again on the Billing page to keep using it.", refKey: $"plan:{row.Id}");
        return true;
    }

    /// <summary>Stripe's own subscription state applied to a row (webhook or sync).</summary>
    public static async Task ApplySubscriptionAsync(AppDbContext db, ScopingService sc, IStripeGateway stripe,
        PlanSubscription row, JsonElement sub, string evt, CancellationToken ct = default)
    {
        var status = Str(sub, "status");
        var subId = Str(sub, "id");
        var customer = Str(sub, "customer");
        var cancelAtEnd = Bool(sub, "cancel_at_period_end") || Long(sub, "cancel_at") > 0;
        var periodEnd = PeriodEnd(sub);
        var now = DateTime.UtcNow;

        if (row.Status == PlanSubscriptionStatuses.Created)
        {
            if (status is "active" or "trialing")
                await ActivateAsync(db, sc, stripe, row, subId, customer, periodEnd, evt, ct);
            else if (status is "incomplete_expired" or "canceled")
                await db.PlanSubscriptions.Where(s => s.Id == row.Id && s.Status == PlanSubscriptionStatuses.Created)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Status, PlanSubscriptionStatuses.Expired)
                        .SetProperty(x => x.StripeStatus, status)
                        .SetProperty(x => x.StatusDetail, "The first payment never went through.")
                        .SetProperty(x => x.UpdatedAt, now), ct);
            return;
        }
        if (!PlanSubscriptionStatuses.Running.Contains(row.Status)) return;

        switch (status)
        {
            case "canceled" or "unpaid" or "incomplete_expired":
                await EndAsync(db, sc, row, status,
                    status == "unpaid" ? "Stripe could not collect the monthly payment." :
                    row.CancelAtPeriodEnd || cancelAtEnd ? "It was cancelled and the paid month is over." :
                    "The subscription was cancelled.", evt, ct);
                return;
            case "past_due":
                var toPastDue = await db.PlanSubscriptions
                    .Where(s => s.Id == row.Id && s.Status == PlanSubscriptionStatuses.Active)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, PlanSubscriptionStatuses.PastDue), ct);
                if (toPastDue == 1) NotifyPastDue(db, row);
                break;
            case "active" or "trialing":
                await db.PlanSubscriptions.Where(s => s.Id == row.Id && s.Status == PlanSubscriptionStatuses.PastDue)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, PlanSubscriptionStatuses.Active), ct);
                break;
        }
        await db.PlanSubscriptions.Where(s => s.Id == row.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.StripeStatus, status)
                .SetProperty(x => x.CancelAtPeriodEnd, cancelAtEnd)
                .SetProperty(x => x.CurrentPeriodEnd, periodEnd ?? row.CurrentPeriodEnd)
                .SetProperty(x => x.SubscriptionId, subId.Length > 0 ? subId : row.SubscriptionId)
                .SetProperty(x => x.CustomerId, customer.Length > 0 ? customer : row.CustomerId)
                .SetProperty(x => x.UpdatedAt, now), ct);
        if (cancelAtEnd != row.CancelAtPeriodEnd)
            AuditTrail.Write(db, cancelAtEnd ? "billing.plan.cancel_scheduled" : "billing.plan.resumed",
                $"plan_subscription:{row.Id}",
                cancelAtEnd
                    ? $"{CompanyName(db, row.EntityId)}'s {row.PlanLabel} plan will end"
                      + (periodEnd is DateTime pe ? $" on {pe:yyyy-MM-dd}" : " at the end of the paid month")
                    : $"{CompanyName(db, row.EntityId)}'s {row.PlanLabel} plan will renew again",
                actor: Actor, source: AuditSources.Webhook, entityId: row.EntityId);
    }

    /// <summary>
    /// Record one Stripe invoice (the receipt) for a row. A newly paid invoice brings a
    /// past-due subscription back and sends the receipt email once; a failed payment moves
    /// an active one to past due.
    /// </summary>
    public static async Task RecordInvoiceAsync(AppDbContext db, ScopingService sc, PlanSubscription row, JsonElement inv,
        bool failed, CancellationToken ct = default)
    {
        var invoiceId = Str(inv, "id");
        if (invoiceId.Length == 0) return;
        var status = Str(inv, "status");
        var paid = status == "paid" || Bool(inv, "paid");
        if (failed && !paid) status = "failed";
        var amount = (int)Math.Max(0, paid ? Long(inv, "amount_paid") : Long(inv, "amount_due"));
        var line = FirstOf(Obj(inv, "lines"));
        var period = Obj(line, "period");
        var periodStart = Unix(Long(period, "start")) ?? Unix(Long(inv, "period_start"));
        var periodEnd = Unix(Long(period, "end")) ?? Unix(Long(inv, "period_end"));
        var paidAt = Unix(Long(Obj(inv, "status_transitions"), "paid_at"));
        var now = DateTime.UtcNow;

        var existing = await db.PlanInvoices.FirstOrDefaultAsync(i => i.InvoiceId == invoiceId, ct);
        var wasPaid = existing?.Status == "paid";
        if (existing == null)
        {
            existing = new PlanInvoice { InvoiceId = invoiceId, CreatedAt = now };
            db.PlanInvoices.Add(existing);
        }
        existing.SubscriptionRowId = row.Id;
        existing.EntityId = row.EntityId;
        existing.Number = Str(inv, "number");
        // a paid invoice stays paid, whatever older event arrives late
        if (!wasPaid) existing.Status = paid ? "paid" : status;
        existing.AmountMinor = amount;
        existing.Currency = (Str(inv, "currency") is { Length: 3 } c ? c : row.Currency).ToUpperInvariant();
        existing.HostedUrl = Str(inv, "hosted_invoice_url");
        existing.PdfUrl = Str(inv, "invoice_pdf");
        existing.PeriodStart = periodStart ?? existing.PeriodStart;
        existing.PeriodEnd = periodEnd ?? existing.PeriodEnd;
        if (paid) existing.PaidAt = paidAt ?? existing.PaidAt ?? now;
        existing.UpdatedAt = now;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); return; /* a concurrent delivery recorded it */ }
        db.Entry(existing).State = EntityState.Detached;

        if (paid && !wasPaid)
        {
            if (row.Status == PlanSubscriptionStatuses.PastDue)
                await db.PlanSubscriptions.Where(s => s.Id == row.Id && s.Status == PlanSubscriptionStatuses.PastDue)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, PlanSubscriptionStatuses.Active)
                        .SetProperty(x => x.StatusDetail, ""), ct);
            if (periodEnd is DateTime pe && PlanSubscriptionStatuses.Running.Contains(row.Status))
                await db.PlanSubscriptions.Where(s => s.Id == row.Id && (s.CurrentPeriodEnd == null || s.CurrentPeriodEnd < pe))
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.CurrentPeriodEnd, pe), ct);
            AuditTrail.Write(db, "billing.plan.paid", $"plan_invoice:{existing.Id}",
                $"{CompanyName(db, row.EntityId)} paid {AiCredit.Money(existing.Currency, amount / (double)(StripeConfig.MinorFactor(existing.Currency) ?? 100))} "
                + $"for the {row.PlanLabel} plan (Stripe invoice {existing.Number} {invoiceId})",
                actor: Actor, source: AuditSources.Webhook, entityId: row.EntityId);
            await SendReceiptOnceAsync(db, sc, row, existing.Id, ct);
        }
        else if (status == "failed" && row.Status == PlanSubscriptionStatuses.Active)
        {
            var moved = await db.PlanSubscriptions
                .Where(s => s.Id == row.Id && s.Status == PlanSubscriptionStatuses.Active)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, PlanSubscriptionStatuses.PastDue)
                    .SetProperty(x => x.StripeStatus, "past_due"), ct);
            if (moved == 1)
            {
                AuditTrail.Write(db, "billing.plan.payment_failed", $"plan_invoice:{existing.Id}",
                    $"{CompanyName(db, row.EntityId)}'s monthly payment for {row.PlanLabel} failed — Stripe will retry",
                    actor: Actor, source: AuditSources.Webhook, entityId: row.EntityId);
                NotifyPastDue(db, row);
            }
        }
    }

    private static async Task SendReceiptOnceAsync(AppDbContext db, ScopingService sc, PlanSubscription row, int invoiceRowId,
        CancellationToken ct)
    {
        if (ReceiptSender == null) return;
        var now = DateTime.UtcNow;
        var claimed = await db.PlanInvoices.Where(i => i.Id == invoiceRowId && i.ReceiptSentAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReceiptSentAt, now), ct);
        if (claimed != 1) return;
        try
        {
            var inv = await db.PlanInvoices.AsNoTracking().FirstAsync(i => i.Id == invoiceRowId, ct);
            await ReceiptSender(db, sc, row, inv);
        }
        catch { /* a receipt email never breaks a payment */ }
    }

    // ======================= the webhook =====================================

    public sealed record WebhookResult(int Status, object Body);

    /// <summary>Whether this event belongs to plan subscriptions (rather than AI-credit top-ups).</summary>
    public static bool Handles(string type, JsonElement obj) =>
        type.StartsWith("customer.subscription.", StringComparison.Ordinal)
        || type.StartsWith("invoice.", StringComparison.Ordinal)
        || (type.StartsWith("checkout.session.", StringComparison.Ordinal) && Str(obj, "mode") == "subscription");

    /// <summary>Peek at an event: its type and data.object (null when it isn't one).</summary>
    public static bool IsPlanEvent(byte[] raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var obj = Obj(Obj(root, "data"), "object");
            return Handles(Str(root, "type"), obj);
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// Handle one VERIFIED plan event. Every move is idempotent (conditional UPDATEs, a
    /// unique invoice id), so a retried or duplicated delivery changes nothing twice; each
    /// event is still recorded once in <c>crm_stripeevent</c>.
    /// </summary>
    public static async Task<WebhookResult> HandleWebhookAsync(AppDbContext db, ScopingService sc, IStripeGateway stripe,
        byte[] raw, CancellationToken ct = default)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(raw); }
        catch (JsonException) { return new WebhookResult(400, new { detail = "malformed event" }); }
        using (doc)
        {
            var root = doc.RootElement;
            var evt = Str(root, "id");
            var type = Str(root, "type");
            if (evt.Length == 0 || type.Length == 0)
                return new WebhookResult(400, new { detail = "an event needs an id and a type" });
            var livemode = Bool(root, "livemode");
            var mode = StripeConfig.Mode(sc);
            if (livemode != (mode == StripeConfig.Live))
                return new WebhookResult(400, new { detail = $"livemode mismatch: this endpoint accepts {mode}-mode events only" });
            if (await db.StripeEvents.AsNoTracking().AnyAsync(e => e.EventId == evt && e.Status != AiCreditTopup.EventClaimed, ct))
                return new WebhookResult(200, new { ok = true, duplicate = true });

            var obj = Obj(Obj(root, "data"), "object");
            PlanSubscription? row = null;
            var outcome = "not a ChatBranch plan";
            switch (type)
            {
                case "checkout.session.completed" or "checkout.session.async_payment_succeeded":
                    row = await BySessionAsync(db, Str(obj, "id"), Str(obj, "client_reference_id"), ct);
                    if (row == null) break;
                    if (row.SessionId.Length == 0)
                        await db.PlanSubscriptions.Where(s => s.Id == row.Id && s.SessionId == "")
                            .ExecuteUpdateAsync(s => s.SetProperty(x => x.SessionId, Str(obj, "id")), ct);
                    if (Str(obj, "payment_status") is "paid" or "no_payment_required")
                        outcome = await ActivateAsync(db, sc, stripe, row, Str(obj, "subscription"), Str(obj, "customer"),
                            null, evt, ct) ? "activated" : $"already {row.Status}";
                    else outcome = "payment not settled yet";
                    break;
                case "checkout.session.expired" or "checkout.session.async_payment_failed":
                    row = await BySessionAsync(db, Str(obj, "id"), Str(obj, "client_reference_id"), ct);
                    if (row == null) break;
                    var expired = type == "checkout.session.expired";
                    var now = DateTime.UtcNow;
                    await db.PlanSubscriptions.Where(s => s.Id == row.Id && s.Status == PlanSubscriptionStatuses.Created)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.Status, expired ? PlanSubscriptionStatuses.Expired : PlanSubscriptionStatuses.Failed)
                            .SetProperty(x => x.StatusDetail, expired ? "The checkout expired unpaid." : "The payment failed.")
                            .SetProperty(x => x.LastEventId, evt)
                            .SetProperty(x => x.UpdatedAt, now), ct);
                    outcome = expired ? "expired" : "failed";
                    break;
                case var t when t.StartsWith("customer.subscription.", StringComparison.Ordinal):
                    row = await BySubscriptionAsync(db, Str(obj, "id"), MetaUuid(obj), ct);
                    if (row == null) break;
                    await ApplySubscriptionAsync(db, sc, stripe, row, obj, evt, ct);
                    outcome = "applied " + Str(obj, "status");
                    break;
                case "invoice.paid" or "invoice.payment_succeeded" or "invoice.payment_failed" or "invoice.finalized"
                    or "invoice.voided" or "invoice.marked_uncollectible":
                    row = await BySubscriptionAsync(db, InvoiceSubscription(inv: obj),
                        Str(Obj(Obj(Obj(obj, "parent"), "subscription_details"), "metadata"), "plan_subscription"), ct);
                    if (row == null) break;
                    await RecordInvoiceAsync(db, sc, row, obj, failed: type == "invoice.payment_failed", ct);
                    outcome = "invoice recorded";
                    break;
                default:
                    outcome = "not an event plans act on";
                    break;
            }

            db.StripeEvents.Add(new StripeEvent
            {
                EventId = evt, Type = type, Livemode = livemode,
                Status = row == null ? AiCreditTopup.EventIgnored : AiCreditTopup.EventProcessed,
                Detail = AuditTrail.Cap("plan: " + outcome, 500),
                ReceivedAt = DateTime.UtcNow, ProcessedAt = DateTime.UtcNow,
            });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { db.ChangeTracker.Clear(); }
            return new WebhookResult(200, new { ok = true, plan = outcome, subscription = row?.Id });
        }
    }

    // ======================= cancelling / resuming ===========================

    /// <summary>Ask Stripe to stop (or keep) renewing at the end of the paid month.</summary>
    public static async Task<Result> SetCancelAsync(AppDbContext db, ScopingService sc, IStripeGateway stripe,
        PlanSubscription row, bool cancel, string actor, CancellationToken ct = default)
    {
        if (!PlanSubscriptionStatuses.Running.Contains(row.Status) || row.SubscriptionId.Length == 0)
            return Fail(409, "This plan isn't running.");
        if (NotReady(sc) is string notReady) return Fail(503, notReady);
        var res = await stripe.RequestAsync(StripeConfig.SecretKey(sc), HttpMethod.Post,
            $"/v1/subscriptions/{Uri.EscapeDataString(row.SubscriptionId)}",
            new Dictionary<string, string> { ["cancel_at_period_end"] = cancel ? "true" : "false" }, ct: ct);
        if (!res.Ok) return Fail(502, $"Stripe could not {(cancel ? "cancel" : "resume")} the plan: {res.Body}");
        using (var doc = JsonDocument.Parse(res.Body))
            await ApplySubscriptionAsync(db, sc, stripe, row, doc.RootElement.Clone(), "", ct);
        var fresh = await db.PlanSubscriptions.AsNoTracking().FirstAsync(s => s.Id == row.Id, ct);
        AuditTrail.Write(db, cancel ? "billing.plan.cancel" : "billing.plan.resume", $"plan_subscription:{row.Id}",
            cancel
                ? $"{actor} cancelled {CompanyName(db, row.EntityId)}'s {row.PlanLabel} plan: it ends"
                  + (fresh.CurrentPeriodEnd is DateTime pe ? $" on {pe:yyyy-MM-dd}" : " at the end of the paid month")
                : $"{actor} kept {CompanyName(db, row.EntityId)}'s {row.PlanLabel} plan: it renews again",
            entityId: row.EntityId);
        return new Result(fresh, null, 200);
    }

    // ======================= reading Stripe directly =========================

    /// <summary>
    /// Re-read one row from Stripe: an open checkout (activates a paid one whose webhook
    /// never came), or a running subscription and its recent invoices.
    /// </summary>
    public static async Task SyncAsync(AppDbContext db, ScopingService sc, IStripeGateway stripe, PlanSubscription row,
        CancellationToken ct = default)
    {
        if (NotReady(sc) != null) return;
        var secret = StripeConfig.SecretKey(sc);
        var now = DateTime.UtcNow;
        await db.PlanSubscriptions.Where(s => s.Id == row.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSyncedAt, now), ct);

        if (row.Status == PlanSubscriptionStatuses.Created)
        {
            if (row.SessionId.Length == 0) return;
            var res = await stripe.RequestAsync(secret, HttpMethod.Get,
                $"/v1/checkout/sessions/{Uri.EscapeDataString(row.SessionId)}", ct: ct);
            if (!res.Ok) return;
            using var doc = JsonDocument.Parse(res.Body);
            var s = doc.RootElement;
            if (Str(s, "status") == "complete" && Str(s, "payment_status") is "paid" or "no_payment_required")
            {
                if (await ActivateAsync(db, sc, stripe, row, Str(s, "subscription"), Str(s, "customer"), null, "", ct))
                    row = await db.PlanSubscriptions.AsNoTracking().FirstAsync(x => x.Id == row.Id, ct);
                else return;
            }
            else
            {
                if (Str(s, "status") == "expired")
                    await db.PlanSubscriptions.Where(x => x.Id == row.Id && x.Status == PlanSubscriptionStatuses.Created)
                        .ExecuteUpdateAsync(x => x
                            .SetProperty(y => y.Status, PlanSubscriptionStatuses.Expired)
                            .SetProperty(y => y.StatusDetail, "The checkout expired unpaid.")
                            .SetProperty(y => y.UpdatedAt, now), ct);
                return;
            }
        }
        if (!PlanSubscriptionStatuses.Running.Contains(row.Status) || row.SubscriptionId.Length == 0) return;

        var subRes = await stripe.RequestAsync(secret, HttpMethod.Get,
            $"/v1/subscriptions/{Uri.EscapeDataString(row.SubscriptionId)}", ct: ct);
        if (subRes.Ok)
        {
            using var sdoc = JsonDocument.Parse(subRes.Body);
            await ApplySubscriptionAsync(db, sc, stripe, row, sdoc.RootElement.Clone(), "", ct);
            row = await db.PlanSubscriptions.AsNoTracking().FirstAsync(x => x.Id == row.Id, ct);
        }
        else if (subRes.Status == 404)
        {
            await EndAsync(db, sc, row, "missing", "Stripe no longer has this subscription.", "", ct);
            return;
        }
        var invRes = await stripe.RequestAsync(secret, HttpMethod.Get, "/v1/invoices",
            new Dictionary<string, string> { ["subscription"] = row.SubscriptionId, ["limit"] = "12" }, ct: ct);
        if (!invRes.Ok) return;
        using var idoc = JsonDocument.Parse(invRes.Body);
        if (idoc.RootElement.TryGetProperty("data", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var inv in list.EnumerateArray().Reverse())
                if (Str(inv, "status") is "paid" or "open" or "uncollectible" or "void")
                    await RecordInvoiceAsync(db, sc, row, inv.Clone(), failed: false, ct);
    }

    /// <summary>The timer's pass: rows due a re-read (running every <see cref="SyncEvery"/>, open checkouts
    /// every <see cref="OpenSyncEvery"/> for a day). Returns how many were read.</summary>
    public static async Task<int> SyncDueAsync(AppDbContext db, ScopingService sc, IStripeGateway stripe,
        CancellationToken ct = default)
    {
        if (NotReady(sc) != null) return 0;
        var now = DateTime.UtcNow;
        var runningCutoff = now - SyncEvery;
        var openCutoff = now - OpenSyncEvery;
        var openSince = now - TimeSpan.FromHours(25);
        var due = await db.PlanSubscriptions.AsNoTracking()
            .Where(s => (PlanSubscriptionStatuses.Running.Contains(s.Status)
                         && (s.LastSyncedAt == null || s.LastSyncedAt < runningCutoff))
                        || (s.Status == PlanSubscriptionStatuses.Created && s.SessionId != "" && s.CreatedAt > openSince
                            && s.CreatedAt < openCutoff && (s.LastSyncedAt == null || s.LastSyncedAt < openCutoff)))
            .OrderBy(s => s.LastSyncedAt).Take(50).ToListAsync(ct);
        foreach (var row in due)
        {
            try { await SyncAsync(db, sc, stripe, row, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { db.ChangeTracker.Clear(); /* the next pass tries again */ }
        }
        return due.Count;
    }

    // ======================= plan + cap side effects =========================

    /// <summary>Put <paramref name="slug"/>'s price book on the company (replacing any it had).</summary>
    public static void AssignPlan(AppDbContext db, ScopingService sc, int companyId, string slug)
    {
        var book = db.AiPriceBooks.AsNoTracking().FirstOrDefault(p => p.Slug == slug);
        if (book == null) return;
        var now = DateTime.UtcNow;
        db.AiPriceBookAssignments.Where(a => a.EntityId == companyId).ExecuteDelete();
        db.AiPriceBookAssignments.Add(new AiPriceBookAssignment
        {
            PriceBookId = book.Id, EntityId = companyId, Actor = Actor, CreatedAt = now, UpdatedAt = now,
        });
        db.SaveChanges();
        AiPriceBooks.SyncTerms(db, sc);
    }

    /// <summary>Take the company's plan off — only when it is still this plan (a person may have moved it since).</summary>
    public static void UnassignPlan(AppDbContext db, ScopingService sc, int companyId, string slug)
    {
        var book = db.AiPriceBooks.AsNoTracking().FirstOrDefault(p => p.Slug == slug);
        if (book == null) return;
        if (db.AiPriceBookAssignments.Where(a => a.EntityId == companyId && a.PriceBookId == book.Id).ExecuteDelete() > 0)
            AiPriceBooks.SyncTerms(db, sc);
    }

    /// <summary>
    /// A self-signed-up company starts with a small monthly AI cap; a paid plan's own AI-reply
    /// limit replaces it. Returns the cap that was lifted (to put back when the plan ends), or null.
    /// </summary>
    public static double? LiftSignupCap(ScopingService sc, AppDbContext db, int companyId)
    {
        if (!db.SignupRequests.AsNoTracking().Any(r => r.EntityId == companyId)) return null;
        var config = AiQuota.LoadConfig(sc);
        var id = companyId.ToString(CultureInfo.InvariantCulture);
        if (!config.Entities.TryGetValue(id, out var cap) || cap <= 0) return null;
        config.Entities.Remove(id);
        config.SetByManager.RemoveAll(k => string.Equals(k, AiQuotaConfig.EntityKey(id), StringComparison.OrdinalIgnoreCase));
        AiQuota.SaveConfig(sc, config);
        AiQuota.Invalidate();
        return cap;
    }

    public static void RestoreSignupCap(ScopingService sc, int companyId, double cap)
    {
        var config = AiQuota.LoadConfig(sc);
        var id = companyId.ToString(CultureInfo.InvariantCulture);
        if (config.Entities.TryGetValue(id, out var now) && now > 0) return;   // someone set one meanwhile
        config.Entities[id] = cap;
        if (!config.ManagerSet(AiQuotaConfig.EntityKey(id))) config.SetByManager.Add(AiQuotaConfig.EntityKey(id));
        AiQuota.SaveConfig(sc, config);
        AiQuota.Invalidate();
    }

    // ======================= alerts ==========================================

    private static void Notify(AppDbContext db, int companyId, string title, string body, string refKey,
        bool superadminsOnly = false)
    {
        try
        {
            var tenant = db.Entities.AsNoTracking().Where(e => e.Id == companyId).Select(e => (int?)e.TenantId).FirstOrDefault();
            NotificationService.Notify(db, NotificationCategories.Admin, "system", title, body, "/billing",
                superadminsOnly ? NotificationAudience.ForRoles(Roles.SuperAdmin) : NotificationAudience.Admins(tenant, companyId),
                new NotifyOptions { RefKey = refKey });
        }
        catch { /* an alert never breaks a payment */ }
    }

    private static void NotifyPastDue(AppDbContext db, PlanSubscription row)
    {
        var who = CompanyName(db, row.EntityId);
        Notify(db, row.EntityId, $"{who}'s monthly payment didn't go through",
            $"Stripe couldn't charge the card for the {row.PlanLabel} plan and will try again. Pay the open invoice "
            + "from the Billing page (it takes a new card) to keep the plan.", refKey: $"plan-pastdue:{row.Id}");
    }
}
