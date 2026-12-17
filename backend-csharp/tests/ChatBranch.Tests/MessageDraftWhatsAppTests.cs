using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ChatBranch.Data;
using ChatBranch.Data.Channels;
using ChatBranch.Data.Flows;
using ChatBranch.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Thread = ChatBranch.Domain.Thread;

namespace ChatBranch.Tests;

/// <summary>A test host whose WhatsApp Cloud numbers are "live" and record what they send.</summary>
public sealed class LiveWhatsAppFactory : ApiFactory
{
    internal LiveWhatsApp Wa { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.AddSingleton<IWhatsAppCloudClient>(Wa));
    }
}

/// <summary>
/// WhatsApp drafts keep WhatsApp's own rules: free text crosses only an open 24-hour
/// window, a draft that carries a template sends the template when the window is shut,
/// and each refusal is told per draft when it is approved.
/// </summary>
public class MessageDraftWhatsAppTests : IClassFixture<LiveWhatsAppFactory>
{
    private readonly LiveWhatsAppFactory _f;
    public MessageDraftWhatsAppTests(LiveWhatsAppFactory f) => _f = f;

    private T InDb<T>(Func<AppDbContext, T> work)
    {
        using var scope = _f.Services.CreateScope();
        return work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private async Task<HttpClient> Authed()
    {
        var c = _f.CreateClient();
        var res = await c.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin123" });
        res.EnsureSuccessStatusCode();
        var token = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private void Drain()
    {
        InDb(db =>
        {
            foreach (var key in new[] { AccountDelivery.MinGap, AccountDelivery.MaxGap })
                if (!db.Settings.Any(s => s.Key == key && s.EntityId == null))
                    db.Settings.Add(new Setting { Key = key, Value = "0", UpdatedAt = DateTime.UtcNow });
            return db.SaveChanges();
        });
        for (var i = 0; i < 10; i++)
        {
            using var scope = _f.Services.CreateScope();
            if (scope.ServiceProvider.GetRequiredService<QueueService>().Drain(50) == 0) break;
        }
    }

    /// <summary>A live Cloud number and a conversation whose customer last wrote <paramref name="lastIn"/> ago.</summary>
    private (int Account, int Thread, string Key) Conversation(TimeSpan lastIn)
    {
        var key = "6012" + Random.Shared.Next(1000000, 9999999);
        return InDb(db =>
        {
            var account = db.ChannelAccounts.FirstOrDefault(a => a.Name == "Drafts Cloud");
            if (account == null)
            {
                account = new ChannelAccount
                {
                    Channel = "whatsapp", Provider = Providers.Cloud, Name = "Drafts Cloud",
                    AccessToken = "cloud-token", ExternalId = "1000200030004", HealthStatus = Health.Healthy,
                    CreatedAt = DateTime.UtcNow,
                };
                db.ChannelAccounts.Add(account);
                db.SaveChanges();
            }
            var t = new Thread { Channel = "whatsapp", Key = key, Address = key, Name = "Customer " + key,
                AccountId = account.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.Threads.Add(t);
            db.SaveChanges();
            db.Messages.Add(new Message { ThreadId = t.Id, Direction = MessageDirection.In, Source = MessageSource.Customer,
                Text = "hi", Status = "received", CreatedAt = DateTime.UtcNow - lastIn, AccountId = account.Id });
            db.SaveChanges();
            return (account.Id, t.Id, key);
        });
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task<int> Create(HttpClient c, object draft)
    {
        var body = await Ok(await c.PostAsJsonAsync("/api/message-drafts", draft));
        return body.GetProperty("created")[0].GetProperty("id").GetInt32();
    }

    private MessageDraft Draft(int id) => InDb(db => db.MessageDrafts.AsNoTracking().Single(d => d.Id == id));

    [Fact]
    public async Task Free_text_goes_out_while_the_window_is_open()
    {
        var admin = await Authed();
        var (_, threadId, _) = Conversation(TimeSpan.FromHours(1));
        var id = await Create(admin, new { thread_id = threadId, body = "Your parcel ships today" });

        var res = await Ok(await admin.PostAsJsonAsync("/api/message-drafts/approve", new { ids = new[] { id } }));
        Assert.Equal("text", res.GetProperty("results")[0].GetProperty("sent_as").GetString());
        Drain();

        Assert.Equal(MessageDraftStatus.Sent, Draft(id).Status);
        Assert.Contains("Your parcel ships today", _f.Wa.Sent);
    }

    [Fact]
    public async Task A_shut_window_refuses_free_text_and_sends_the_template_when_there_is_one()
    {
        var admin = await Authed();
        var (_, plainThread, _) = Conversation(TimeSpan.FromHours(30));
        var (_, templThread, _) = Conversation(TimeSpan.FromHours(30));
        var plain = await Create(admin, new { thread_id = plainThread, body = "Are you still keen?" });
        var withTemplate = await Create(admin, new
        {
            thread_id = templThread, body = "Are you still keen?",
            template = new { name = "follow_up", language = "en", variables = new[] { "Mei" } },
        });

        var res = await Ok(await admin.PostAsJsonAsync("/api/message-drafts/approve",
            new { ids = new[] { plain, withTemplate } }));
        Assert.Equal(1, res.GetProperty("queued").GetInt32());
        var results = res.GetProperty("results").EnumerateArray().ToList();
        var refused = results.Single(r => r.GetProperty("id").GetInt32() == plain);
        Assert.Equal("window_closed", refused.GetProperty("code").GetString());
        Assert.Contains("24-hour window", refused.GetProperty("detail").GetString());
        var queued = results.Single(r => r.GetProperty("id").GetInt32() == withTemplate);
        Assert.Equal("template", queued.GetProperty("sent_as").GetString());

        Drain();
        Assert.Equal(MessageDraftStatus.Draft, Draft(plain).Status);
        Assert.Equal(MessageDraftStatus.Sent, Draft(withTemplate).Status);
        Assert.Contains("template:follow_up", _f.Wa.Sent);
        Assert.DoesNotContain(_f.Wa.Sent, s => s == "Are you still keen?");
    }

    [Fact]
    public async Task An_opted_out_customer_is_never_sent_a_draft()
    {
        var admin = await Authed();
        var (_, threadId, _) = Conversation(TimeSpan.FromHours(1));
        InDb(db => { db.Threads.Single(t => t.Id == threadId).OptedOut = true; return db.SaveChanges(); });
        var id = await Create(admin, new { thread_id = threadId, body = "One more offer" });

        var res = await Ok(await admin.PostAsJsonAsync("/api/message-drafts/approve", new { ids = new[] { id } }));
        Assert.Equal("opted_out", res.GetProperty("results")[0].GetProperty("code").GetString());
        Assert.Equal(MessageDraftStatus.Draft, Draft(id).Status);
    }
}
