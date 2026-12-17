using System.Globalization;
using System.Text.Json;
using ChatBranch.Api.Auth;
using ChatBranch.Api.Security;
using ChatBranch.Data;
using ChatBranch.Data.Ai;
using ChatBranch.Data.Audit;
using ChatBranch.Data.Channels;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;

namespace ChatBranch.Api.Endpoints;

/// <summary>
/// Self sign-up (<see cref="SelfSignup"/>). Public, anonymous, limited per client IP like the
/// sign-in (<see cref="RateLimiting"/>) and again per address / per email in the table:
/// <list type="bullet">
/// <item><c>GET /api/auth/signup</c> → <c>{enabled}</c> (the sign-in page shows "Create an
/// account" only then).</item>
/// <item><c>POST /api/auth/signup {company, username, email, locale?, website}</c> → 202
/// "check your email" (<c>website</c> is a hidden field only bots fill: answered the same and
/// ignored). Off ⇒ 404 <c>signup_disabled</c>; mail can't go out ⇒ 503 with the reason;
/// a bad field ⇒ 400 <c>{code, field}</c>; a taken username ⇒ 409 <c>username_taken</c>.</item>
/// <item><c>GET /api/auth/signup/{token}</c> → the request for a live link (the set-password
/// page), else ONE generic 404 <c>invalid_link</c>.</item>
/// <item><c>POST /api/auth/signup/complete {token, password}</c> → the password policy, then
/// the company + login are created (<see cref="SelfSignup.CompleteAsync"/>) → 201.</item>
/// </list>
/// The superadmin's switch + the new company's AI cap: <c>GET/PUT /api/settings/signup</c>
/// (<c>security.manage</c>, organization level; not an MCP tool — like the rest of the
/// security policy).
/// </summary>
public static class SignupEndpoints
{
    public static void MapSignupEndpoints(this IEndpointRouteBuilder app)
    {
        // the plans for sale ride along, so the form can show the one picked on the website
        app.MapGet("/api/auth/signup", (AppDbContext db, ScopingService sc) =>
        {
            var enabled = SelfSignup.Enabled(sc);
            var plans = new List<object>();
            if (enabled)
                try { plans = PlanSubscriptions.ForSale(db, sc).Select(PlanSubscriptionEndpoints.OfferJson).ToList(); }
                catch { /* the form works without them */ }
            return Results.Ok(new { enabled, plans });
        }).AllowAnonymous();

        app.MapPost("/api/auth/signup", async (JsonElement body, HttpContext ctx, AppDbContext db,
            ScopingService sc, SecurityOptions security, IEmailTransport transport) =>
        {
            if (!SelfSignup.Enabled(sc)) return Disabled();
            var company = SystemEmail.OneLine(Str(body, "company"), 200).Trim();
            var username = Str(body, "username").Trim();
            var email = Str(body, "email").Trim();
            var locale = Str(body, "locale");
            // the plan picked on the website: kept only when it is really for sale
            var planSlug = AiPriceBooks.NormalizeSlug(Str(body, "plan"));
            if (planSlug.Length > 0 && !PlanSubscriptions.ForSale(db, sc).Any(o => o.Slug == planSlug)) planSlug = "";
            var accepted = Results.Json(new { ok = true, email = SystemEmail.MaskEmail(email) }, statusCode: 202);

            if (company.Length < SelfSignup.CompanyMin || company.Length > SelfSignup.CompanyMax)
                return Bad("company_invalid", "company",
                    $"Enter your company's name ({SelfSignup.CompanyMin}–{SelfSignup.CompanyMax} characters).");
            if (!SelfSignup.UsernamePattern.IsMatch(username))
                return Bad("username_invalid", "username",
                    "Usernames are 3–30 letters, numbers, dots, dashes or underscores.");
            if (email.Length > 254 || !SystemEmail.IsEmail(email))
                return Bad("email_invalid", "email", "That doesn't look like an email address.");
            // the hidden field: a person never sees it, a bot fills every box
            if (Str(body, "website").Trim().Length > 0) return accepted;

            var readiness = InviteMailer.Check(sc, security);
            if (!readiness.Ready)
                return Results.Json(new { detail = SystemEmail.Explain(readiness.Code), code = readiness.Code }, statusCode: 503);
            var (server, _) = SystemEmail.Resolve(sc);
            var (loginBase, _) = SystemEmail.LoginBase(security);

            var ip = ClientIp.Of(ctx);
            var hourAgo = DateTime.UtcNow.AddHours(-1);
            if (await db.SignupRequests.CountAsync(r => r.Ip == ip && r.CreatedAt > hourAgo) >= SelfSignup.MaxPerIpPerHour)
                return Results.Json(new
                {
                    detail = "Too many sign-ups from this network in the last hour. Try again later.",
                    code = "too_many_signups",
                }, statusCode: 429);

            var lowered = username.ToLowerInvariant();
            if (await db.Users.AnyAsync(u => u.Username.ToLower() == lowered))
                return Results.Json(new { detail = $"The username {username} is taken — pick another.", code = "username_taken", field = "username" },
                    statusCode: 409);

            var emailLower = email.ToLowerInvariant();
            // the same answer from here on whatever happens: never say whose address this is
            if (await db.SignupRequests.CountAsync(r => r.Email.ToLower() == emailLower && r.CreatedAt > hourAgo)
                >= SelfSignup.MaxPerEmailPerHour)
                return accepted;

            var now = DateTime.UtcNow;
            var token = SelfSignup.NewToken();
            var existing = await db.Users.AsNoTracking().Where(u => u.Email.ToLower() == emailLower)
                .Select(u => u.Username).FirstOrDefaultAsync();
            var row = new SignupRequest
            {
                CompanyName = company, Username = username, Email = email, TokenHash = SelfSignup.Hash(token),
                Ip = ip, CreatedAt = now, ExpiresAt = now.AddHours(SelfSignup.LinkHours), Plan = planSlug,
                // an address that already has a login gets a "you have an account" email; the
                // row only counts towards the limits, its link is never sent
                UsedAt = existing != null ? now : null,
            };
            db.SignupRequests.Add(row);
            // long-dead requests go
            var cutoff = now.AddDays(-30);
            await db.SignupRequests.Where(r => r.ExpiresAt < cutoff && r.UsedAt == null).ExecuteDeleteAsync();
            await db.SaveChangesAsync();

            var message = existing != null
                ? SelfSignup.ExistsEmail(locale, existing, loginBase + "/login")
                : SelfSignup.ConfirmEmail(locale, username, company, $"{loginBase}/set-password?signup={token}",
                    row.ExpiresAt, SelfSignup.Zone(sc));
            var result = await SystemEmail.SendAsync(transport, server!, email, existing ?? username,
                message.Subject, message.Text,
                message.ButtonLabel.Length > 0 ? message.ButtonLabel : null,
                message.ButtonUrl.Length > 0 ? message.ButtonUrl : null, ctx.RequestAborted);
            if (!result.Ok)
            {
                db.SignupRequests.Remove(row);
                AuditTrail.Add(db, "signup.failed", username,
                    $"confirmation email to {SystemEmail.MaskEmail(email)} not sent: {MailKitEmailTransport.Scrub(result.Detail, server!)}",
                    actor: "signup", source: "system");
                await db.SaveChangesAsync();
                return Results.Json(new
                {
                    detail = "We couldn't send the email just now. Try again in a few minutes.",
                    code = "send_failed",
                }, statusCode: 503);
            }
            AuditTrail.Add(db, existing != null ? "signup.existing_email" : "signup.requested", username,
                existing != null
                    ? $"sign-up with {SystemEmail.MaskEmail(email)}, which already belongs to {existing}: told them to sign in"
                    : $"{company}; confirmation email to {SystemEmail.MaskEmail(email)} (link works once, {SelfSignup.LinkHours} h)",
                actor: "signup", source: "system");
            await db.SaveChangesAsync();
            return accepted;
        }).AllowAnonymous();

        app.MapGet("/api/auth/signup/{token}", async (string token, AppDbContext db, ScopingService sc, SecurityOptions security) =>
        {
            if (!SelfSignup.Enabled(sc)) return Disabled();
            if (await SelfSignup.FindLiveAsync(db, token) is not { } req) return Invalid();
            return Results.Ok(new
            {
                username = req.Username,
                company = req.CompanyName,
                email = SystemEmail.MaskEmail(req.Email),
                purpose = "signup",
                plan = req.Plan,
                expires_at = PasswordLinks.Utc(req.ExpiresAt),
                password_min_length = security.RealInstall ? security.PasswordMinLength : PasswordPolicy.DemoMinLength,
                password_policy = security.RealInstall ? "strict" : "demo",
            });
        }).AllowAnonymous();

        app.MapPost("/api/auth/signup/complete", async (JsonElement body, AppDbContext db, ScopingService sc,
            SecurityOptions security) =>
        {
            if (!SelfSignup.Enabled(sc)) return Disabled();
            if (await SelfSignup.FindLiveAsync(db, Str(body, "token")) is not { } req) return Invalid();
            var password = Str(body, "password");
            if (PasswordPolicy.Check(password, req.Username, security) is { } weak)
                return PasswordPolicy.Refusal(weak, "password");
            (SelfSignup.Completed? done, string error) outcome;
            try { outcome = await SelfSignup.CompleteAsync(db, sc, req, password); }
            catch (DbUpdateException) { outcome = (null, "username_taken"); }
            var (done, error) = outcome;
            if (done == null)
                return error switch
                {
                    "invalid_link" => Invalid(),
                    "username_taken" => Results.Json(new
                    {
                        detail = $"Someone took the username {req.Username} before you finished. Sign up again with another one.",
                        code = "username_taken",
                    }, statusCode: 409),
                    "email_taken" => Results.Json(new
                    {
                        detail = "This email address already has a login. Sign in instead.",
                        code = "email_taken",
                    }, statusCode: 409),
                    _ => Results.Json(new { detail = "Sign-up isn't available on this server.", code = error }, statusCode: 503),
                };
            await SelfSignup.NotifyAdminsAsync(db, done);
            return Results.Json(new
            {
                ok = true, username = done.User.Username, company = done.Company.Name,
                // where to go once signed in: the plan's checkout on the Billing page
                plan = req.Plan,
                next = req.Plan.Length > 0 ? "/billing?choose=" + Uri.EscapeDataString(req.Plan) : "/billing?choose=",
            }, statusCode: 201);
        }).AllowAnonymous();

        // ---- the switch (Settings → Security) ----

        app.MapGet("/api/settings/signup", async (AppDbContext db, ScopingService sc, SecurityOptions security) =>
            Results.Ok(await PayloadAsync(db, sc, security)))
            .RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("security.manage").OrgWideAction();

        app.MapPut("/api/settings/signup", async (JsonElement body, AppDbContext db, ScopingService sc,
            SecurityOptions security) =>
        {
            var changes = new List<string>();
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("enabled", out var en))
            {
                if (en.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return Results.Json(new { detail = "enabled must be true or false.", field = "enabled" }, statusCode: 400);
                var on = en.ValueKind == JsonValueKind.True;
                if (on != SelfSignup.Enabled(sc))
                {
                    sc.SetSetting(SelfSignup.EnabledKey, on ? "on" : "");
                    changes.Add(on ? "self sign-up on" : "self sign-up off");
                }
            }
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("ai_cap", out var capEl))
            {
                double cap;
                if (capEl.ValueKind == JsonValueKind.Null) cap = 0;
                else if (capEl.ValueKind != JsonValueKind.Number || !capEl.TryGetDouble(out cap) || cap < 0 || cap > 1_000_000)
                    return Results.Json(new { detail = "ai_cap must be a number from 0 (no cap) upwards.", field = "ai_cap" }, statusCode: 400);
                cap = Math.Round(cap, 2);
                if (cap != SelfSignup.AiCap(sc))
                {
                    sc.SetSetting(SelfSignup.AiCapKey, cap.ToString(CultureInfo.InvariantCulture));
                    changes.Add(cap > 0 ? $"new companies' AI cap {cap:0.##} a month" : "new companies get no AI cap");
                }
            }
            if (changes.Count > 0) AuditTrail.Write(db, "security.signup", "self_signup", string.Join("; ", changes));
            return Results.Ok(await PayloadAsync(db, sc, security));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("security.manage").OrgWideAction();
    }

    private static async Task<object> PayloadAsync(AppDbContext db, ScopingService sc, SecurityOptions security)
    {
        var readiness = InviteMailer.Check(sc, security);
        var now = DateTime.UtcNow;
        var rows = await db.SignupRequests.AsNoTracking()
            .Where(r => r.UserId != null || r.UsedAt == null)
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(20).ToListAsync();
        var entityIds = rows.Where(r => r.EntityId != null).Select(r => r.EntityId!.Value).ToList();
        var names = await db.Entities.AsNoTracking().Where(e => entityIds.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, e => e.Name);
        string currency;
        try { currency = AiBilling.Load(sc).Currency; } catch { currency = "USD"; }
        var (loginBase, _) = SystemEmail.LoginBase(security);
        return new
        {
            enabled = SelfSignup.Enabled(sc),
            ai_cap = SelfSignup.AiCap(sc),
            currency,
            link_hours = SelfSignup.LinkHours,
            signup_url = loginBase.Length > 0 ? loginBase + "/signup" : null,
            ready = readiness.Ready,
            problem = readiness.Code.Length > 0 ? readiness.Code : null,
            detail = readiness.Code.Length > 0 ? SystemEmail.Explain(readiness.Code) : null,
            recent = rows.Select(r => new
            {
                company = r.CompanyName,
                username = r.Username,
                email = SystemEmail.MaskEmail(r.Email),
                requested_at = PasswordLinks.Utc(r.CreatedAt),
                status = r.UserId != null ? "completed" : r.ExpiresAt > now ? "pending" : "expired",
                completed_at = r.UserId != null && r.UsedAt is DateTime u ? PasswordLinks.Utc(u) : (DateTime?)null,
                entity_id = r.EntityId,
                entity_name = r.EntityId is int id && names.TryGetValue(id, out var n) ? n : null,
            }),
        };
    }

    private static IResult Disabled() =>
        Results.Json(new { detail = "Sign-up isn't open on this ChatBranch — ask its administrator for a login.", code = "signup_disabled" },
            statusCode: 404);

    private static IResult Invalid() => Results.Json(new
    {
        detail = "This link doesn't work any more — it may have been used already or expired. Sign up again to get a new one.",
        code = PasswordLinkEndpoints.InvalidCode,
    }, statusCode: 404);

    private static IResult Bad(string code, string field, string detail) =>
        Results.Json(new { detail, code, field }, statusCode: 400);

    private static string Str(JsonElement body, string key) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var v)
        && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
