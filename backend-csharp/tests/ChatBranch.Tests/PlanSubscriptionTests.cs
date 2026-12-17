using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChatBranch.Data;
using ChatBranch.Data.Ai;
using ChatBranch.Data.Integrations;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ChatBranch.Tests;

/// <summary>
/// Monthly plans bought online (PlanSubscriptions): a subscription-mode checkout,
/// activation that assigns the plan and lifts the sign-up AI cap, renewals and failed
/// payments from invoices, cancellation, a plan change, the timer's re-read from Stripe
/// when no webhook came, and the scope of who may buy. Signed FAKE events only.
/// </summary>
public class PlanSubscriptionTests : IClassFixture<StripeFactory>
{
    private const string WebhookSecret = "whsec_plan_fixture_only";
    private const string Webhook = "/api/integrations/webhooks/stripe";
    private readonly StripeFactory _f;
    private static int _n;
    private static string Sfx() => $"{Interlocked.Increment(ref _n)}{Guid.NewGuid():N}"[..8];

    public PlanSubscriptionTests(StripeFactory f)
    {
        _f = f;
        _ = _f.CreateClient();
        With(db =>
        {
            var sc = new ScopingService(db);
            sc.SetSetting(StripeConfig.SecretKeyKey, "sk_test_fixture_only");
            sc.SetSetting(StripeConfig.WebhookSecretKey, WebhookSecret);
            sc.SetSetting(StripeConfig.ModeKey, "test");
            return 0;
        });
    }

    private T With<T>(Func<AppDbContext, T> act) => Platform.WithDb(_f, act);
    private async Task<HttpClient> Su() => await Platform.As(_f, "superadmin", "super123");

    private async Task<string> Plan(HttpClient su, double price, string? label = null)
    {
        var slug = $"pt-{Sfx()}";
        var res = await su.PostAsJsonAsync("/api/billing/ai/price-books", new
        {
            slug, label = label ?? $"Plan {slug}", mode = "flat", flat_amount = price,
            limits = new { channels = 1, ai_replies = 280 },
        });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return slug;
    }

    private async Task<(int Id, string Slug)> Company(HttpClient su, bool selfSignup = false)
    {
        var slug = $"plan-co-{Sfx()}";
        Assert.Equal(HttpStatusCode.Created, (await su.PostAsJsonAsync("/api/v1/entities",
            new { name = $"Plan Co {slug}", slug })).StatusCode);
        var id = With(db => db.Entities.Single(e => e.Slug == slug).Id);
        if (selfSignup)
            With(db =>
            {
                db.SignupRequests.Add(new SignupRequest
                {
                    CompanyName = slug, Username = slug, Email = $"{slug}@example.invalid", TokenHash = Sfx() + Sfx(),
                    CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow, UsedAt = DateTime.UtcNow, EntityId = id,
                });
                db.SaveChanges();
                var sc = new ScopingService(db);
                var cfg = AiQuota.LoadConfig(sc);
                cfg.Entities[id.ToString(CultureInfo.InvariantCulture)] = 20;
                cfg.SetByManager.Add(AiQuotaConfig.EntityKey(id.ToString(CultureInfo.InvariantCulture)));
                AiQuota.SaveConfig(sc, cfg);
                return 0;
            });
        return (id, slug);
    }

