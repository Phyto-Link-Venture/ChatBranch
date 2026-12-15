using System.Security.Claims;
using System.Text.Json;
using ChatBranch.Api.Auth;
using ChatBranch.Data;
using ChatBranch.Data.Audit;
using ChatBranch.Data.Zernio;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;

namespace ChatBranch.Api.Endpoints;

/// <summary>
/// White-label connect (<see cref="ZernioWhiteLabel"/>): the client connecting Instagram, Messenger
/// or TikTok sees ChatBranch — never the connection service's name or domain.
/// <list type="bullet">
///   <item><c>GET/PUT /api/social/white-label</c> — headless on/off + the brand of the welcome screen
///         (<c>app_keys.manage</c>, org-wide: like the connection key itself).</item>
///   <item><c>POST /api/social/white-label/domain</c>, <c>…/domain/verify</c>, <c>DELETE …/domain</c> —
///         the deployment's own connect subdomain: the answer lists the CNAME + TXT records a person adds
///         at their DNS host; verify turns it on for connect links once its certificate is issued.</item>
///   <item><c>POST /api/social/white-label/apps</c>, <c>DELETE …/apps/{platform}</c> — the deployment's own
///         Meta / TikTok app. The client secret is passed to the connection service and never stored
///         or echoed here.</item>
///   <item><c>POST /api/social/connect/facebook/pages|select</c> — a HEADLESS Messenger connect comes back
///         with <c>step=select_page</c>: ChatBranch's own Page picker lists the Pages and connects the
///         chosen one (<c>channels.manage</c>, the profile's entity in the caller's scope).</item>
/// </list>
/// Every change is audited (<c>zernio.white_label</c>); a connect is audited as before.
/// </summary>
public static partial class ZernioEndpoints
{
    private static void MapWhiteLabel(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/social/white-label", (ScopingService sc, IZernioClient zernio) =>
                Results.Ok(WhiteLabelPayload(ZernioWhiteLabel.Load(sc), zernio)))
            .RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("app_keys.manage");

