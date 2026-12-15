using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ChatBranch.Data.Zernio;

/// <summary>
/// White-label connect: a client connecting Instagram, Messenger or TikTok never sees the
/// connection service's name or domain. Three independent pieces, all org-wide in ONE Setting
/// (<see cref="SettingKey"/>), all optional:
/// <list type="bullet">
///   <item><b>Headless</b> — <c>headless=true</c> on the connect link: Zernio shows no screen of its
///         own; the platform's login comes straight back to ChatBranch, and a Facebook Page is picked
///         on ChatBranch's own page (<c>/api/social/connect/facebook/pages|select</c>).</item>
///   <item><b>Connect domain</b> — a subdomain the deployment owns (connect.example.com, a CNAME + a TXT
///         record) that Zernio's screens and the OAuth callback run on instead of zernio.com.</item>
///   <item><b>Own platform apps</b> — the deployment's own Meta / TikTok app (client id + secret, the
///         secret sent to Zernio and NEVER stored here), so the platform's consent screen shows the
///         deployment's app name and logo.</item>
/// </list>
/// Without any of them the connect works exactly as before.
/// </summary>
public sealed class ZernioWhiteLabel
{
    public const string SettingKey = "zernio_white_label";

    /// <summary>The platforms the generic OAuth connect serves (WhatsApp keeps its Embedded Signup, Telegram / SMS have no OAuth).</summary>
    public static readonly string[] OAuthPlatforms = { "instagram", "facebook", "tiktok" };

    [JsonPropertyName("headless")] public bool Headless { get; set; }
    [JsonPropertyName("brand_name")] public string BrandName { get; set; } = "";
    [JsonPropertyName("logo_url")] public string LogoUrl { get; set; } = "";
    [JsonPropertyName("primary_color")] public string PrimaryColor { get; set; } = "";
    [JsonPropertyName("domain")] public DomainInfo? Domain { get; set; }
    [JsonPropertyName("apps")] public Dictionary<string, AppInfo> Apps { get; set; } = new();

