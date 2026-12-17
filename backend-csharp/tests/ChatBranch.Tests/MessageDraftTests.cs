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
using Thread = ChatBranch.Domain.Thread;

namespace ChatBranch.Tests;

/// <summary>
/// Message drafts, on every channel: anyone (an app, an AI tool) may write them; only a person signed in to
/// the dashboard may approve them; approving goes through the outbound queue, and the
/// outcome — sent, or why not — comes back onto the draft.
/// </summary>
public class MessageDraftTests : IClassFixture<TransportFactory>
{
    private readonly TransportFactory _f;

    public MessageDraftTests(TransportFactory f)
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
        var body = await Ok(await c.PostAsJsonAsync("/api/message-drafts", new { drafts }));
        return body.GetProperty("created").EnumerateArray().Select(d => d.GetProperty("id").GetInt32()).ToList();
    }

    private MessageDraft Draft(int id) => InDb(db => db.MessageDrafts.AsNoTracking().Single(d => d.Id == id));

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
        Assert.Equal(MessageDraftStatus.Draft, draft.Status);
        Assert.Equal("api", draft.CreatedSource);
        Assert.Equal(1, InDb(db => db.MessageDraftVersions.Count(v => v.DraftId == draft.Id)));

        var refused = await key.PostAsJsonAsync("/api/message-drafts/approve", new { ids });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("session_only", await refused.Content.ReadAsStringAsync());
        Assert.Equal(MessageDraftStatus.Draft, Draft(ids[0]).Status);
        Assert.False(InDb(db => db.OutboundJobs.Any(j => j.ToAddress == to)));

        // and the list tells a key it may not approve
        var list = await Ok(await key.GetAsync("/api/message-drafts?status=draft"));
        Assert.False(list.GetProperty("can_approve").GetBoolean());
    }

    [Fact]
    public void No_tool_approves_or_sends_a_draft()
    {
        var names = ToolCatalog.Create().Select(t => t.Name).Where(n => n.StartsWith("message_drafts_")).ToList();
        Assert.Contains("message_drafts_create", names);
        Assert.DoesNotContain(names, n => n.Contains("approve") || n.Contains("send_now") || n == "message_drafts_send");
        Assert.Contains(McpExclusions.All, r => r.Route == "/api/message-drafts/approve");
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

        var list = await Ok(await admin.GetAsync("/api/message-drafts?label=Batch%20A"));
        Assert.Equal(2, list.GetProperty("total").GetInt32());
        Assert.True(list.GetProperty("can_approve").GetBoolean());

        var res = await Ok(await admin.PostAsJsonAsync("/api/message-drafts/approve", new { ids }));
        Assert.Equal(2, res.GetProperty("queued").GetInt32());
        Assert.All(ids, id => Assert.Equal(MessageDraftStatus.Queued, Draft(id).Status));
        Assert.Equal("admin", Draft(ids[0]).ApprovedBy);

        Drain();
        foreach (var id in ids)
        {
            var d = Draft(id);
            Assert.Equal(MessageDraftStatus.Sent, d.Status);
            Assert.NotNull(d.MessageId);
            Assert.NotNull(d.SentAt);
        }
        var sent = _f.Email.Sent.Select(s => s.Message).ToList();
        Assert.Contains(sent, m => m.To.Mailboxes.Any(x => x.Address == a) && m.Subject == "First");
        Assert.Contains(sent, m => m.To.Mailboxes.Any(x => x.Address == b) && m.Subject == "Second");

        // the activity log says who approved what
        Assert.True(InDb(db => db.AuditLogs.Any(l => l.Action == "message_draft.approved"
                                                     && l.Target == $"message_draft:{ids[0]}" && l.Actor == "admin")));
        Assert.True(InDb(db => db.AuditLogs.Any(l => l.Action == "message_draft.sent" && l.Target == $"message_draft:{ids[1]}")));

        // a sent draft can't be approved (or edited) again
        var again = await Ok(await admin.PostAsJsonAsync("/api/message-drafts/approve", new { ids }));
        Assert.Equal(0, again.GetProperty("queued").GetInt32());
        Assert.Equal("not_a_draft", again.GetProperty("results")[0].GetProperty("code").GetString());
        var edit = await admin.PatchAsJsonAsync($"/api/message-drafts/{ids[0]}", new { subject = "Changed" });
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
        var res = await Ok(await admin.PostAsJsonAsync("/api/message-drafts/approve", new { ids }));
        Assert.Equal(0, res.GetProperty("queued").GetInt32());
        Assert.Equal("opted_out", res.GetProperty("results")[0].GetProperty("code").GetString());
        Assert.Equal(MessageDraftStatus.Draft, Draft(ids[0]).Status);
    }

    [Fact]
    public async Task A_refused_send_leaves_the_draft_failed_with_the_reason_and_an_edit_makes_it_a_draft_again()
    {
        var admin = await Authed();
        await EnsureMailbox(admin);
        var to = Addr("bounce");
        var ids = await Create(admin, new { to, subject = "Hi", body = "Hello" });
        await Ok(await admin.PostAsJsonAsync("/api/message-drafts/approve", new { ids }));
        _f.Email.SendResult = _ => new EmailResult(false, "550 mailbox unavailable", EmailFailure.Recipient);
        try { Drain(); }
        finally { _f.Email.SendResult = _ => EmailResult.Success; }

        var d = Draft(ids[0]);
        Assert.Equal(MessageDraftStatus.Failed, d.Status);
        Assert.Contains("550", d.Error);

        await Ok(await admin.PatchAsJsonAsync($"/api/message-drafts/{ids[0]}", new { to = Addr("fixed") }));
        d = Draft(ids[0]);
        Assert.Equal(MessageDraftStatus.Draft, d.Status);
        Assert.Equal("", d.Error);
        Assert.Equal(2, d.Version);
    }

    [Fact]
    public async Task An_approved_draft_can_be_stopped_before_it_goes()
    {
        var admin = await Authed();
        await EnsureMailbox(admin);
        var ids = await Create(admin, new { to = Addr("wait"), subject = "Hi", body = "Hello" });
        await Ok(await admin.PostAsJsonAsync("/api/message-drafts/approve", new { ids }));
        var jobId = Draft(ids[0]).JobId!.Value;

        await Ok(await admin.PostAsync($"/api/message-drafts/{ids[0]}/unqueue", null));
        Assert.Equal(MessageDraftStatus.Draft, Draft(ids[0]).Status);
        Assert.Equal(JobStatus.Cancelled, InDb(db => db.OutboundJobs.Single(j => j.Id == jobId).Status));
        Drain();
        Assert.Equal(MessageDraftStatus.Draft, Draft(ids[0]).Status);
    }

    // ---- versions, delete and restore ---------------------------------------------------

    [Fact]
    public async Task Every_change_is_a_version_and_a_revert_is_a_new_one()
    {
        var admin = await Authed();
        var ids = await Create(admin, new { to = Addr("ver"), subject = "Version one", body = "Body one" });
        await Ok(await admin.PatchAsJsonAsync($"/api/message-drafts/{ids[0]}", new { subject = "Version two" }));
        await Ok(await admin.PostAsJsonAsync($"/api/message-drafts/{ids[0]}/revert", new { version = 1 }));

        var one = await Ok(await admin.GetAsync($"/api/message-drafts/{ids[0]}"));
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
        await Ok(await admin.DeleteAsync($"/api/message-drafts/{ids[0]}"));

        var live = await Ok(await admin.GetAsync($"/api/message-drafts?q={Uri.EscapeDataString(to)}"));
        Assert.Equal(0, live.GetProperty("total").GetInt32());
        var deleted = await Ok(await admin.GetAsync($"/api/message-drafts?deleted=true&q={Uri.EscapeDataString(to)}"));
        Assert.Equal(1, deleted.GetProperty("total").GetInt32());
        // a deleted draft can't be approved
        var res = await Ok(await admin.PostAsJsonAsync("/api/message-drafts/approve", new { ids }));
        Assert.Equal("not_found", res.GetProperty("results")[0].GetProperty("code").GetString());

        await Ok(await admin.PostAsync($"/api/message-drafts/{ids[0]}/restore", null));
        var back = await Ok(await admin.GetAsync($"/api/message-drafts?q={Uri.EscapeDataString(to)}"));
        Assert.Equal(1, back.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Bad_drafts_are_named_and_the_good_ones_still_saved()
    {
        var admin = await Authed();
        var res = await admin.PostAsJsonAsync("/api/message-drafts", new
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
        var list = await reader.GetAsync("/api/message-drafts");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var write = await reader.PostAsJsonAsync("/api/message-drafts", new { to = Addr("x"), subject = "s", body = "b" });
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        var approve = await reader.PostAsJsonAsync("/api/message-drafts/approve", new { ids = new[] { 1 } });
        Assert.Equal(HttpStatusCode.Forbidden, approve.StatusCode);
    }

    // ---- every channel, not only email ------------------------------------------------

    [Fact]
    public async Task A_telegram_draft_into_an_existing_chat_goes_out_through_the_bot()
    {
        _f.TelegramApi.Respond = (_, _, _) => null;
        var key = Random.Shared.Next(810000, 899999).ToString();
        var (botId, threadId) = InDb(db =>
        {
            var bot = new ChannelAccount { Channel = "telegram", Name = "Drafts bot " + key,
                AccessToken = $"58{key}:drafts-bot-token-zz", HealthStatus = Health.Healthy, CreatedAt = DateTime.UtcNow };
            db.ChannelAccounts.Add(bot);
            db.SaveChanges();
            var t = new Thread { Channel = "telegram", Key = key, Address = key, Name = "Telegram friend",
                AccountId = bot.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.Threads.Add(t);
            db.SaveChanges();
            return (bot.Id, t.Id);
        });
        var admin = await Authed();

        var ids = await Create(admin, new { thread_id = threadId, subject = "ignored", body = "Hello on Telegram" });
        var draft = Draft(ids[0]);
        Assert.Equal("telegram", draft.Channel);
        Assert.Equal(key, draft.ToAddress);
        Assert.Equal("", draft.Subject);          // only email has a subject
        Assert.Equal(threadId, draft.ThreadId);

        var res = await Ok(await admin.PostAsJsonAsync("/api/message-drafts/approve", new { ids }));
        Assert.Equal(1, res.GetProperty("queued").GetInt32());
        Drain();

        var sent = Draft(ids[0]);
        Assert.Equal(MessageDraftStatus.Sent, sent.Status);
        var call = _f.TelegramApi.Calls.Last(x => x.Method == "sendMessage");
        Assert.Equal(InDb(db => db.ChannelAccounts.Single(a => a.Id == botId).AccessToken), call.Token);
        using var body = JsonDocument.Parse(call.Body);
        Assert.Equal(key, body.RootElement.GetProperty("chat_id").GetString());
        Assert.Equal("Hello on Telegram", body.RootElement.GetProperty("text").GetString());
        Assert.True(InDb(db => db.AuditLogs.Any(l => l.Action == "message_draft.sent" && l.Target == $"message_draft:{ids[0]}")));
    }

    [Fact]
    public async Task Each_channel_checks_its_own_recipient_and_words()
    {
        var admin = await Authed();
        var email = Addr("contact");
        var made = await Ok(await admin.PostAsJsonAsync("/api/contacts", new { name = "Mei", email }));
        var contactId = made.TryGetProperty("contact", out var cc) ? cc.GetProperty("id").GetInt32()
            : made.GetProperty("id").GetInt32();

        var res = await Ok(await admin.PostAsJsonAsync("/api/message-drafts", new
        {
            label = "Channels",
            drafts = new object[]
            {
                new { channel = "sms", to = "+60 12-345 6789", subject = "dropped", body = "Your order is ready" },
                new { channel = "whatsapp", to = "60123450000",
                      template = new { name = "order_ready", language = "en", variables = new[] { "Mei" } } },
                new { channel = "email", contact_id = contactId, subject = "Hi Mei", body = "Hello" },
                // refused: a template off WhatsApp, website chat without its conversation,
                // an unknown channel, a phone channel without a number, a chat message too long
                new { channel = "sms", to = "60123456789", body = "x", template = new { name = "t" } },
                new { channel = "website", to = "abc", body = "x" },
                new { channel = "fax", to = "123", body = "x" },
                new { channel = "whatsapp", to = "not a number", body = "x" },
                new { channel = "telegram", to = "12345", body = new string('a', 5000) },
            },
        }));
        var created = res.GetProperty("created").EnumerateArray().ToList();
        Assert.True(created.Count == 3, res.GetProperty("errors").ToString());
        Assert.Equal(5, res.GetProperty("errors").GetArrayLength());

        var sms = created.Single(d => d.GetProperty("channel").GetString() == "sms");
        Assert.Equal("60123456789", sms.GetProperty("to").GetString());
        Assert.Equal("", sms.GetProperty("subject").GetString());
        var wa = created.Single(d => d.GetProperty("channel").GetString() == "whatsapp");
        Assert.Equal("order_ready", wa.GetProperty("template").GetProperty("name").GetString());
        var mail = created.Single(d => d.GetProperty("channel").GetString() == "email");
        Assert.Equal(email.ToLowerInvariant(), mail.GetProperty("to").GetString());
        Assert.Equal("Mei", mail.GetProperty("to_name").GetString());

        var errors = string.Join(" | ", res.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("detail").GetString()));
        Assert.Contains("Only WhatsApp has templates", errors);
        Assert.Contains("thread_id", errors);
        Assert.Contains("channel must be one of", errors);
        Assert.Contains("phone number", errors);
        Assert.Contains("longer than 4096", errors);

        // the list filters by channel
        var smsOnly = await Ok(await admin.GetAsync("/api/message-drafts?label=Channels&channel=sms"));
        Assert.Equal(1, smsOnly.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task A_whatsapp_draft_with_no_number_never_reads_as_sent()
    {
        var admin = await Authed();
        var phone = "6019" + Random.Shared.Next(1000000, 9999999);
        var ids = await Create(admin, new { channel = "whatsapp", to = phone, body = "Hello from the draft" });
        var res = await Ok(await admin.PostAsJsonAsync("/api/message-drafts/approve", new { ids }));
        Drain();
        var d = Draft(ids[0]);
        if (res.GetProperty("queued").GetInt32() == 1)
        {
            // queued with no live number: the queue stores it in the sandbox, which is never "sent"
            Assert.Equal(MessageDraftStatus.Failed, d.Status);
            Assert.Contains("Nothing was sent", d.Error);
        }
        else
        {
            Assert.Equal(MessageDraftStatus.Draft, d.Status);
            Assert.False(res.GetProperty("results")[0].GetProperty("ok").GetBoolean());
        }
    }

    [Fact]
    public async Task A_draft_can_change_channel_and_revert_to_the_email_it_was()
    {
        var admin = await Authed();
        var to = Addr("switch");
        var ids = await Create(admin, new { to, subject = "Offer", body = "By email" });

        var moved = await Ok(await admin.PatchAsJsonAsync($"/api/message-drafts/{ids[0]}",
            new { channel = "sms", to = "+60 11 2222 3333", body = "By SMS" }));
        var d = moved.GetProperty("draft");
        Assert.Equal("sms", d.GetProperty("channel").GetString());
        Assert.Equal("601122223333", d.GetProperty("to").GetString());
        Assert.Equal("", d.GetProperty("subject").GetString());

        await Ok(await admin.PostAsJsonAsync($"/api/message-drafts/{ids[0]}/revert", new { version = 1 }));
        var back = Draft(ids[0]);
        Assert.Equal("email", back.Channel);
        Assert.Equal(to.ToLowerInvariant(), back.ToAddress);
        Assert.Equal("Offer", back.Subject);
        Assert.Equal(3, back.Version);
        var versions = (await Ok(await admin.GetAsync($"/api/message-drafts/{ids[0]}"))).GetProperty("versions");
        Assert.Equal("sms", versions.EnumerateArray().Single(v => v.GetProperty("version").GetInt32() == 2)
            .GetProperty("channel").GetString());
    }
}
