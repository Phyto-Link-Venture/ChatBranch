using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ChatBranch.Api.Security;
using ChatBranch.Data;
using ChatBranch.Data.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Xunit;

namespace ChatBranch.Tests;

/// <summary>
/// Self sign-up: off until a superadmin turns it on; the form creates NOTHING but a request
/// and an email; the emailed link + a password create the company (a new top-level entity),
/// its company admin and the company's AI cap in one go; the link works once; an email that
/// already has a login is told to sign in (and the form answers the same); a taken username
/// is refused; the same company name never joins the existing company; the new admin sees
/// only their own company and can't act at the organization level.
/// </summary>
public class SignupTests : IClassFixture<InviteFactory>
{
    private readonly InviteFactory _f;
    public SignupTests(InviteFactory f) => _f = f;

    private static readonly Regex SignupLink = new(@"/set-password\?signup=([A-Za-z0-9_-]+)");
    private static int _peer;
    private static string NewPeer() => $"198.19.0.{Interlocked.Increment(ref _peer) % 250 + 1}";

    private async Task<HttpClient> Super(bool enable = true, double? cap = null)
    {
        var c = await _f.SignedIn("superadmin", "super123", NewPeer());
        await Invites.SetDefaultMail(c, "", "");
        await Invites.ConfigureSystemEmail(c);
        var body = new Dictionary<string, object?> { ["enabled"] = enable };
        if (cap != null) body["ai_cap"] = cap;
        var res = await c.PutAsJsonAsync("/api/settings/signup", body);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return c;
    }

    private static string Name(string p) => p + Guid.NewGuid().ToString("N")[..8];

    private Task<HttpResponseMessage> Request(string company, string username, string email, string? website = null) =>
        _f.From(NewPeer()).PostAsJsonAsync("/api/auth/signup",
            new { company, username, email, locale = "en", website = website ?? "" });

    private MimeMessage MailTo(string email) =>
        _f.Email.Sent.Last(s => s.Message.To.Mailboxes.Any(m => m.Address == email)).Message;

    private static string TokenOf(MimeMessage m)
    {
        var hit = SignupLink.Match(m.TextBody ?? "");
        Assert.True(hit.Success, "no sign-up link in:\n" + m.TextBody);
        return hit.Groups[1].Value;
    }

    private async Task<string> SignUp(string company, string username, string email, string password = "Correct-Horse-91")
    {
        var res = await Request(company, username, email);
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        var token = TokenOf(MailTo(email));
        var done = await _f.From(NewPeer()).PostAsJsonAsync("/api/auth/signup/complete", new { token, password });
        Assert.Equal(HttpStatusCode.Created, done.StatusCode);
        return token;
    }

