using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ChatBranch.Data;
using ChatBranch.Data.Ai;
using ChatBranch.Data.Audit;
using ChatBranch.Data.Flows;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;

namespace ChatBranch.Api.Security;

/// <summary>
/// Self sign-up: someone with no login creates their own company on ChatBranch.
/// <list type="number">
/// <item><c>/signup</c> takes a company name, a username and an email address →
/// <see cref="SignupRequest"/> + an email with a one-time link (24 h). NOTHING else is
/// created yet, so a bot filling the form leaves no companies or logins behind.</item>
/// <item>The link opens <c>/set-password?signup=…</c>; choosing a password runs
/// <see cref="CompleteAsync"/>, which creates — in one transaction — a new TOP-LEVEL entity
/// (the company), the login as that company's ADMIN (a company admin: admin capabilities
/// bounded to their own company, never the organization — <c>ShellScope</c>) and the
/// company's monthly AI usage cap (<see cref="AiCapKey"/>, default 20 in the billing
/// currency), then tells the organization's admins.</item>
/// </list>
/// Off unless a superadmin switches it on (<see cref="EnabledKey"/>, Settings → Security).
/// Never joins an EXISTING company: the same name typed again is a new, separate company
/// and the admins are told it may be a duplicate — the form never says a name exists.
/// An email that already has a login gets an "you already have an account" email and the
/// form answers exactly as for a new one, so it never says whose address is registered.
/// </summary>
public static class SelfSignup
{
    public const string EnabledKey = "self_signup_enabled";
    public const string AiCapKey = "self_signup_ai_cap";
    public const double DefaultAiCap = 20;
    public const int LinkHours = 24;
    public const int MaxPerIpPerHour = 5;
    public const int MaxPerEmailPerHour = 3;
    public const int CompanyMin = 2, CompanyMax = 100;

    /// <summary>3–30 letters, digits, dots, dashes, underscores.</summary>
    public static readonly Regex UsernamePattern = new("^[A-Za-z0-9._-]{3,30}$", RegexOptions.Compiled);

    public static bool Enabled(ScopingService sc)
    {
        try { return (sc.SettingValue(EnabledKey) ?? "").Trim().ToLowerInvariant() is "on" or "1" or "true"; }
        catch { return false; }
    }

    /// <summary>The cap a new company starts with; 0 = no cap.</summary>
    public static double AiCap(ScopingService sc)
    {
        try
        {
            var raw = (sc.SettingValue(AiCapKey) ?? "").Trim();
            if (raw.Length == 0) return DefaultAiCap;
            return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0
                ? Math.Round(v, 2) : 0;
        }
        catch { return DefaultAiCap; }
    }

    public static string NewToken() => PasswordLinks.NewToken();
    public static string Hash(string token) => PasswordLinks.Hash(token);