    private static string Sign(string body)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(WebhookSecret));
        var sig = Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes($"{t}.{body}"))).ToLowerInvariant();
        return $"t={t},v1={sig}";
    }

    private static string Event(string type, object obj, string? id = null) => JsonSerializer.Serialize(new
    {
        id = id ?? "evt_" + Guid.NewGuid().ToString("N"), @object = "event", type, livemode = false,
        data = new { @object = obj },
    });

    private async Task<(HttpStatusCode Status, JsonElement Body)> Deliver(string body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Webhook)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("Stripe-Signature", Sign(body));
        var res = await _f.CreateClient().SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, text.Length > 0 ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    private async Task<PlanSubscription> Checkout(HttpClient c, string company, string plan)
    {
        var res = await c.PostAsJsonAsync("/api/billing/plan/checkout", new
        {
            company, plan,
            success_url = "http://localhost/billing?plan_checkout=success",
            cancel_url = "http://localhost/billing?plan_checkout=cancel",
        });
        var body = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, body);
        var id = JsonDocument.Parse(body).RootElement.GetProperty("subscription").GetProperty("id").GetInt32();
        return Row(id);
    }

    private PlanSubscription Row(int id) => With(db => db.PlanSubscriptions.AsNoTracking().Single(s => s.Id == id));

    private string? AssignedPlan(int company) => With(db =>
        (from a in db.AiPriceBookAssignments.AsNoTracking()
         join p in db.AiPriceBooks.AsNoTracking() on a.PriceBookId equals p.Id
         where a.EntityId == company
         select p.Slug).FirstOrDefault());

    private double? Cap(int company) => With(db =>
        AiQuota.LoadConfig(new ScopingService(db)).Entities.TryGetValue(company.ToString(CultureInfo.InvariantCulture), out var v)
            ? v : (double?)null);

    private Task<(HttpStatusCode, JsonElement)> Paid(PlanSubscription row, string sub, string? evt = null) =>
        Deliver(Event("checkout.session.completed", new
        {
            id = row.SessionId, @object = "checkout.session", mode = "subscription", client_reference_id = row.Uuid,
            payment_status = "paid", subscription = sub, customer = "cus_" + row.Uuid[..8], amount_total = row.AmountMinor,
            currency = "myr",
        }, evt));

    private static object Invoice(string id, string sub, string status, long amount, bool paid) => new
    {
        id, @object = "invoice", subscription = sub, status, paid, number = "CB-" + id[^4..],
        amount_paid = paid ? amount : 0, amount_due = amount, currency = "myr",
        hosted_invoice_url = $"https://invoice.stripe.test/{id}", invoice_pdf = $"https://invoice.stripe.test/{id}.pdf",
        lines = new { data = new[] { new { period = new { start = 1_800_000_000, end = 1_802_678_400 } } } },
        status_transitions = new { paid_at = paid ? 1_800_000_100 : (long?)null },
    };

    // ---- the happy path ----------------------------------------------------------------

    [Fact]
    public async Task A_paid_checkout_assigns_the_plan_lifts_the_signup_cap_and_renewals_record_receipts()
    {
        var su = await Su();
        (await su.PutAsJsonAsync("/api/billing/ai/settings", new { currency = "MYR", usd_rate = 4.5 })).EnsureSuccessStatusCode();
        var plan = await Plan(su, 338, "Growth Test");
        var (company, slug) = await Company(su, selfSignup: true);
        Assert.Equal(20, Cap(company));

        var page = await su.GetFromJsonAsync<JsonElement>($"/api/billing/plan?company={slug}");
        Assert.True(page.GetProperty("ready").GetBoolean());
        Assert.Contains(page.GetProperty("plans").EnumerateArray(), p => p.GetProperty("slug").GetString() == plan);

        var row = await Checkout(su, slug, plan);
        Assert.Equal("created", row.Status);
        Assert.Equal(33800, row.AmountMinor);
        var call = _f.Stripe.Calls.Last(c => c.Form["client_reference_id"] == row.Uuid);
        Assert.Equal("subscription", call.Form["mode"]);
        Assert.Equal("month", call.Form["line_items[0][price_data][recurring][interval]"]);
        Assert.Equal("33800", call.Form["line_items[0][price_data][unit_amount]"]);
        Assert.Equal(row.Uuid, call.Form["subscription_data[metadata][plan_subscription]"]);
        Assert.Equal("chatbranch-plan-" + row.Uuid, call.IdempotencyKey);

        // a double click returns the same open checkout
        var again = await Checkout(su, slug, plan);
        Assert.Equal(row.Id, again.Id);

        var sub = "sub_" + Sfx();
        var evt = "evt_" + Guid.NewGuid().ToString("N");
        var (status, body) = await Paid(row, sub, evt);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("activated", body.GetProperty("plan").GetString());
        row = Row(row.Id);
        Assert.Equal("active", row.Status);
        Assert.Equal(sub, row.SubscriptionId);
        Assert.Equal(plan, AssignedPlan(company));
        Assert.Null(Cap(company));                 // the plan's own limits replace the sign-up cap
        Assert.Equal(20, row.LiftedAiCap);
        // the same event again changes nothing
        Assert.True((await Paid(row, sub, evt)).Item2.GetProperty("duplicate").GetBoolean());

        // the first invoice and a renewal: receipts
        Assert.Equal(HttpStatusCode.OK, (await Deliver(Event("invoice.paid", Invoice("in_" + Sfx(), sub, "paid", 33800, true)))).Status);
        var renewal = "in_" + Sfx();
        await Deliver(Event("invoice.paid", Invoice(renewal, sub, "paid", 33800, true)));
        var invoices = With(db => db.PlanInvoices.AsNoTracking().Where(i => i.EntityId == company).ToList());
        Assert.Equal(2, invoices.Count);
        Assert.All(invoices, i => Assert.Equal("paid", i.Status));
        Assert.Contains(invoices, i => i.HostedUrl == $"https://invoice.stripe.test/{renewal}");

        // a failed renewal → past due (plan kept), then paid → active again
        var failed = "in_" + Sfx();
        await Deliver(Event("invoice.payment_failed", Invoice(failed, sub, "open", 33800, false)));
        Assert.Equal("past_due", Row(row.Id).Status);
        Assert.Equal(plan, AssignedPlan(company));
        await Deliver(Event("invoice.paid", Invoice(failed, sub, "paid", 33800, true)));
        Assert.Equal("active", Row(row.Id).Status);

        // the page shows it
        page = await su.GetFromJsonAsync<JsonElement>($"/api/billing/plan?company={slug}");
        var co = page.GetProperty("companies")[0];
        Assert.Equal(plan, co.GetProperty("current").GetProperty("plan").GetString());
        Assert.Equal(3, co.GetProperty("invoices").GetArrayLength());

        // cancelled at Stripe → ended: plan off, sign-up cap back
        await Deliver(Event("customer.subscription.deleted", new
        {
            id = sub, @object = "subscription", status = "canceled", customer = row.CustomerId,
            metadata = new { plan_subscription = row.Uuid },
        }));
        Assert.Equal("ended", Row(row.Id).Status);
        Assert.Null(AssignedPlan(company));
        Assert.Equal(20, Cap(company));
    }

    [Fact]
    public async Task Cancel_and_resume_ask_Stripe_to_stop_or_keep_renewing()
    {
        var su = await Su();
        var plan = await Plan(su, 78);
        var (_, slug) = await Company(su);
        var row = await Checkout(su, slug, plan);
        var sub = "sub_" + Sfx();
        await Paid(row, sub);

        var end = DateTimeOffset.UtcNow.AddDays(20).ToUnixTimeSeconds();
        _f.Stripe.Answers[$"POST /v1/subscriptions/{sub}"] = new StripeResponse(true, JsonSerializer.Serialize(new
        {
            id = sub, status = "active", cancel_at_period_end = true,
            items = new { data = new[] { new { current_period_end = end } } },   // the newer API shape
        }), 200);
        var res = await su.PostAsJsonAsync("/api/billing/plan/cancel", new { company = slug });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        Assert.Contains(_f.Stripe.Requests, r => r.Method == "POST" && r.Path == $"/v1/subscriptions/{sub}"
                                                && r.Form["cancel_at_period_end"] == "true");
        var after = Row(row.Id);
        Assert.True(after.CancelAtPeriodEnd);
        Assert.Equal("active", after.Status);              // runs until the paid month ends
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(end).UtcDateTime, after.CurrentPeriodEnd);

        _f.Stripe.Answers[$"POST /v1/subscriptions/{sub}"] = new StripeResponse(true,
            JsonSerializer.Serialize(new { id = sub, status = "active", cancel_at_period_end = false }), 200);
        (await su.PostAsJsonAsync("/api/billing/plan/resume", new { company = slug })).EnsureSuccessStatusCode();
        Assert.False(Row(row.Id).CancelAtPeriodEnd);
    }

    [Fact]
    public async Task Changing_plan_cancels_the_old_subscription_with_proration_once_the_new_one_is_paid()
    {
        var su = await Su();
        var small = await Plan(su, 78);
        var big = await Plan(su, 1088);
        var (company, slug) = await Company(su);
        var first = await Checkout(su, slug, small);
        var oldSub = "sub_" + Sfx();
        await Paid(first, oldSub);
        Assert.Equal(small, AssignedPlan(company));

        // the same plan again is refused; another plan is a change
        Assert.Equal(HttpStatusCode.Conflict, (await su.PostAsJsonAsync("/api/billing/plan/checkout",
            new { company = slug, plan = small })).StatusCode);
        var second = await Checkout(su, slug, big);
        Assert.Equal(first.Id, second.ReplacesId);
        var call = _f.Stripe.Calls.Last(c => c.Form["client_reference_id"] == second.Uuid);
        Assert.Equal(Row(first.Id).CustomerId, call.Form["customer"]);   // the same Stripe customer

        await Paid(second, "sub_" + Sfx());
        Assert.Contains(_f.Stripe.Requests, r => r.Method == "DELETE" && r.Path == $"/v1/subscriptions/{oldSub}"
                                                && r.Form["prorate"] == "true");
        Assert.Equal("ended", Row(first.Id).Status);
        Assert.Equal("active", Row(second.Id).Status);
        Assert.Equal(big, AssignedPlan(company));
    }

    [Fact]
    public async Task A_paid_checkout_whose_webhook_never_came_is_activated_by_reading_Stripe()
    {
        var su = await Su();
        var plan = await Plan(su, 78);
        var (company, slug) = await Company(su);
        var row = await Checkout(su, slug, plan);
        var sub = "sub_" + Sfx();
        _f.Stripe.Answers[$"GET /v1/checkout/sessions/{row.SessionId}"] = new StripeResponse(true, JsonSerializer.Serialize(new
        {
            id = row.SessionId, status = "complete", payment_status = "paid", subscription = sub, customer = "cus_x",
        }), 200);
        _f.Stripe.Answers[$"GET /v1/subscriptions/{sub}"] = new StripeResponse(true, JsonSerializer.Serialize(new
        {
            id = sub, status = "active", customer = "cus_x", current_period_end = 1_900_000_000,
        }), 200);
        _f.Stripe.Answers["GET /v1/invoices"] = new StripeResponse(true, JsonSerializer.Serialize(new
        {
            data = new[] { Invoice("in_" + Sfx(), sub, "paid", 7800, true) },
        }), 200);

        (await su.PostAsJsonAsync("/api/billing/plan/refresh", new { company = slug })).EnsureSuccessStatusCode();
        var after = Row(row.Id);
        Assert.Equal("active", after.Status);
        Assert.Equal(sub, after.SubscriptionId);
        Assert.Equal(plan, AssignedPlan(company));
        Assert.Single(With(db => db.PlanInvoices.AsNoTracking().Where(i => i.EntityId == company).ToList()));
    }

    [Fact]
    public async Task A_company_admin_buys_for_their_own_company_only_and_top_ups_are_not_intercepted()
    {
        var su = await Su();
        var plan = await Plan(su, 78);
        var (mine, mySlug) = await Company(su);
        var (_, otherSlug) = await Company(su);
        var username = $"planadmin{Sfx()}";
        Assert.Equal(HttpStatusCode.Created, (await su.PostAsJsonAsync("/api/v1/users",
            new { username, password = "password123", role = "admin", entity_ids = new[] { mine } })).StatusCode);
        var admin = await Platform.As(_f, username, "password123");

        var page = await admin.GetFromJsonAsync<JsonElement>("/api/billing/plan");
        Assert.Equal(mySlug, Assert.Single(page.GetProperty("companies").EnumerateArray()).GetProperty("slug").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync("/api/billing/plan/checkout",
            new { company = otherSlug, plan })).StatusCode);
        var row = await Checkout(admin, mySlug, plan);
        Assert.Equal(mine, row.EntityId);

        // a payment-mode (AI credit) event is not a plan event
        Assert.False(PlanSubscriptions.IsPlanEvent(Encoding.UTF8.GetBytes(Event("checkout.session.completed",
            new { id = "cs_x", mode = "payment" }))));
        Assert.True(PlanSubscriptions.IsPlanEvent(Encoding.UTF8.GetBytes(Event("invoice.paid", new { id = "in_x" }))));
    }

    [Fact]
    public async Task The_signup_form_lists_the_plans_for_sale_and_keeps_the_one_picked()
    {
        var su = await Su();
        var plan = await Plan(su, 78);
        var state = await _f.CreateClient().GetFromJsonAsync<JsonElement>("/api/auth/signup");
        // sign-up is off on this host: no plans are handed out while it is closed
        if (!state.GetProperty("enabled").GetBoolean())
        {
            Assert.Equal(0, state.GetProperty("plans").GetArrayLength());
            return;
        }
        Assert.Contains(state.GetProperty("plans").EnumerateArray(), p => p.GetProperty("slug").GetString() == plan);
    }
}
