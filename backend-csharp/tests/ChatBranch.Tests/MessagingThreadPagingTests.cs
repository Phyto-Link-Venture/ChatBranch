using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace ChatBranch.Tests;

/// <summary>
/// GET /api/messaging/threads/{channel}/{key} sends the newest page of messages
/// (default 50) with <c>has_more</c>, and <c>?before=&lt;pk&gt;</c> walks back through
/// history — a 1,000-message email thread sent whole on every live refresh made
/// the dashboard crawl.
/// </summary>
public class MessagingThreadPagingTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public MessagingThreadPagingTests(ApiFactory factory) => _factory = factory;

    private async Task<HttpClient> Authed()
    {
        var c = _factory.CreateClient();
        var res = await c.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin123" });
        res.EnsureSuccessStatusCode();
        var token = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static List<string> Texts(JsonElement body) =>
        body.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()!).ToList();

    private static int OldestPk(JsonElement body) =>
        body.GetProperty("messages").EnumerateArray().First().GetProperty("pk").GetInt32();

    [Fact]
    public async Task A_thread_sends_its_newest_page_and_pages_back_with_before()
    {
        var c = await Authed();
        const string key = "tg-paging-1";
        for (var i = 1; i <= 7; i++)
            (await c.PostAsJsonAsync("/api/whatsapp/simulate", new { channel = "telegram", key, text = $"m{i}" }))
                .EnsureSuccessStatusCode();
        var url = $"/api/messaging/threads/telegram/{key}";

        // under the default page size: everything, nothing older
        var all = await c.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal(new[] { "m1", "m2", "m3", "m4", "m5", "m6", "m7" }, Texts(all));
        Assert.False(all.GetProperty("has_more").GetBoolean());

        // the newest 3, chronological, and an older page exists
        var p1 = await c.GetFromJsonAsync<JsonElement>($"{url}?limit=3");
        Assert.Equal(new[] { "m5", "m6", "m7" }, Texts(p1));
        Assert.True(p1.GetProperty("has_more").GetBoolean());

        var p2 = await c.GetFromJsonAsync<JsonElement>($"{url}?limit=3&before={OldestPk(p1)}");
        Assert.Equal(new[] { "m2", "m3", "m4" }, Texts(p2));
        Assert.True(p2.GetProperty("has_more").GetBoolean());

        var p3 = await c.GetFromJsonAsync<JsonElement>($"{url}?limit=3&before={OldestPk(p2)}");
        Assert.Equal(new[] { "m1" }, Texts(p3));
        Assert.False(p3.GetProperty("has_more").GetBoolean());
    }

    // Private notes ride along with the page but never count toward it, so a chat
    // full of notes still shows a full page of real messages (both thread routes).
    [Theory]
    [InlineData("telegram", "tg-paging-notes")]
    [InlineData("whatsapp", "60129990001")]
    public async Task Private_notes_do_not_use_up_a_page(string channel, string key)
    {
        var c = await Authed();
        async Task Msg(string t) => (await c.PostAsJsonAsync("/api/whatsapp/simulate", new { channel, key, text = t }))
            .EnsureSuccessStatusCode();
        async Task Note(string t) => (await c.PostAsJsonAsync($"/api/messaging/threads/{channel}/{key}/note", new { text = t }))
            .EnsureSuccessStatusCode();
        await Msg("m0"); await Note("n0");
        await Msg("m1"); await Msg("m2"); await Note("n1"); await Msg("m3");
        await Note("n2"); await Note("n3"); await Note("n4"); await Msg("m4"); await Note("n5");
        var url = channel == "whatsapp" ? $"/api/whatsapp/threads/{key}" : $"/api/messaging/threads/{channel}/{key}";

        // the newest 2 REAL messages, with every note in their span
        var p1 = await c.GetFromJsonAsync<JsonElement>($"{url}?limit=2");
        Assert.Equal(new[] { "m3", "n2", "n3", "n4", "m4", "n5" }, Texts(p1));
        Assert.True(p1.GetProperty("has_more").GetBoolean());

        var p2 = await c.GetFromJsonAsync<JsonElement>($"{url}?limit=2&before={OldestPk(p1)}");
        Assert.Equal(new[] { "m1", "m2", "n1" }, Texts(p2));
        Assert.True(p2.GetProperty("has_more").GetBoolean());

        // the last page: the remaining real message and its note, nothing older
        var p3 = await c.GetFromJsonAsync<JsonElement>($"{url}?limit=2&before={OldestPk(p2)}");
        Assert.Equal(new[] { "m0", "n0" }, Texts(p3));
        Assert.False(p3.GetProperty("has_more").GetBoolean());
    }
}