    /// <summary>The live request behind a presented link, or null (unknown, used and expired look alike).</summary>
    public static async Task<SignupRequest?> FindLiveAsync(AppDbContext db, string? token)
    {
        if (!PasswordLinks.Plausible(token)) return null;
        var hash = Hash(token!);
        var row = await db.SignupRequests.FirstOrDefaultAsync(r => r.TokenHash == hash);
        if (row == null
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(row.TokenHash), Encoding.ASCII.GetBytes(hash))
            || row.UsedAt != null || row.ExpiresAt <= DateTime.UtcNow)
            return null;
        return row;
    }

    /// <summary>The organization sign-ups land in: the oldest active tenant (a single-organization install has one).</summary>
    public static async Task<Tenant?> TenantAsync(AppDbContext db) =>
        await db.Tenants.Where(t => t.Status == "active").OrderBy(t => t.Id).FirstOrDefaultAsync()
        ?? await db.Tenants.OrderBy(t => t.Id).FirstOrDefaultAsync();

    /// <summary>A URL-safe slug for the company, unique in the tenant (acme, acme-2, …).</summary>
    public static async Task<string> UniqueSlugAsync(AppDbContext db, int tenantId, string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Normalize(NormalizationForm.FormKD).ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > 50) slug = slug[..50].Trim('-');
        if (slug.Length == 0) slug = "company";
        var taken = await db.Entities.AsNoTracking().Where(e => e.TenantId == tenantId && e.Slug.StartsWith(slug))
            .Select(e => e.Slug).ToListAsync();
        if (!taken.Contains(slug)) return slug;
        for (var i = 2; ; i++)
            if (!taken.Contains($"{slug}-{i}")) return $"{slug}-{i}";
    }

    public sealed record Completed(AppUser User, Entity Company, string? DuplicateOf);

    /// <summary>
    /// Create the company, the login and the AI cap for a live request, in ONE transaction:
    /// the link is claimed inside it, so a failure (or a username taken in the meantime)
    /// leaves the link usable and nothing half-made. Returns an error code instead when the
    /// username or email was taken since the form was sent.
    /// </summary>
    public static async Task<(Completed? Done, string Error)> CompleteAsync(AppDbContext db, ScopingService sc,
        SignupRequest req, string password)
    {
        var tenant = await TenantAsync(db);
        if (tenant == null) return (null, "no_tenant");
        var lowered = req.Username.ToLowerInvariant();
        var email = req.Email.ToLowerInvariant();

        await using var tx = await db.Database.BeginTransactionAsync();
        var now = DateTime.UtcNow;
        var claimed = await db.SignupRequests
            .Where(r => r.Id == req.Id && r.UsedAt == null && r.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.UsedAt, now));
        if (claimed != 1) return (null, "invalid_link");
        if (await db.Users.AnyAsync(u => u.Username.ToLower() == lowered)) return (null, "username_taken");
        if (await db.Users.AnyAsync(u => u.Email.ToLower() == email)) return (null, "email_taken");

        var companyName = req.CompanyName.Trim();
        var nameLower = companyName.ToLowerInvariant();
        var duplicateOf = await db.Entities.AsNoTracking()
            .Where(e => e.TenantId == tenant.Id && e.ParentId == null && e.Name.ToLower() == nameLower)
            .Select(e => e.Name).FirstOrDefaultAsync();

        var company = new Entity
        {
            TenantId = tenant.Id, Name = companyName,
            Slug = await UniqueSlugAsync(db, tenant.Id, companyName),
            CreatedAt = now, UpdatedAt = now,
        };
        db.Entities.Add(company);
        var user = new AppUser
        {
            Username = req.Username,
            Password = DjangoPasswordHasher.Hash(password),
            IsActive = true,
            Email = req.Email,
            FirstName = req.Username,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var profile = new Profile { UserId = user.Id, Role = Roles.Admin, TenantId = tenant.Id };
        profile.Entities.Add(company);
        db.Profiles.Add(profile);
        await db.SaveChangesAsync();
        user.Profile = profile;

        await db.SignupRequests.Where(r => r.Id == req.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.UserId, user.Id).SetProperty(r => r.EntityId, company.Id));

        // the new company's monthly AI cap — set as a billing manager would, so only
        // the organization can change it (a company admin never sets their company's cap)
        var cap = AiCap(sc);
        if (cap > 0)
        {
            var config = AiQuota.LoadConfig(sc);
            var id = company.Id.ToString(CultureInfo.InvariantCulture);
            config.Entities[id] = cap;
            if (!config.ManagerSet(AiQuotaConfig.EntityKey(id))) config.SetByManager.Add(AiQuotaConfig.EntityKey(id));
            AiQuota.SaveConfig(sc, config);
        }

        AuditTrail.Add(db, "entity.create", $"{tenant.Slug}/{company.Slug}", "self sign-up",
            actor: user.Username, entityId: company.Id, userId: user.Id);
        AuditTrail.Add(db, "user.create", user.Username,
            $"self sign-up: company admin of {companyName}" + (cap > 0 ? $"; AI cap {cap:0.##} a month" : ""),
            actor: user.Username, entityId: company.Id, userId: user.Id);
        AuditTrail.Add(db, "signup.completed", user.Username,
            $"created {companyName} ({company.Slug})" + (duplicateOf != null ? $"; same name as the existing company {duplicateOf}" : ""),
            actor: user.Username, entityId: company.Id, userId: user.Id);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return (new Completed(user, company, duplicateOf), "");
    }

    /// <summary>Tell the organization's admins (never a company admin of another company).</summary>
    public static async Task NotifyAdminsAsync(AppDbContext db, Completed done)
    {
        try
        {
            var body = $"{done.User.Username} ({SystemEmail.MaskEmail(done.User.Email)}) signed up and created {done.Company.Name}."
                       + (done.DuplicateOf != null
                           ? $" A company named {done.DuplicateOf} already exists — check whether it is the same business."
                           : "");
            await NotificationService.NotifyAsync(db, NotificationCategories.Admin, "signup",
                "New sign-up: " + done.Company.Name, body, "/users",
                new NotificationAudience { RoleSlugs = new[] { Roles.SuperAdmin, Roles.Admin }, TenantId = done.Company.TenantId },
                new NotifyOptions { RefKey = "signup:" + done.Company.Id });
        }
        catch { /* an alert never undoes a sign-up */ }
    }

    // ---- the emails ------------------------------------------------------------------

    private sealed record Words(string Subject, string Body, string Button, string ExistsSubject, string ExistsBody);

    private static readonly Dictionary<string, Words> Dictionary = new()
    {
        ["en"] = new Words(
            Subject: "Confirm your email to finish signing up for ChatBranch",
            Body: "Hello {username},\n\nSomeone (we hope you) asked to create {company} on ChatBranch with this email address.\n\n"
                  + "To finish, open this link and choose your password:\n\n{link}\n\n"
                  + "The link works once, until {expires}. Your username is {username}.\n\n"
                  + "If this wasn't you, ignore this email — nothing has been created.",
            Button: "Choose my password",
            ExistsSubject: "You already have a ChatBranch login",
            ExistsBody: "Hello,\n\nSomeone (we hope you) tried to sign up for ChatBranch with this email address, but it already has a login: {existing}.\n\n"
                        + "Sign in here:\n\n{login}\n\n"
                        + "If you've forgotten your password, ask your administrator to send you a password reset link. If this wasn't you, ignore this email."),
        ["ms"] = new Words(
            Subject: "Sahkan e-mel anda untuk melengkapkan pendaftaran ChatBranch",
            Body: "Helo {username},\n\nSeseorang (harapnya anda) meminta untuk mencipta {company} di ChatBranch dengan alamat e-mel ini.\n\n"
                  + "Untuk selesai, buka pautan ini dan pilih kata laluan anda:\n\n{link}\n\n"
                  + "Pautan ini berfungsi sekali sahaja, sehingga {expires}. Nama pengguna anda ialah {username}.\n\n"
                  + "Jika ini bukan anda, abaikan e-mel ini — tiada apa-apa yang dicipta.",
            Button: "Pilih kata laluan saya",
            ExistsSubject: "Anda sudah mempunyai log masuk ChatBranch",
            ExistsBody: "Helo,\n\nSeseorang (harapnya anda) cuba mendaftar ChatBranch dengan alamat e-mel ini, tetapi ia sudah mempunyai log masuk: {existing}.\n\n"
                        + "Log masuk di sini:\n\n{login}\n\n"
                        + "Jika anda terlupa kata laluan, minta pentadbir anda menghantar pautan set semula kata laluan. Jika ini bukan anda, abaikan e-mel ini."),
        ["zh"] = new Words(
            Subject: "确认您的邮箱以完成 ChatBranch 注册",
            Body: "{username}，您好：\n\n有人（希望是您）使用此邮箱申请在 ChatBranch 上创建 {company}。\n\n"
                  + "请打开以下链接并设置您的密码以完成注册：\n\n{link}\n\n"
                  + "此链接仅可使用一次，有效期至 {expires}。您的用户名是 {username}。\n\n"
                  + "如果这不是您本人的操作，请忽略此邮件——不会创建任何内容。",
            Button: "设置我的密码",
            ExistsSubject: "您已有 ChatBranch 账号",
            ExistsBody: "您好：\n\n有人（希望是您）尝试使用此邮箱注册 ChatBranch，但该邮箱已有账号：{existing}。\n\n"
                        + "请在此登录：\n\n{login}\n\n"
                        + "如果您忘记了密码，请让管理员给您发送重设密码链接。如果这不是您本人的操作，请忽略此邮件。"),
    };

    private static string Fill(string template, IReadOnlyDictionary<string, string> values) =>
        Regex.Replace(template, @"\{([a-z]+)\}", m => values.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value);

    public static WelcomeEmail.Message ConfirmEmail(string locale, string username, string company, string link,
        DateTime expiresUtc, TimeZoneInfo zone)
    {
        var lang = WelcomeEmail.Normalize(locale);
        var w = Dictionary[lang];
        var values = new Dictionary<string, string>
        {
            ["username"] = username, ["company"] = company, ["link"] = link,
            ["expires"] = WelcomeEmail.FormatExpiry(expiresUtc, zone, lang),
        };
        return new WelcomeEmail.Message(Fill(w.Subject, values), Fill(w.Body, values), w.Button, link);
    }

    public static WelcomeEmail.Message ExistsEmail(string locale, string existingUsername, string loginUrl)
    {
        var w = Dictionary[WelcomeEmail.Normalize(locale)];
        var values = new Dictionary<string, string> { ["existing"] = existingUsername, ["login"] = loginUrl };
        return new WelcomeEmail.Message(Fill(w.ExistsSubject, values), Fill(w.ExistsBody, values), "", "");
    }

    public static TimeZoneInfo Zone(ScopingService sc)
    {
        try { return OrgClock.Zone(sc); } catch { return TimeZoneInfo.Utc; }
    }
}
