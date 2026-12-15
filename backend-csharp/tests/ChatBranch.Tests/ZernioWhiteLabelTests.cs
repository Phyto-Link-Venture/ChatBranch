using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ChatBranch.Data;
using ChatBranch.Data.Zernio;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ChannelIds = ChatBranch.Domain.Channels;

namespace ChatBranch.Tests;

/// <summary>
/// White-label connect (<see cref="ZernioWhiteLabel"/>): headless connect links, the branded welcome
/// screen, the deployment's own connect domain and its own platform apps, ChatBranch's own Facebook
/// Page picker, and TikTok DMs as a managed connection. Every Zernio call goes to the fake.
/// </summary>
public class ZernioWhiteLabelTests : IClassFixture<ZernioFactory>
{
    private readonly ZernioFactory _f;

    public ZernioWhiteLabelTests(ZernioFactory f)
    {
        _f = f;
        _ = _f.CreateClient();
        _f.Zernio.Reset();
        InDb(db => { new ScopingService(db).SetSetting(ZernioWhiteLabel.SettingKey, ""); return 0; });
    }

    private static string U() => Guid.NewGuid().ToString("N")[..10];

    private T InDb<T>(Func<AppDbContext, T> work)
    {
        using var scope = _f.Services.CreateScope();
        return work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<HttpClient> Super() => Platform.As(_f, "superadmin", "super123");
    private Task<HttpClient> Admin() => SettingsTestKit.Client(_f, "admin", "admin123");

    private (int Id, string Slug) NewEntity()
    {
        var name = $"WL Outlet {U()}";
        return InDb(db =>
        {
            var tenant = db.Tenants.First(t => t.Slug == "demo");
            var e = new Entity { Name = name, Slug = name.ToLowerInvariant().Replace(' ', '-'), TenantId = tenant.Id };
            db.Entities.Add(e);
            db.SaveChanges();
            return (e.Id, e.Slug);
        });
    }

    private static async Task<JsonElement> Json(HttpResponseMessage res) => await res.Content.ReadFromJsonAsync<JsonElement>();

    private static Dictionary<string, string> Extra(Dictionary<string, object?> call) =>
        (Dictionary<string, string>)call["extra"]!;

    [Fact]
    public async Task The_settings_are_for_whoever_holds_the_connection_key()
    {
        var admin = await Admin();
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/social/white-label")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await admin.PutAsJsonAsync("/api/social/white-label", new { headless = true })).StatusCode);

        var su = await Super();
        var body = await Json(await su.GetAsync("/api/social/white-label"));
        Assert.False(body.GetProperty("headless").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("domain").ValueKind);
        // the three OAuth platforms, with the redirect address their console needs
        var apps = body.GetProperty("apps").EnumerateArray().ToList();
        Assert.Equal(new[] { "instagram", "facebook", "tiktok" }, apps.Select(a => a.GetProperty("platform").GetString()));
        Assert.Equal("https://zernio.com/api/v1/connect/instagram/callback", apps[0].GetProperty("redirect_uri").GetString());
    }

    [Fact]
    public async Task A_connect_link_without_white_label_is_exactly_as_before()
    {
        var (_, slug) = NewEntity();
        var c = await Admin();
        var res = await c.PostAsJsonAsync("/api/social/connect", new { platform = "instagram", entity = slug });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.False((await Json(res)).GetProperty("white_label").GetBoolean());
        Assert.Empty(Extra(Assert.Single(_f.Zernio.Of("ConnectUrl"))));
    }

    [Fact]
    public async Task Headless_connect_links_show_no_screen_of_the_connection_service()
    {
        var su = await Super();
        var put = await su.PutAsJsonAsync("/api/social/white-label", new { headless = true });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        // the welcome screen is told only what is set: Zernio refuses a null field
        var screen = Assert.Single(_f.Zernio.Of("SetWelcomeScreen"));
        Assert.Equal(false, screen["showByDefault"]);
        Assert.DoesNotContain(screen, kv => kv.Value == null);
        Assert.True((await Json(put)).GetProperty("hides_connection_service").GetBoolean());

        var (entityId, slug) = NewEntity();
        var c = await Admin();
        foreach (var p in new[] { "instagram", "facebook", "tiktok" })
        {
            var res = await c.PostAsJsonAsync("/api/social/connect", new { platform = p, entity = slug });
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.True((await Json(res)).GetProperty("headless").GetBoolean());
        }
        foreach (var call in _f.Zernio.Of("ConnectUrl"))
        {
            var extra = Extra(call);
            Assert.Equal("true", extra["headless"]);
            Assert.Equal("false", extra["welcome"]);   // Zernio refuses welcome with headless
        }
        // the connect is audited as before, marked white-label
        Assert.Equal(3, InDb(db => db.AuditLogs.Count(a => a.Action == "zernio.connect" && a.EntityId == entityId
                                                            && a.Detail.Contains("white-label"))));
        Assert.True(InDb(db => db.AuditLogs.Any(a => a.Action == "zernio.white_label" && a.Detail == "headless on")));
    }

    [Fact]
    public async Task A_saved_brand_shows_on_the_welcome_screen_when_not_headless()
    {
        var su = await Super();
        var put = await su.PutAsJsonAsync("/api/social/white-label", new
        {
            headless = false, brand_name = "Kedai Kopi", logo_url = "https://kopi.example/logo.png", primary_color = "1d4ed8",
        });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var welcome = Assert.Single(_f.Zernio.Of("SetWelcomeScreen"));
        Assert.Equal(true, welcome["showByDefault"]);
        Assert.Equal("Kedai Kopi", welcome["brandName"]);

        var (_, slug) = NewEntity();
        var c = await Admin();
        await c.PostAsJsonAsync("/api/social/connect", new { platform = "instagram", entity = slug });
        var extra = Extra(Assert.Single(_f.Zernio.Of("ConnectUrl")));
        Assert.Equal("true", extra["welcome"]);
        Assert.Equal("Kedai Kopi", extra["brandName"]);
        Assert.Equal("#1D4ED8", extra["primaryColor"]);
        Assert.False(extra.ContainsKey("headless"));

        // an http logo or a colour word is refused, nothing saved
        Assert.Equal(HttpStatusCode.BadRequest,
            (await su.PutAsJsonAsync("/api/social/white-label", new { logo_url = "http://kopi.example/logo.png" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await su.PutAsJsonAsync("/api/social/white-label", new { primary_color = "blue" })).StatusCode);
    }

    [Fact]
    public async Task The_connect_domain_lists_its_records_and_goes_live_once_verified()
    {
        var su = await Super();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await su.PostAsJsonAsync("/api/social/white-label/domain", new { hostname = "example.com" })).StatusCode);

        var res = await su.PostAsJsonAsync("/api/social/white-label/domain", new { hostname = "https://Connect.Example.com/" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("connect.example.com", Assert.Single(_f.Zernio.Of("CreateConnectDomain"))["hostname"]);
        var domain = (await Json(res)).GetProperty("domain");
        Assert.False(domain.GetProperty("live").GetBoolean());
        var records = domain.GetProperty("records").EnumerateArray().Select(r => r.GetProperty("type").GetString()).ToList();
        Assert.Equal(new[] { "CNAME", "TXT" }, records);
        // a second hostname while one is set: remove it first
        Assert.Equal(HttpStatusCode.Conflict,
            (await su.PostAsJsonAsync("/api/social/white-label/domain", new { hostname = "connect.other.com" })).StatusCode);

        // DNS not there yet: still pending, never switched on
        var pending = await Json(await su.PostAsync("/api/social/white-label/domain/verify", null));
        Assert.Equal("pending", pending.GetProperty("domain").GetProperty("status").GetString());
        Assert.Empty(_f.Zernio.Of("UpdateConnectDomain"));

        // the certificate is issued: verify switches it on for connect links
        _f.Zernio.DomainStatus = "active";
        _f.Zernio.DomainOwnershipVerified = true;
        var live = await Json(await su.PostAsync("/api/social/white-label/domain/verify", null));
        Assert.True(live.GetProperty("domain").GetProperty("live").GetBoolean());
        Assert.Equal(true, Assert.Single(_f.Zernio.Of("UpdateConnectDomain"))["connectEnabled"]);
        Assert.Equal("https://connect.example.com/api/v1/connect/facebook/callback",
            live.GetProperty("apps").EnumerateArray().Single(a => a.GetProperty("platform").GetString() == "facebook")
                .GetProperty("redirect_uri").GetString());
        Assert.True(InDb(db => db.AuditLogs.Any(a => a.Action == "zernio.white_label" && a.Detail == "connect domain live")));

        var gone = await Json(await su.DeleteAsync("/api/social/white-label/domain"));
        Assert.Equal(JsonValueKind.Null, gone.GetProperty("domain").ValueKind);
        Assert.Single(_f.Zernio.Of("DeleteConnectDomain"));
    }

    [Fact]
    public async Task An_own_app_is_used_for_its_platform_and_its_secret_is_never_kept()
    {
        var su = await Super();
        const string secret = "app-secret-do-not-keep";
        Assert.Equal(HttpStatusCode.BadRequest, (await su.PostAsJsonAsync("/api/social/white-label/apps",
            new { platform = "linkedin", client_id = "x", client_secret = "y" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await su.PostAsJsonAsync("/api/social/white-label/apps",
            new { platform = "facebook", client_id = "1234" })).StatusCode);

        var res = await su.PostAsJsonAsync("/api/social/white-label/apps",
            new { platform = "messenger", client_id = "1234", client_secret = secret });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var raw = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, raw);
        Assert.DoesNotContain(secret, InDb(db => new ScopingService(db).SettingValue(ZernioWhiteLabel.SettingKey)));
        Assert.DoesNotContain(secret, string.Join("|", InDb(db => db.AuditLogs.Select(a => a.Detail).ToList())));
        var made = Assert.Single(_f.Zernio.Of("CreateOAuthApp"));
        Assert.Equal(secret, made["clientSecret"]);              // only the connection service gets it
        Assert.Equal(false, made["callbackOnConnectDomain"]);    // no live connect domain yet
        var appId = InDb(db => ZernioWhiteLabel.Load(new ScopingService(db)).Apps["facebook"].Id);

        var (_, slug) = NewEntity();
        var c = await Admin();
        await c.PostAsJsonAsync("/api/social/connect", new { platform = "facebook", entity = slug });
        await c.PostAsJsonAsync("/api/social/connect", new { platform = "instagram", entity = slug });
        var calls = _f.Zernio.Of("ConnectUrl");
        Assert.Equal(appId, Extra(calls.Single(x => (string)x["platform"]! == "facebook"))["oauthAppId"]);
        Assert.False(Extra(calls.Single(x => (string)x["platform"]! == "instagram")).ContainsKey("oauthAppId"));

        // a new app replaces the old one there too
        await su.PostAsJsonAsync("/api/social/white-label/apps", new { platform = "facebook", client_id = "5678", client_secret = "s2" });
        Assert.Equal(appId, Assert.Single(_f.Zernio.Of("DeleteOAuthApp"))["appId"]);

        Assert.Equal(HttpStatusCode.OK, (await su.DeleteAsync("/api/social/white-label/apps/facebook")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await su.DeleteAsync("/api/social/white-label/apps/facebook")).StatusCode);
        Assert.True(InDb(db => db.AuditLogs.Any(a => a.Action == "zernio.white_label" && a.Detail == "own app removed")));
    }

    [Fact]
    public async Task A_headless_Messenger_connect_picks_its_Page_inside_ChatBranch()
    {
        var (entityId, slug) = NewEntity();
        var c = await Admin();
        Assert.Equal(HttpStatusCode.OK,
            (await c.PostAsJsonAsync("/api/social/connect", new { platform = "facebook", entity = slug })).StatusCode);
        var profileId = InDb(db => db.SocialProfiles.Single(p => p.EntityId == entityId).ProfileId);
        _f.Zernio.HeadlessPages.Add(new { id = "page-1", name = "Brand Page", username = "brandpage", category = "Brand" });

        var pages = await c.PostAsJsonAsync("/api/social/connect/facebook/pages", new { profile_id = profileId, temp_token = "tok" });
        Assert.Equal(HttpStatusCode.OK, pages.StatusCode);
        Assert.Equal("Brand Page", (await Json(pages)).GetProperty("pages")[0].GetProperty("name").GetString());

        // userProfile arrives as JSON encoded twice in the redirect
        var userProfile = Uri.EscapeDataString("{\"id\":\"99\",\"displayName\":\"Brand Page\"}");
        var sel = await c.PostAsJsonAsync("/api/social/connect/facebook/select",
            new { profile_id = profileId, temp_token = "tok", page_id = "page-1", user_profile = userProfile });
        Assert.Equal(HttpStatusCode.OK, sel.StatusCode);
        var body = await Json(sel);
        Assert.Equal("facebook", body.GetProperty("account").GetProperty("channel").GetString());
        var call = Assert.Single(_f.Zernio.Of("ConnectFacebookSelect"));
        Assert.Equal("page-1", call["pageId"]);
        Assert.Contains("\"displayName\":\"Brand Page\"", call["userProfile"]?.ToString());
        Assert.True(InDb(db => db.ChannelAccounts.Any(a => a.Provider == Providers.Zernio && a.Channel == ChannelIds.Facebook
                                                           && a.EntityId == entityId)));
        Assert.True(InDb(db => db.AuditLogs.Any(a => a.Action == "zernio.connect" && a.EntityId == entityId
                                                     && a.Detail.Contains("Facebook Page Brand Page"))));

        // an expired sign-in, an unknown profile, a person without channels.manage
        Assert.Equal(HttpStatusCode.Gone, (await c.PostAsJsonAsync("/api/social/connect/facebook/pages",
            new { profile_id = profileId, temp_token = "expired" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsJsonAsync("/api/social/connect/facebook/pages",
            new { profile_id = "prof-elsewhere", temp_token = "tok" })).StatusCode);
        var agent = await SettingsTestKit.Client(_f, "agent", "agent123");
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsJsonAsync("/api/social/connect/facebook/pages",
            new { profile_id = profileId, temp_token = "tok" })).StatusCode);
    }

    [Fact]
    public void TikTok_DMs_become_a_TikTok_inbox()
    {
        Assert.Equal(ChannelIds.TikTok, ZernioNative.ChannelFor("tiktok"));
        Assert.Contains("tiktok", ZernioKeys.ConnectPlatforms);
        var zid = "tt-" + U();
        var row = InDb(db =>
        {
            using var scope = _f.Services.CreateScope();
            var accounts = scope.ServiceProvider.GetRequiredService<ZernioAccounts>();
            var acct = JsonSerializer.SerializeToElement(new { _id = zid, platform = "tiktok", username = "kopi.tt", isActive = true });
            return accounts.Upsert(acct, null, "prof-x", intent: "inbox");
        });
        Assert.NotNull(row);
        Assert.Equal(ChannelIds.TikTok, row!.Channel);
        Assert.Equal("@kopi.tt (TikTok)", row.Name);
        // LinkedIn and YouTube have no DM API: never an inbox
        Assert.Null(ZernioNative.ChannelFor("linkedin"));
        Assert.Null(ZernioNative.ChannelFor("youtube"));
    }

    [Fact]
    public async Task An_account_moved_to_a_profile_made_outside_ChatBranch_keeps_its_inbox()
    {
        var (entityId, slug) = NewEntity();
        var own = "prof-own-" + U();
        var outside = "prof-outside-" + U();
        _f.Zernio.Profiles.Add(new { _id = own, name = "Ours", isDefault = false, externalId = $"cb-entity-{entityId}" });
        _f.Zernio.Profiles.Add(new { _id = outside, name = "Made in Zernio", isDefault = false, externalId = (string?)null });
        var zid = "zacc-ig-" + U();
        var live = "zacc-fb-" + U();
        _f.Zernio.Accounts.Add(new
        {
            _id = zid, platform = "instagram", username = "old_handle", isActive = true, profileId = new { _id = own, name = "Ours" },
        });
        _f.Zernio.Accounts.Add(new
        {
            _id = live, platform = "telegram", username = "live_bot", isActive = true, profileId = new { _id = own, name = "Ours" },
        });
        var c = await Super();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/api/social/accounts?entity={slug}&refresh=1")).StatusCode);
        Assert.Equal(Health.Healthy, InDb(db => db.ChannelAccounts.AsNoTracking().Single(a => a.ExternalId == zid).HealthStatus));

        // moved (and renamed) in Zernio's own dashboard: still listed, so still an inbox, on the same outlet
        _f.Zernio.Accounts.RemoveAll(a => JsonSerializer.SerializeToElement(a).GetProperty("_id").GetString() == zid);
        _f.Zernio.Accounts.Add(new
        {
            _id = zid, platform = "instagram", username = "new_handle", isActive = true, profileId = new { _id = outside, name = "Made in Zernio" },
        });
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/social/accounts?refresh=1")).StatusCode);
        var moved = InDb(db => db.ChannelAccounts.AsNoTracking().Single(a => a.ExternalId == zid));
        Assert.Equal(Health.Healthy, moved.HealthStatus);
        Assert.Equal(entityId, moved.EntityId);
        Assert.Equal("@new_handle (Instagram)", moved.Name);
        Assert.Equal("connected", ZernioKeys.Cfg(moved, ZernioKeys.StatusKey));
        // a NEW account in that profile is still not ChatBranch's to adopt
        var stranger = "zacc-new-" + U();
        _f.Zernio.Accounts.Add(new
        {
            _id = stranger, platform = "telegram", username = "other_bot", isActive = true, profileId = new { _id = outside, name = "Made in Zernio" },
        });
        await c.GetAsync("/api/social/accounts?refresh=1");
        Assert.False(InDb(db => db.ChannelAccounts.Any(a => a.ExternalId == stranger)));

        // gone from Zernio altogether: marked removed, and then the inbox can be deleted like any other
        _f.Zernio.Accounts.RemoveAll(a => JsonSerializer.SerializeToElement(a).GetProperty("_id").GetString() == zid);
        await c.GetAsync("/api/social/accounts?refresh=1");
        var removed = InDb(db => db.ChannelAccounts.AsNoTracking().Single(a => a.ExternalId == zid));
        Assert.Equal(Health.Disconnected, removed.HealthStatus);
        Assert.Equal("removed", ZernioKeys.Cfg(removed, ZernioKeys.StatusKey));
        Assert.Equal(HttpStatusCode.OK, (await c.DeleteAsync($"/api/messaging/accounts/{removed.Id}")).StatusCode);
        Assert.False(InDb(db => db.ChannelAccounts.Any(a => a.ExternalId == zid)));
        Assert.Empty(_f.Zernio.Of("DeleteAccount"));

        // a live managed inbox still goes through its own route (which tells the connection service)
        var liveRow = InDb(db => db.ChannelAccounts.AsNoTracking().Single(a => a.ExternalId == live));
        Assert.Equal(HttpStatusCode.Conflict, (await c.DeleteAsync($"/api/messaging/accounts/{liveRow.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.DeleteAsync($"/api/social/accounts/{liveRow.Id}")).StatusCode);
        Assert.Single(_f.Zernio.Of("DeleteAccount"));
    }
}