    private T Db<T>(Func<AppDbContext, T> read)
    {
        using var scope = _f.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    [Fact]
    public async Task Off_by_default_and_only_a_superadmin_switches_it()
    {
        var super = await _f.SignedIn("superadmin", "super123", NewPeer());
        await super.PutAsJsonAsync("/api/settings/signup", new { enabled = false });
        var state = await _f.From(NewPeer()).GetFromJsonAsync<JsonElement>("/api/auth/signup");
        Assert.False(state.GetProperty("enabled").GetBoolean());
        var res = await Request("Acme", Name("u"), Name("e") + "@acme.test");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("signup_disabled", (await Invites.Body(res)).GetProperty("code").GetString());

        var admin = await _f.SignedIn("admin", "admin123", NewPeer());
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/settings/signup")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await admin.PutAsJsonAsync("/api/settings/signup", new { enabled = true })).StatusCode);
    }

    [Fact]
    public async Task The_link_creates_the_company_its_admin_and_the_ai_cap()
    {
        await Super(cap: 20);
        var company = Name("Kedai ");
        var username = Name("owner");
        var email = Name("o") + "@shop.test";

        var res = await Request(company, username, email);
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        // nothing exists until the link is used
        Assert.False(Db(db => db.Users.Any(u => u.Username == username)));
        Assert.False(Db(db => db.Entities.Any(e => e.Name == company)));
        var mail = MailTo(email);
        Assert.Contains(username, mail.TextBody);
        var token = TokenOf(mail);

        var anon = _f.From(NewPeer());
        var info = await anon.GetFromJsonAsync<JsonElement>($"/api/auth/signup/{token}");
        Assert.Equal(username, info.GetProperty("username").GetString());
        Assert.Equal(company, info.GetProperty("company").GetString());

        // the password policy applies
        var weak = await anon.PostAsJsonAsync("/api/auth/signup/complete", new { token, password = "short" });
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);

        var done = await anon.PostAsJsonAsync("/api/auth/signup/complete", new { token, password = "Correct-Horse-91" });
        Assert.Equal(HttpStatusCode.Created, done.StatusCode);
        // the link works once
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/api/auth/signup/{token}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await anon.PostAsJsonAsync("/api/auth/signup/complete", new { token, password = "Another-Horse-92" })).StatusCode);

        var entity = Db(db => db.Entities.AsNoTracking().Single(e => e.Name == company));
        Assert.Null(entity.ParentId);
        var profile = Db(db => db.Profiles.AsNoTracking().Include(p => p.Entities).Include(p => p.User)
            .Single(p => p.User!.Username == username));
        Assert.Equal("admin", profile.Role);
        Assert.Equal(new[] { entity.Id }, profile.Entities.Select(e => e.Id).ToArray());

        var quotas = Db(db => AiQuota.LoadConfig(new ScopingService(db)));
        Assert.Equal(20, quotas.Entities[entity.Id.ToString()]);
        Assert.True(quotas.ManagerSet(AiQuotaConfig.EntityKey(entity.Id.ToString())));

        var me = await _f.SignedIn(username, "Correct-Horse-91", NewPeer());
        var who = await me.GetFromJsonAsync<JsonElement>("/api/v1/whoami");
        Assert.True(who.GetProperty("company_admin").GetBoolean());

        var super = await _f.SignedIn("superadmin", "super123", NewPeer());
        var settings = await super.GetFromJsonAsync<JsonElement>("/api/settings/signup");
        var row = settings.GetProperty("recent").EnumerateArray().First(r => r.GetProperty("username").GetString() == username);
        Assert.Equal("completed", row.GetProperty("status").GetString());
        Assert.Equal(company, row.GetProperty("entity_name").GetString());
        Assert.True(Db(db => db.AuditLogs.Any(a => a.Action == "signup.completed" && a.Target == username)));
    }

    [Fact]
    public async Task The_new_company_admin_stays_inside_their_company()
    {
        await Super();
        var company = Name("Solo ");
        var username = Name("solo");
        await SignUp(company, username, Name("s") + "@solo.test");
        var me = await _f.SignedIn(username, "Correct-Horse-91", NewPeer());

        var entities = await me.GetFromJsonAsync<JsonElement>("/api/v1/entities");
        var list = entities.ValueKind == JsonValueKind.Array ? entities : entities.GetProperty("entities");
        var names = list.EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToList();
        Assert.Contains(company, names);
        Assert.DoesNotContain("Main", names);

        // a new top-level company and the organization's security policy are not theirs
        Assert.Equal(HttpStatusCode.Forbidden,
            (await me.PostAsJsonAsync("/api/v1/entities", new { name = "Other", slug = Name("other") })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await me.GetAsync("/api/settings/signup")).StatusCode);
    }

    [Fact]
    public async Task Bad_fields_a_taken_username_and_the_bot_trap()
    {
        await Super();
        Assert.Equal(HttpStatusCode.BadRequest, (await Request("A", Name("u"), Name("e") + "@x.test")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Request("Acme", "a b", Name("e") + "@x.test")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Request("Acme", Name("u"), "not-an-email")).StatusCode);

        var taken = await Request("Acme", "Admin", Name("e") + "@x.test");
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal("username_taken", (await Invites.Body(taken)).GetProperty("code").GetString());

        var email = Name("bot") + "@x.test";
        var trap = await Request("Acme", Name("u"), email, website: "http://spam.test");
        Assert.Equal(HttpStatusCode.Accepted, trap.StatusCode);
        Assert.DoesNotContain(_f.Email.Sent, s => s.Message.To.Mailboxes.Any(m => m.Address == email));
    }

    [Fact]
    public async Task An_email_with_a_login_is_told_to_sign_in_and_the_form_answers_the_same()
    {
        var super = await Super();
        var existing = Name("has");
        var email = Name("h") + "@has.test";
        var create = await super.PostAsJsonAsync("/api/v1/users",
            new { username = existing, email, role = "agent", password = "Correct-Horse-91", send_invite = false });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var res = await Request("Acme", Name("u"), email);
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        var mail = MailTo(email);
        Assert.Contains(existing, mail.TextBody);
        Assert.DoesNotMatch(SignupLink, mail.TextBody ?? "");
    }

    [Fact]
    public async Task The_same_company_name_is_a_separate_company()
    {
        await Super();
        var company = Name("Twin ");
        var first = Name("one");
        var second = Name("two");
        await SignUp(company, first, Name("a") + "@twin.test");
        await SignUp(company, second, Name("b") + "@twin.test");
        var rows = Db(db => db.Entities.AsNoTracking().Where(e => e.Name == company).ToList());
        Assert.Equal(2, rows.Count);
        Assert.NotEqual(rows[0].Slug, rows[1].Slug);
        Assert.True(Db(db => db.AuditLogs.Any(a => a.Action == "signup.completed" && a.Target == second
                                                    && a.Detail.Contains("same name"))));
    }

    [Fact]
    public async Task A_username_taken_before_the_link_is_used_is_refused_and_nothing_is_made()
    {
        var super = await Super();
        var username = Name("race");
        var email = Name("r") + "@race.test";
        var company = Name("Race ");
        Assert.Equal(HttpStatusCode.Accepted, (await Request(company, username, email)).StatusCode);
        var token = TokenOf(MailTo(email));
        var create = await super.PostAsJsonAsync("/api/v1/users",
            new { username, role = "agent", password = "Correct-Horse-91", send_invite = false });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var done = await _f.From(NewPeer()).PostAsJsonAsync("/api/auth/signup/complete", new { token, password = "Correct-Horse-91" });
        Assert.Equal(HttpStatusCode.Conflict, done.StatusCode);
        Assert.False(Db(db => db.Entities.Any(e => e.Name == company)));
    }

    [Fact]
    public async Task Too_many_from_one_address_is_refused()
    {
        await Super();
        var peer = "198.19.1.1";
        HttpResponseMessage? last = null;
        for (var i = 0; i <= SelfSignup.MaxPerIpPerHour; i++)
            last = await _f.From(peer).PostAsJsonAsync("/api/auth/signup",
                new { company = "Acme", username = Name("u"), email = Name("e") + "@ip.test" });
        Assert.Equal((HttpStatusCode)429, last!.StatusCode);
    }
}
