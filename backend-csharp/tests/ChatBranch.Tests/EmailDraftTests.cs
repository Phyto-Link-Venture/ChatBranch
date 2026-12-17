using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ChatBranch.Api.Tools;
using ChatBranch.Data;
using ChatBranch.Data.Channels;
using ChatBranch.Data.Flows;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChatBranch.Tests;

/// <summary>
/// Email drafts: anyone (an app, an AI tool) may write them; only a person signed in to
/// the dashboard may approve them; approving goes through the outbound queue, and the
/// outcome — sent, or why not — comes back onto the draft.
/// </summary>
public class EmailDraftTests : IClassFixture<TransportFactory>
{
    private readonly TransportFactory _f;

    public EmailDraftTests(TransportFactory f)
    {
        _f = f;
        _f.Email.Reset();
        // no pacing gap in tests: the queue may send every approved draft in one pass
        InDb(db =>
        {
            foreach (var key in new[] { AccountDelivery.MinGap, AccountDelivery.MaxGap })
                if (!db.Settings.Any(s => s.Key == key && s.EntityId == null))
                    db.Settings.Add(new Setting { Key = key, Value = "0", UpdatedAt = DateTime.UtcNow });
            db.SaveChanges();
            return 0;
        });
    }

    private async Task<HttpClient> Authed(string user = "admin", string pass = "admin123")
    {
        var c = _f.CreateClient();
        var res = await c.PostAsJsonAsync("/api/auth/login", new { username = user, password = pass });
        res.EnsureSuccessStatusCode();
        var token = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private async Task<HttpClient> KeyClient(HttpClient admin)
    {
        var created = await admin.PostAsJsonAsync("/api/developers/keys", new { name = "drafts key " + Guid.NewGuid() });
        created.EnsureSuccessStatusCode();
        var key = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        var c = _f.CreateClient();
        c.DefaultRequestHeaders.Add("X-Api-Key", key);
        return c;
    }

    private T InDb<T>(Func<AppDbContext, T> work)
    {
        using var scope = _f.Services.CreateScope();
        return work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private int Drain()
    {
        // one pass may hold a job back for the pacing gap; a few passes empty the queue
        var total = 0;
        for (var i = 0; i < 10; i++)
        {
            using var scope = _f.Services.CreateScope();
            var n = scope.ServiceProvider.GetRequiredService<QueueService>().Drain(50);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static string Addr(string who) => $"{who}-{Guid.NewGuid():N}"[..20] + "@cust.test";

    private async Task<int> EnsureMailbox(HttpClient admin)
    {
        var existing = InDb(db => db.ChannelAccounts.Where(a => a.Channel == "email").Select(a => (int?)a.Id).FirstOrDefault());
        if (existing is int id) return id;
        var res = await admin.PostAsJsonAsync("/api/messaging/accounts", new
        {
            channel = "email", name = "Sales desk", host = "smtp.test", port = "587",
            username = "sales@shop.test", password = "app-password-2", from_email = "sales@shop.test",
        });
        res.EnsureSuccessStatusCode();
        return int.Parse((await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);
    }

    private static async Task<List<int>> Create(HttpClient c, params object[] drafts)
    {
        var body = await Ok(await c.PostAsJsonAsync("/api/email-drafts", new { drafts }));
        return body.GetProperty("created").EnumerateArray().Select(d => d.GetProperty("id").GetInt32()).ToList();
    }

    private EmailDraft Draft(int id) => InDb(db => db.EmailDrafts.AsNoTracking().Single(d => d.Id == id));

    // ---- writing is open to apps; approving is not ------------------------------------

    [Fact]
    public async Task An_api_key_writes_drafts_but_can_never_approve_them()
    {
        var admin = await Authed();
        await EnsureMailbox(admin);
        var key = await KeyClient(admin);
        var to = Addr("lead");

        var ids = await Create(key, new { to, to_name = "Lee", subject = "Hello", body = "Hi Lee", label = "Launch" });
        Assert.Single(ids);
        var draft = Draft(ids[0]);
        Assert.Equal(EmailDraftStatus.Draft, draft.Status);
        Assert.Equal("api", draft.CreatedSource);
        Assert.Equal(1, InDb(db => db.EmailDraftVersions.Count(v => v.DraftId == draft.Id)));

        var refused = await key.PostAsJsonAsync("/api/email-drafts/approve", new { ids });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("session_only", await refused.Content.ReadAsStringAsync());
        Assert.Equal(EmailDraftStatus.Draft, Draft(ids[0]).Status);
        Assert.False(InDb(db => db.OutboundJobs.Any(j => j.ToAddress == to)));

        // and the list tells a key it may not approve
        var list = await Ok(await key.GetAsync("/api/email-drafts?status=draft"));
        Assert.False(list.GetProperty("can_approve").GetBoolean());
    }

    [Fact]
    public void No_tool_approves_or_sends_a_draft()
    {
        var names = ToolCatalog.Create().Select(t => t.Name).Where(n => n.StartsWith("email_drafts_")).ToList();
        Assert.Contains("email_drafts_create", names);
        Assert.DoesNotContain(names, n => n.Contains("approve") || n.Contains("send_now") || n == "email_drafts_send");
        Assert.Contains(McpExclusions.All, r => r.Route == "/api/email-drafts/approve");
    }

    // ---- approve and send -----------------------------------------------------------

    [Fact]
    public async Task A_person_approves_a_batch_and_each_draft_comes_back_sent()
    {
        var admin = await Authed();
        await EnsureMailbox(admin);
        var a = Addr("one");
        var b = Addr("two");
        var ids = await Create(admin,
            new { to = a, subject = "First", body = "Hello one", label = "Batch A" },
            new { to = b, subject = "Second", body = "Hello two", label = "Batch A" });

        var list = await Ok(await admin.GetAsync("/api/email-drafts?label=Batch%20A"));
        Assert.Equal(2, list.GetProperty("total").GetInt32());
        Assert.True(list.GetProperty("can_approve").GetBoolean());

        var res = await Ok(await admin.PostAsJsonAsync("/api/email-drafts/approve", new { ids }));
        Assert.Equal(2, res.GetProperty("queued").GetInt32());
        Assert.All(ids, id => Assert.Equal(EmailDraftStatus.Queued, Draft(id).Status));
        Assert.Equal("admin", Draft(ids[0]).ApprovedBy);

        Drain();
        foreach (var id in ids)
        {
            var d = Draft(id);
            Assert.Equal(EmailDraftStatus.Sent, d.Status);
            Assert.NotNull(d.MessageId);
            Assert.NotNull(d.SentAt);
        }
        var sent = _f.Email.Sent.Select(s => s.Message).ToList();
        Assert.Contains(sent, m => m.To.Mailboxes.Any(x => x.Address == a) && m.Subject == "First");
        Assert.Contains(sent, m => m.To.Mailboxes.Any(x => x.Address == b) && m.Subject == "Second");

        // the activity log says who approved what
        Assert.True(InDb(db => db.AuditLogs.Any(l => l.Action == "email_draft.approved"
                                                     && l.Target == $"email_draft:{ids[0]}" && l.Actor == "admin")));
        Assert.True(InDb(db => db.AuditLogs.Any(l => l.Action == "email_draft.sent" && l.Target == $"email_draft:{ids[1]}")));

        // a sent draft can't be approved (or edited) again
        var again = await Ok(await admin.PostAsJsonAsync("/api/email-drafts/approve", new { ids }));
        Assert.Equal(0, again.GetProperty("queued").GetInt32());
        Assert.Equal("not_a_draft", again.GetProperty("results")[0].GetProperty("code").GetString());
        var edit = await admin.PatchAsJsonAsync($"/api/email-drafts/{ids[0]}", new { subject = "Changed" });
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);
    }

    [Fact]
    public async Task An_opted_out_address_is_refused_at_approval()
    {
        var admin = await Authed();
        await EnsureMailbox(admin);
        var to = Addr("stop");
        // the customer said STOP on email before
        await admin.PostAsJsonAsync("/api/messaging/threads", new { channel = "email", to });
        InDb(db =>
        {
            db.Threads.Single(t => t.Channel == "email" && t.Key == to).OptedOut = true;
            return db.SaveChanges();
        });
        var ids = await Create(admin, new { to, subject = "Offer", body = "Hello" });
        var res = await Ok(await admin.PostAsJsonAsync("/api/email-drafts/approve", new { ids }));
        Assert.Equal(0, res.GetProperty("queued").GetInt32());
        Assert.Equal("opted_out", res.GetProperty("results")[0].GetProperty("code").GetString());
        Assert.Equal(EmailDraftStatus.Draft, Draft(ids[0]).Status);
    }

    [Fact]
    public async Task A_refused_send_leaves_the_draft_failed_with_the_reason_and_an_edit_makes_it_a_draft_again()
    {
        var admin = await Authed();
        await EnsureMailbox(admin);
        var to = Addr("bounce");
        var ids = await Create(admin, new { to, subject = "Hi", body = "Hello" });
        await Ok(await admin.PostAsJsonAsync("/api/email-drafts/approve", new { ids }));
        _f.Email.SendResult = _ => new EmailResult(false, "550 mailbox unavailable", EmailFailure.Recipient);
        try { Drain(); }
        finally { _f.Email.SendResult = _ => EmailResult.Success; }

        var d = Draft(ids[0]);
        Assert.Equal(EmailDraftStatus.Failed, d.Status);
        Assert.Contains("550", d.Error);

        await Ok(await admin.PatchAsJsonAsync($"/api/email-drafts/{ids[0]}", new { to = Addr("fixed") }));
        d = Draft(ids[0]);
        Assert.Equal(EmailDraftStatus.Draft, d.Status);
        Assert.Equal("", d.Error);
        Assert.Equal(2, d.Version);
    }

    [Fact]
    public async Task An_approved_draft_can_be_stopped_before_it_goes()
    {
        var admin = await Authed();
        await EnsureMailbox(admin);
        var ids = await Create(admin, new { to = Addr("wait"), subject = "Hi", body = "Hello" });
        await Ok(await admin.PostAsJsonAsync("/api/email-drafts/approve", new { ids }));
        var jobId = Draft(ids[0]).JobId!.Value;

        await Ok(await admin.PostAsync($"/api/email-drafts/{ids[0]}/unqueue", null));
        Assert.Equal(EmailDraftStatus.Draft, Draft(ids[0]).Status);
        Assert.Equal(JobStatus.Cancelled, InDb(db => db.OutboundJobs.Single(j => j.Id == jobId).Status));
        Drain();
        Assert.Equal(EmailDraftStatus.Draft, Draft(ids[0]).Status);
    }

    // ---- versions, delete and restore ---------------------------------------------------

    [Fact]
    public async Task Every_change_is_a_version_and_a_revert_is_a_new_one()
    {
        var admin = await Authed();
        var ids = await Create(admin, new { to = Addr("ver"), subject = "Version one", body = "Body one" });
        await Ok(await admin.PatchAsJsonAsync($"/api/email-drafts/{ids[0]}", new { subject = "Version two" }));
        await Ok(await admin.PostAsJsonAsync($"/api/email-drafts/{ids[0]}/revert", new { version = 1 }));

        var one = await Ok(await admin.GetAsync($"/api/email-drafts/{ids[0]}"));
        var draft = one.GetProperty("draft");
        Assert.Equal(3, draft.GetProperty("version").GetInt32());
        Assert.Equal("Version one", draft.GetProperty("subject").GetString());
        Assert.Equal("Body one", draft.GetProperty("body").GetString());
        var versions = one.GetProperty("versions").EnumerateArray().ToList();
        Assert.Equal(new[] { 3, 2, 1 }, versions.Select(v => v.GetProperty("version").GetInt32()));
        Assert.Equal("reverted to v1", versions[0].GetProperty("note").GetString());
        Assert.Equal("Version two", versions[1].GetProperty("subject").GetString());
    }

    [Fact]
    public async Task A_delete_is_soft_and_can_be_restored()
    {
        var admin = await Authed();
        var to = Addr("del");
        var ids = await Create(admin, new { to, subject = "Bye", body = "Hello" });
        await Ok(await admin.DeleteAsync($"/api/email-drafts/{ids[0]}"));

        var live = await Ok(await admin.GetAsync($"/api/email-drafts?q={Uri.EscapeDataString(to)}"));
        Assert.Equal(0, live.GetProperty("total").GetInt32());
        var deleted = await Ok(await admin.GetAsync($"/api/email-drafts?deleted=true&q={Uri.EscapeDataString(to)}"));
        Assert.Equal(1, deleted.GetProperty("total").GetInt32());
        // a deleted draft can't be approved
        var res = await Ok(await admin.PostAsJsonAsync("/api/email-drafts/approve", new { ids }));
        Assert.Equal("not_found", res.GetProperty("results")[0].GetProperty("code").GetString());

        await Ok(await admin.PostAsync($"/api/email-drafts/{ids[0]}/restore", null));
        var back = await Ok(await admin.GetAsync($"/api/email-drafts?q={Uri.EscapeDataString(to)}"));
        Assert.Equal(1, back.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Bad_drafts_are_named_and_the_good_ones_still_saved()
    {
        var admin = await Authed();
        var res = await admin.PostAsJsonAsync("/api/email-drafts", new
        {
            label = "Mixed",
            drafts = new object[]
            {
                new { to = "not-an-address", subject = "x", body = "y" },
                new { to = "a@b.test, c@d.test", subject = "x", body = "y" },
                new { to = Addr("good"), subject = "Fine", body = "Hello" },
                new { to = Addr("nosubject"), subject = "", body = "Hello" },
            },
        });
        var body = await Ok(res);
        Assert.Single(body.GetProperty("created").EnumerateArray());
        Assert.Equal("Mixed", body.GetProperty("created")[0].GetProperty("label").GetString());
        Assert.Equal(3, body.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task An_agent_without_send_rights_reads_drafts_but_cannot_write_or_approve()
    {
        var reader = await SettingsTestKit.CustomRoleClient(_f, "Drafts reader", "chats.view");
        var list = await reader.GetAsync("/api/email-drafts");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var write = await reader.PostAsJsonAsync("/api/email-drafts", new { to = Addr("x"), subject = "s", body = "b" });
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        var approve = await reader.PostAsJsonAsync("/api/email-drafts/approve", new { ids = new[] { 1 } });
        Assert.Equal(HttpStatusCode.Forbidden, approve.StatusCode);
    }
}