        app.MapPut("/api/social/white-label", async (Dictionary<string, JsonElement>? body, AppDbContext db,
            ScopingService sc, IZernioClient zernio) =>
        {
            var wl = ZernioWhiteLabel.Load(sc);
            var changes = new List<string>();
            if (body != null && body.ContainsKey("headless"))
            {
                var h = BoolOf(body, "headless", wl.Headless);
                if (h != wl.Headless) changes.Add(h ? "headless on" : "headless off");
                wl.Headless = h;
            }
            var brandChanged = false;
            if (body != null && body.ContainsKey("brand_name"))
            {
                var v = (Str(body, "brand_name") ?? "").Trim();
                if (v.Length > 80) v = v[..80];
                brandChanged |= v != wl.BrandName;
                wl.BrandName = v;
            }
            if (body != null && body.ContainsKey("logo_url"))
            {
                var raw = (Str(body, "logo_url") ?? "").Trim();
                var v = ZernioWhiteLabel.NormalizeLogo(raw);
                if (raw.Length > 0 && v.Length == 0)
                    return Results.Json(new { detail = "The logo must be an https:// address of an image." }, statusCode: 400);
                brandChanged |= v != wl.LogoUrl;
                wl.LogoUrl = v;
            }
            if (body != null && body.ContainsKey("primary_color"))
            {
                var raw = (Str(body, "primary_color") ?? "").Trim();
                var v = ZernioWhiteLabel.NormalizeColor(raw);
                if (raw.Length > 0 && v.Length == 0)
                    return Results.Json(new { detail = "The colour must look like #1D4ED8." }, statusCode: 400);
                brandChanged |= v != wl.PrimaryColor;
                wl.PrimaryColor = v;
            }
            if (brandChanged) changes.Add("brand");
            string? warning = null;
            // the brand of the hosted welcome / result screens, saved once at the connection service too
            if ((brandChanged || changes.Count > 0) && zernio.IsConfigured)
            {
                // Zernio refuses a null field ("expected string, received null"): an unset one is left out
                var screen = new Dictionary<string, object?> { ["showByDefault"] = wl.BrandName.Length > 0 && !wl.Headless };
                if (wl.BrandName.Length > 0) screen["brandName"] = wl.BrandName;
                if (wl.LogoUrl.Length > 0) screen["logoUrl"] = wl.LogoUrl;
                if (wl.PrimaryColor.Length > 0)
                    screen["theme"] = new Dictionary<string, object?> { ["primaryColor"] = wl.PrimaryColor };
                var r = await zernio.SetWelcomeScreenAsync(screen);
                if (!r.Ok) warning = "Saved here, but the connection service did not take the brand yet: " + r.Error;
            }
            wl.Save(sc);
            if (changes.Count > 0)
                AuditTrail.Write(db, "zernio.white_label", "settings", string.Join(", ", changes));
            var outv = WhiteLabelPayload(wl, zernio);
            outv["warning"] = warning;
            return Results.Ok(outv);
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("app_keys.manage").OrgWideOnly();

        // ---- the connect domain -------------------------------------------------------

        app.MapPost("/api/social/white-label/domain", async (Dictionary<string, JsonElement>? body, AppDbContext db,
            ScopingService sc, IZernioClient zernio) =>
        {
            if (!zernio.IsConfigured) return NotConfigured(zernio);
            var (host, err) = ZernioWhiteLabel.NormalizeHost(Str(body, "hostname"));
            if (host.Length == 0) return Results.Json(new { detail = err }, statusCode: 400);
            var wl = ZernioWhiteLabel.Load(sc);
            if (wl.Domain != null && wl.Domain.Id.Length > 0 && wl.Domain.Hostname != host)
                return Results.Json(new
                {
                    detail = $"{wl.Domain.Hostname} is already set up. Remove it first to use another domain.",
                }, statusCode: 409);
            if (wl.Domain == null || wl.Domain.Id.Length == 0)
            {
                var r = await zernio.CreateConnectDomainAsync(host);
                if (!r.Ok) return Results.Json(new { detail = r.Error, code = "zernio_error" }, statusCode: 502);
                var d = r.At("customDomain");
                wl.Domain = ZernioWhiteLabel.DomainFrom(d.ValueKind == JsonValueKind.Object ? d : r.Json);
                if (wl.Domain.Hostname.Length == 0) wl.Domain.Hostname = host;
                wl.Save(sc);
                AuditTrail.Write(db, "zernio.white_label", host, "connect domain added");
            }
            return Results.Ok(WhiteLabelPayload(wl, zernio));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("app_keys.manage").OrgWideOnly();

        app.MapPost("/api/social/white-label/domain/verify", async (AppDbContext db, ScopingService sc,
            IZernioClient zernio) =>
        {
            if (!zernio.IsConfigured) return NotConfigured(zernio);
            var wl = ZernioWhiteLabel.Load(sc);
            if (wl.Domain == null || wl.Domain.Id.Length == 0)
                return Results.Json(new { detail = "Add a connect domain first." }, statusCode: 404);
            var wasLive = wl.Domain.Live;
            var r = await zernio.VerifyConnectDomainAsync(wl.Domain.Id);
            if (!r.Ok) return Results.Json(new { detail = r.Error, code = "zernio_error" }, statusCode: 502);
            var d = r.At("customDomain");
            wl.Domain = ZernioWhiteLabel.DomainFrom(d.ValueKind == JsonValueKind.Object ? d : r.Json, wl.Domain);
            string? warning = null;
            // an active domain carries connect links only once it is switched on
            if (wl.Domain.Status == "active" && !wl.Domain.ConnectEnabled)
            {
                var on = await zernio.UpdateConnectDomainAsync(wl.Domain.Id, true);
                if (on.Ok)
                {
                    var od = on.At("customDomain");
                    wl.Domain = od.ValueKind == JsonValueKind.Object ? ZernioWhiteLabel.DomainFrom(od, wl.Domain) : wl.Domain;
                    wl.Domain.ConnectEnabled = true;
                }
                else warning = "The domain is verified, but turning it on for connect links failed: " + on.Error;
            }
            wl.Save(sc);
            if (!wasLive && wl.Domain.Live)
                AuditTrail.Write(db, "zernio.white_label", wl.Domain.Hostname, "connect domain live");
            var outv = WhiteLabelPayload(wl, zernio);
            outv["warning"] = warning;
            return Results.Ok(outv);
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("app_keys.manage").OrgWideOnly();

        app.MapDelete("/api/social/white-label/domain", async (AppDbContext db, ScopingService sc,
            IZernioClient zernio) =>
        {
            var wl = ZernioWhiteLabel.Load(sc);
            if (wl.Domain == null) return Results.Ok(WhiteLabelPayload(wl, zernio));
            if (wl.Domain.Id.Length > 0 && zernio.IsConfigured)
            {
                var r = await zernio.DeleteConnectDomainAsync(wl.Domain.Id);
                if (!r.Ok && r.Status != 404)
                    return Results.Json(new { detail = r.Error, code = "zernio_error" }, statusCode: 502);
            }
            var host = wl.Domain.Hostname;
            wl.Domain = null;
            wl.Save(sc);
            AuditTrail.Write(db, "zernio.white_label", host, "connect domain removed");
            return Results.Ok(WhiteLabelPayload(wl, zernio));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("app_keys.manage").OrgWideOnly();

        // ---- the deployment's own platform apps ------------------------------------------

        app.MapPost("/api/social/white-label/apps", async (Dictionary<string, JsonElement>? body, AppDbContext db,
            ScopingService sc, IZernioClient zernio) =>
        {
            if (!zernio.IsConfigured) return NotConfigured(zernio);
            var platform = PlatformAlias(Str(body, "platform"));
            if (!ZernioWhiteLabel.OAuthPlatforms.Contains(platform))
                return Results.Json(new
                {
                    detail = $"platform must be one of {string.Join(", ", ZernioWhiteLabel.OAuthPlatforms)}.",
                }, statusCode: 400);
            var clientId = (Str(body, "client_id") ?? "").Trim();
            var secret = (Str(body, "client_secret") ?? "").Trim();
            if (clientId.Length == 0 || secret.Length == 0)
                return Results.Json(new { detail = "Both the app's client ID and its client secret are needed." }, statusCode: 400);
            if (clientId.Length > 300 || secret.Length > 500)
                return Results.Json(new { detail = "That client ID or secret is too long." }, statusCode: 400);
            var wl = ZernioWhiteLabel.Load(sc);
            var label = (Str(body, "label") ?? "").Trim();
            if (label.Length == 0) label = wl.BrandName.Length > 0 ? wl.BrandName : "ChatBranch";
            if (label.Length > 80) label = label[..80];
            var onDomain = wl.Domain?.Live == true && BoolOf(body, "use_connect_domain", true);
            var r = await zernio.CreateOAuthAppAsync(platform, label, clientId, secret, onDomain);
            // the secret is never echoed: Zernio's own error text could quote it
            if (!r.Ok)
                return Results.Json(new { detail = r.Error.Replace(secret, "••••", StringComparison.Ordinal), code = "zernio_error" },
                    statusCode: 502);
            var a = r.At("app");
            if (a.ValueKind != JsonValueKind.Object) a = r.Json;
            var id = ZernioJson.Str(a, "id");
            if (id.Length == 0) id = ZernioJson.Str(a, "_id");
            if (id.Length == 0) return Results.Json(new { detail = "The connection service answered without an app id." }, statusCode: 502);
            var old = wl.Apps.TryGetValue(platform, out var prev) ? prev : null;
            wl.Apps[platform] = new ZernioWhiteLabel.AppInfo
            {
                Id = id,
                Label = ZernioJson.Str(a, "label") is { Length: > 0 } l ? l : label,
                ClientId = clientId,
                RedirectUri = ZernioJson.Str(a, "redirectUri"),
                Status = ZernioJson.Str(a, "status"),
                CallbackOnConnectDomain = ZernioJson.Bool(a, "callbackOnConnectDomain"),
                CreatedAt = DateTime.UtcNow,
            };
            wl.Save(sc);
            // the app it replaces: accounts already connected through it keep working at Zernio
            if (old != null && old.Id.Length > 0 && old.Id != id)
                try { await zernio.DeleteOAuthAppAsync(old.Id); } catch { /* best effort */ }
            AuditTrail.Write(db, "zernio.white_label", platform, $"own app added (client id {clientId})");
            return Results.Ok(WhiteLabelPayload(wl, zernio));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("app_keys.manage").OrgWideOnly();

        app.MapDelete("/api/social/white-label/apps/{platform}", async (string platform, AppDbContext db,
            ScopingService sc, IZernioClient zernio) =>
        {
            platform = PlatformAlias(platform);
            var wl = ZernioWhiteLabel.Load(sc);
            if (!wl.Apps.TryGetValue(platform, out var app))
                return Results.Json(new { detail = "No own app is set up for that platform." }, statusCode: 404);
            if (zernio.IsConfigured && app.Id.Length > 0)
            {
                var r = await zernio.DeleteOAuthAppAsync(app.Id);
                if (!r.Ok && r.Status != 404)
                    return Results.Json(new { detail = r.Error, code = "zernio_error" }, statusCode: 502);
            }
            wl.Apps.Remove(platform);
            wl.Save(sc);
            AuditTrail.Write(db, "zernio.white_label", platform, "own app removed");
            return Results.Ok(WhiteLabelPayload(wl, zernio));
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("app_keys.manage").OrgWideOnly();

        // ---- the headless Messenger connect: ChatBranch's own Page picker --------------------

        app.MapPost("/api/social/connect/facebook/pages", async (Dictionary<string, JsonElement>? body, AppDbContext db,
            ScopingService sc, ClaimsPrincipal me, IZernioClient zernio) =>
        {
            if (!zernio.IsConfigured) return NotConfigured(zernio);
            var (profileId, token, _, err) = await HeadlessScope(db, sc, me, body);
            if (err != null) return err;
            var r = await zernio.ConnectFacebookPagesAsync(profileId, token);
            if (!r.Ok)
                return Results.Json(new
                {
                    detail = r.Status is 400 or 401 or 410
                        ? "This sign-in has expired. Start connecting Messenger again."
                        : r.Error,
                    code = "zernio_error",
                }, statusCode: r.Status is 400 or 401 or 410 ? 410 : 502);
            return Results.Ok(new
            {
                pages = ZernioJson.Arr(r.Json, "pages").Select(p => new
                {
                    id = ZernioJson.Str(p, "id"),
                    name = ZernioJson.Str(p, "name"),
                    username = ZernioJson.Str(p, "username"),
                    category = ZernioJson.Str(p, "category"),
                    avatar = ZernioJson.Str(p, "picture", "data", "url") is { Length: > 0 } u ? u : null,
                }).Where(p => p.id.Length > 0).ToList(),
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("channels.manage");

        app.MapPost("/api/social/connect/facebook/select", async (Dictionary<string, JsonElement>? body, AppDbContext db,
            ScopingService sc, ClaimsPrincipal me, IZernioClient zernio, ZernioAccounts accounts) =>
        {
            if (!zernio.IsConfigured) return NotConfigured(zernio);
            var (profileId, token, entityId, err) = await HeadlessScope(db, sc, me, body);
            if (err != null) return err;
            var pageId = (Str(body, "page_id") ?? "").Trim();
            if (pageId.Length == 0) return Results.Json(new { detail = "Pick a Facebook Page." }, statusCode: 400);
            var userProfile = UserProfile(body);
            var r = await zernio.ConnectFacebookSelectAsync(profileId, pageId, token, userProfile);
            if (!r.Ok) return Results.Json(new { detail = r.Error, code = "zernio_error" }, statusCode: 502);
            var acct = r.At("account");
            var row = await MirrorConnectedAsync(db, accounts, entityId, acct, "facebook", profileId);
            var pageName = ZernioJson.Str(acct, "selectedPageName");
            AuditTrail.Write(db, "zernio.connect", "facebook",
                $"managed connection: Facebook Page {(pageName.Length > 0 ? pageName : pageId)} (white-label)", entityId: entityId);
            return Results.Ok(new
            {
                ok = true,
                connected = true,
                status = "connected",
                page_name = pageName,
                account = row == null ? null : ConnectedRow(db, row),
            });
        }).RequireAuthorization(AuthPolicies.Authenticated).RequireCapability("channels.manage");
    }

    /// <summary>
    /// A headless step's profile + token, and the scope check: the profile must be one ChatBranch made
    /// for an entity the caller may act at (a token from another deployment's profile is refused).
    /// </summary>
    private static async Task<(string ProfileId, string Token, int? EntityId, IResult? Error)> HeadlessScope(
        AppDbContext db, ScopingService sc, ClaimsPrincipal me, Dictionary<string, JsonElement>? body)
    {
        var profileId = (Str(body, "profile_id") ?? "").Trim();
        var token = (Str(body, "temp_token") ?? "").Trim();
        if (profileId.Length == 0 || token.Length == 0)
            return ("", "", null, Results.Json(new { detail = "profile_id and temp_token are required." }, statusCode: 400));
        var profile = await db.SocialProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.ProfileId == profileId);
        if (profile == null)
            return ("", "", null, Results.Json(new { detail = "Unknown connection profile." }, statusCode: 404));
        if (!Visible(db, sc, me, profile.EntityId))
            return ("", "", null, Results.Json(new { detail = "Unknown connection profile." }, statusCode: 404));
        if (ShellScope.CompanyLevelError(db, sc, me, profile.EntityId) is { } e) return ("", "", null, e);
        if (ShellScope.ConnectError(db, me, "facebook", Providers.Zernio) is { } notAllowed) return ("", "", null, notAllowed);
        if (PlanLimitGuard.Channel(db, sc, profile.EntityId, Channels.Facebook) is { } overPlan) return ("", "", null, overPlan);
        return (profileId, token, profile.EntityId, null);
    }

    /// <summary>The redirect's <c>userProfile</c>: an object, or the JSON string (URL-encoded once more, as Zernio sends it).</summary>
    private static JsonElement UserProfile(Dictionary<string, JsonElement>? body)
    {
        if (body == null || !body.TryGetValue("user_profile", out var v)) return default;
        if (v.ValueKind == JsonValueKind.Object) return v;
        if (v.ValueKind != JsonValueKind.String) return default;
        var s = (v.GetString() ?? "").Trim();
        for (var i = 0; i < 2 && s.Length > 0; i++)
        {
            try { return JsonDocument.Parse(s).RootElement.Clone(); }
            catch { s = Uri.UnescapeDataString(s); }
        }
        return default;
    }

    /// <summary>What the white-label card shows (no secret anywhere: secrets never reach this store).</summary>
    private static Dictionary<string, object?> WhiteLabelPayload(ZernioWhiteLabel wl, IZernioClient zernio)
    {
        var d = wl.Domain;
        var callbackBase = d?.Live == true ? $"https://{d.Hostname}" : "https://zernio.com";
        return new Dictionary<string, object?>
        {
            ["configured"] = zernio.IsConfigured,
            ["headless"] = wl.Headless,
            ["brand_name"] = wl.BrandName,
            ["logo_url"] = wl.LogoUrl,
            ["primary_color"] = wl.PrimaryColor,
            ["domain"] = d == null ? null : new Dictionary<string, object?>
            {
                ["hostname"] = d.Hostname,
                ["status"] = d.Status,
                ["ownership_verified"] = d.OwnershipVerified,
                ["connect_enabled"] = d.ConnectEnabled,
                ["live"] = d.Live,
                ["records"] = d.Records.Select(r => new { type = r.Type, name = r.Name, host = r.Host, value = r.Value }).ToList(),
                ["checked_at"] = d.CheckedAt,
            },
            ["apps"] = ZernioWhiteLabel.OAuthPlatforms.Select(p =>
            {
                wl.Apps.TryGetValue(p, out var a);
                return new Dictionary<string, object?>
                {
                    ["platform"] = p,
                    ["label"] = ZernioKeys.PlatformLabel(p),
                    ["configured"] = a != null,
                    ["app_label"] = a?.Label,
                    ["client_id"] = a?.ClientId,
                    ["status"] = a?.Status,
                    ["callback_on_connect_domain"] = a?.CallbackOnConnectDomain ?? false,
                    // where the platform's console must send the browser back (add it there FIRST)
                    ["redirect_uri"] = a?.RedirectUri is { Length: > 0 } ru ? ru : $"{callbackBase}/api/v1/connect/{p}/callback",
                };
            }).ToList(),
            // the honest summary: what the client still sees
            ["hides_connection_service"] = wl.Headless || d?.Live == true,
            ["callback_on_own_domain"] = wl.Apps.Values.Any(a => a.CallbackOnConnectDomain),
        };
    }
}