    public sealed class DomainInfo
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("hostname")] public string Hostname { get; set; } = "";
        /// <summary>pending | active | failed (Zernio's word).</summary>
        [JsonPropertyName("status")] public string Status { get; set; } = "pending";
        [JsonPropertyName("ownership_verified")] public bool OwnershipVerified { get; set; }
        [JsonPropertyName("connect_enabled")] public bool ConnectEnabled { get; set; }
        [JsonPropertyName("records")] public List<DnsRecord> Records { get; set; } = new();
        [JsonPropertyName("checked_at")] public DateTime? CheckedAt { get; set; }

        [JsonIgnore] public bool Live => Status == "active" && ConnectEnabled;
    }

    public sealed class DnsRecord
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("host")] public string Host { get; set; } = "";
        [JsonPropertyName("value")] public string Value { get; set; } = "";
    }

    public sealed class AppInfo
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("label")] public string Label { get; set; } = "";
        /// <summary>The client id is public (it is in every OAuth URL); the secret is never kept here.</summary>
        [JsonPropertyName("client_id")] public string ClientId { get; set; } = "";
        [JsonPropertyName("redirect_uri")] public string RedirectUri { get; set; } = "";
        [JsonPropertyName("status")] public string Status { get; set; } = "";
        [JsonPropertyName("callback_on_connect_domain")] public bool CallbackOnConnectDomain { get; set; }
        [JsonPropertyName("created_at")] public DateTime CreatedAt { get; set; }
    }

    private static readonly JsonSerializerOptions Opts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The org-wide settings (credentials-like: never overridden per entity).</summary>
    public static ZernioWhiteLabel Load(ScopingService sc)
    {
        string raw;
        try { raw = sc.SettingValue(SettingKey); } catch { return new ZernioWhiteLabel(); }
        if (string.IsNullOrWhiteSpace(raw)) return new ZernioWhiteLabel();
        try { return JsonSerializer.Deserialize<ZernioWhiteLabel>(raw, Opts) ?? new ZernioWhiteLabel(); }
        catch { return new ZernioWhiteLabel(); }
    }

    public void Save(ScopingService sc) => sc.SetSetting(SettingKey, JsonSerializer.Serialize(this, Opts));

    /// <summary>Anything set at all (the connect answer's <c>white_label</c> flag).</summary>
    [JsonIgnore]
    public bool Any => Headless || BrandName.Length > 0 || Domain?.Live == true || Apps.Count > 0;

    /// <summary>
    /// The extra query parameters of <c>GET /v1/connect/{platform}</c> for an OAuth platform:
    /// <c>headless=true&amp;welcome=false</c> (Zernio refuses welcome with headless), else the
    /// branded welcome screen when a brand name is saved; <c>oauthAppId</c> when the deployment
    /// added its own app for that platform. Empty = the connect is exactly as before.
    /// </summary>
    public Dictionary<string, string> ConnectParams(string platform)
    {
        var outv = new Dictionary<string, string>();
        if (!OAuthPlatforms.Contains(platform)) return outv;
        if (Headless)
        {
            outv["headless"] = "true";
            outv["welcome"] = "false";
        }
        else if (BrandName.Length > 0)
        {
            outv["welcome"] = "true";
            outv["brandName"] = BrandName;
            if (LogoUrl.Length > 0) outv["logoUrl"] = LogoUrl;
            if (PrimaryColor.Length > 0) outv["primaryColor"] = PrimaryColor;
        }
        if (Apps.TryGetValue(platform, out var app) && app.Id.Length > 0) outv["oauthAppId"] = app.Id;
        return outv;
    }

    /// <summary>A Zernio <c>customDomain</c> object into <see cref="DomainInfo"/> (keeps the stored records when the answer has none).</summary>
    public static DomainInfo DomainFrom(JsonElement d, DomainInfo? prev = null)
    {
        var records = ZernioJson.Arr(d, "records").Select(r => new DnsRecord
        {
            Type = ZernioJson.Str(r, "type"),
            Name = ZernioJson.Str(r, "name"),
            Host = ZernioJson.Str(r, "host"),
            Value = ZernioJson.Str(r, "value"),
        }).Where(r => r.Type.Length > 0).ToList();
        var id = ZernioJson.Str(d, "id");
        if (id.Length == 0) id = ZernioJson.Str(d, "_id");
        return new DomainInfo
        {
            Id = id.Length > 0 ? id : prev?.Id ?? "",
            Hostname = FirstNonEmpty(ZernioJson.Str(d, "hostname"), prev?.Hostname ?? ""),
            Status = FirstNonEmpty(ZernioJson.Str(d, "status"), prev?.Status ?? "pending"),
            OwnershipVerified = ZernioJson.Bool(d, "ownershipVerified"),
            ConnectEnabled = ZernioJson.Bool(d, "connectEnabled"),
            Records = records.Count > 0 ? records : prev?.Records ?? new(),
            CheckedAt = DateTime.UtcNow,
        };
    }

    private static string FirstNonEmpty(string a, string b) => a.Length > 0 ? a : b;

    private static readonly Regex HostRx = new(
        @"^(?=.{4,253}$)([a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// A connect hostname as typed ("https://Connect.Example.com/") → "connect.example.com", or ""
    /// with the reason. It must be a SUBDOMAIN (Zernio adds a CNAME at it), never the apex.
    /// </summary>
    public static (string Host, string Error) NormalizeHost(string? raw)
    {
        var h = (raw ?? "").Trim().ToLowerInvariant();
        foreach (var p in new[] { "https://", "http://" })
            if (h.StartsWith(p, StringComparison.Ordinal)) h = h[p.Length..];
        h = h.Split('/', '?', '#')[0].TrimEnd('.');
        if (h.Length == 0) return ("", "Type the subdomain to use, such as connect.example.com.");
        if (!HostRx.IsMatch(h)) return ("", "That is not a valid domain name.");
        if (h.Count(c => c == '.') < 2)
            return ("", "Use a subdomain, such as connect." + h + ": the main domain itself can't point to the connect service.");
        return (h, "");
    }

    /// <summary>A brand colour as #rrggbb (or "" = none).</summary>
    public static string NormalizeColor(string? raw)
    {
        var c = (raw ?? "").Trim();
        if (c.Length == 0) return "";
        if (!c.StartsWith('#')) c = "#" + c;
        return Regex.IsMatch(c, "^#[0-9a-fA-F]{6}$") ? c.ToUpperInvariant() : "";
    }

    /// <summary>An https logo address (or "" = none).</summary>
    public static string NormalizeLogo(string? raw)
    {
        var v = (raw ?? "").Trim();
        if (v.Length == 0 || v.Length > 1000) return "";
        return Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps ? u.ToString() : "";
    }
}
