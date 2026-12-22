using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
/// A head office's number shared with its branches: a branch's conversation stays the
/// branch's (ScopingService.ThreadEntity), and every message says which program sent it
/// (Channels/MessageOrigin.cs).
/// </summary>
public class SharedNumberTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _f;
    public SharedNumberTests(ApiFactory f) => _f = f;

    private T Db<T>(Func<AppDbContext, T> work)
    {
        using var scope = _f.Services.CreateScope();
        return work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static string Digits() => "6018" + Random.Shared.Next(1000000, 9999999);

    private sealed record World(int Head, int Branch, int Sister, int Number, string BranchSlug, string Sfx);

    /// <summary>A company with two branches; only head office has a WhatsApp number.</summary>
    private World Seed() => Db(db =>
    {
        var sfx = Guid.NewGuid().ToString("N")[..8];
        var tenant = db.Tenants.First();
        Entity Ent(string slug, int? parent)
        {
            var e = new Entity { TenantId = tenant.Id, Name = slug, Slug = slug, ParentId = parent,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.Entities.Add(e);
            db.SaveChanges();
            return e;
        }
        var head = Ent($"sn-head-{sfx}", null);
        var branch = Ent($"sn-branch-{sfx}", head.Id);
        var sister = Ent($"sn-sister-{sfx}", head.Id);
        var number = Number(db, head.Id, "head " + sfx);
        return new World(head.Id, branch.Id, sister.Id, number, branch.Slug, sfx);
    });

    private static int Number(AppDbContext db, int entity, string name)
    {
        var a = new ChannelAccount { Channel = "whatsapp", Provider = Providers.Baileys, Name = name,
            ExternalId = Guid.NewGuid().ToString("N")[..16], EntityId = entity, HealthStatus = Health.Healthy,
            CreatedAt = DateTime.UtcNow };
        db.ChannelAccounts.Add(a);
        db.SaveChanges();
        return a.Id;
    }

    /// <summary>The branch's own system: an API key owned by a login bound to the branch.</summary>
    private async Task<(HttpClient Key, HttpClient Person)> BranchApp(World w, string keyName)
    {
        var su = await Platform.As(_f, "superadmin", "super123");
        var username = $"sn{w.Sfx}";
        var made = await su.PostAsJsonAsync("/api/v1/users",
            new { username, password = "password123", role = "admin", entity_ids = new[] { w.Branch } });
        Assert.True(made.StatusCode == HttpStatusCode.Created, await made.Content.ReadAsStringAsync());
        var person = await Platform.As(_f, username, "password123");
        var res = await person.PostAsJsonAsync("/api/developers/keys", new { name = keyName });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        var key = _f.CreateClient();
        key.DefaultRequestHeaders.Add("X-Api-Key",
            (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        return (key, person);
    }

    private Thread ThreadOf(string key) => Db(db => db.Threads.AsNoTracking().Single(t => t.Channel == "whatsapp" && t.Key == key));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_branch_app_sends_twice_through_head_offices_number_and_the_chat_stays_the_branchs(bool nameTheNumber)
    {
        var w = Seed();
        var (app, person) = await BranchApp(w, "Branch shop");
        var to = Digits();
        for (var i = 0; i < 2; i++)
        {
            var body = new Dictionary<string, object?> { ["channel"] = "whatsapp", ["to"] = to, ["text"] = $"code {i}", ["purpose"] = "otp" };
            if (nameTheNumber) body["account_id"] = w.Number;
            var res = await app.PostAsJsonAsync("/api/messaging/notify", body);
            Assert.True(res.IsSuccessStatusCode, $"send {i}: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        }
        var thread = ThreadOf(to);
        Assert.Equal(w.Branch, thread.EntityId);
        Assert.All(Db(db => db.Messages.AsNoTracking().Where(m => m.ThreadId == thread.Id).ToList()),
            m => Assert.Equal(w.Number, m.AccountId));

        // the branch's people see it, and which app sent it
        var view = await person.GetFromJsonAsync<JsonElement>($"/api/whatsapp/threads/{to}");
        var sent = view.GetProperty("messages").EnumerateArray().Where(m => m.GetProperty("text").GetString()!.Contains("code ")).ToList();
        Assert.True(sent.Count == 2, view.GetRawText());
        Assert.All(sent, m =>
        {
            Assert.Equal("api", m.GetProperty("origin").GetProperty("via").GetString());
            Assert.Equal("Branch shop", m.GetProperty("origin").GetProperty("name").GetString());
        });
    }

    [Fact]
    public async Task A_person_typing_in_the_dashboard_carries_no_origin()
    {
        var w = Seed();
        var (_, person) = await BranchApp(w, "unused");
        var to = Digits();
        var res = await person.PostAsJsonAsync("/api/messaging/notify",
            new { channel = "whatsapp", to, text = "hello", purpose = "otp" });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        var id = ThreadOf(to).Id;
        Assert.All(Db(db => db.Messages.AsNoTracking().Where(m => m.ThreadId == id).ToList()), m => Assert.Equal("", m.Origin));
    }

    [Fact]
    public void The_number_decides_except_for_a_branch_below_it()
    {
        var w = Seed();
        Db(db =>
        {
            var sc = new ScopingService(db);
            var head = db.ChannelAccounts.Find(w.Number)!;
            var sister = db.ChannelAccounts.Find(Number(db, w.Sister, "sister " + w.Sfx))!;
            Assert.Equal(w.Branch, sc.ThreadEntity(head, null, w.Head, w.Branch));   // shared from above
            Assert.Equal(w.Head, sc.ThreadEntity(head, null, w.Head, null));         // new, nobody's yet
            Assert.Equal(w.Head, sc.ThreadEntity(head, null, w.Head, w.Head));
            Assert.Equal(w.Sister, sc.ThreadEntity(sister, null, w.Head, w.Branch)); // a sibling's own number
            Assert.Equal(w.Sister, sc.ThreadEntity(sister, null, w.Head, w.Head));
            return 0;
        });
    }

    [Fact]
    public void A_customers_reply_keeps_the_branch_and_a_chat_filed_by_its_number_follows_the_number()
    {
        var w = Seed();
        string shared = Digits(), own = Digits();
        var branchNumber = Db(db => Number(db, w.Branch, "branch " + w.Sfx));
        Db(db =>
        {
            foreach (var (key, account) in new[] { (shared, w.Number), (own, branchNumber) })
                db.Threads.Add(new Thread { Channel = "whatsapp", Key = key, Address = key, AccountId = account,
                    EntityId = w.Branch, CompanyEntityId = w.Head, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            return db.SaveChanges();
        });
        using (var scope = _f.Services.CreateScope())
        {
            var inbound = scope.ServiceProvider.GetRequiredService<InboundProcessor>();
            inbound.ProcessInbound("whatsapp", shared, "hi", accountId: w.Number);
            inbound.ProcessInbound("whatsapp", own, "hi", accountId: w.Number);
        }
        Assert.Equal(w.Branch, ThreadOf(shared).EntityId);
        Assert.Equal(w.Head, ThreadOf(own).EntityId);     // they moved from the branch's number to head office's
    }

    [Fact]
    public void A_queued_message_keeps_the_app_or_journey_that_queued_it()
    {
        Db(db =>
        {
            var now = DateTime.UtcNow;
            var thread = new Thread { Channel = "whatsapp", Key = Digits(), CreatedAt = now, UpdatedAt = now };
            db.Threads.Add(thread);
            var flow = new Workflow { FlowId = Guid.NewGuid().ToString("N"), Name = "Welcome series" };
            db.Workflows.Add(flow);
            var contact = new Contact { Name = "Q", Phone = "+" + thread.Key, TenantId = db.Tenants.First().Id, CreatedAt = now, UpdatedAt = now };
            db.Contacts.Add(contact);
            db.SaveChanges();
            var run = new FlowRun { WorkflowId = flow.Id, ContactId = contact.Id };
            db.FlowRuns.Add(run);
            db.SaveChanges();

            OutboundJob Job(int? runId = null) => new() { Channel = "whatsapp", Kind = JobKind.Text, FlowRunId = runId,
                ContactId = contact.Id, Payload = new() { ["text"] = "x" }, CreatedAt = now, UpdatedAt = now };
            Message Sent()
            {
                var m = new Message { ThreadId = thread.Id, Direction = MessageDirection.Out, Source = MessageSource.System, Text = "x", CreatedAt = now };
                db.Messages.Add(m);
                db.SaveChanges();
                return m;
            }

            OutboundJob byApp = Job(), byPerson = Job(), byFlow = Job(run.Id);
            using (ChatBranch.Data.Audit.AuditContext.Begin(new() { Source = "api", ClientName = "Shop" }))
            {
                db.OutboundJobs.Add(byApp);
                db.SaveChanges();
            }
            db.OutboundJobs.AddRange(byPerson, byFlow);
            db.SaveChanges();

            using (MessageOrigin.Deliver(db, db.OutboundJobs.AsNoTracking().Single(j => j.Id == byApp.Id)))
                Assert.Equal(("api", "Shop"), (Sent() is var a ? a.Origin : "", a.OriginName));
            using (MessageOrigin.Deliver(db, byFlow))
                Assert.Equal(("flow", "Welcome series"), (Sent() is var b ? b.Origin : "", b.OriginName));
            // an API caller ticking the queue is not who sent a person's queued message
            using (ChatBranch.Data.Audit.AuditContext.Begin(new() { Source = "api", ClientName = "Cron" }))
            using (MessageOrigin.Deliver(db, byPerson))
                Assert.Equal("", Sent().Origin);
            return 0;
        });
    }
}
