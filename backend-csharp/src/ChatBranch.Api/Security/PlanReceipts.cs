using System.Globalization;
using ChatBranch.Data;
using ChatBranch.Data.Ai;
using ChatBranch.Data.Audit;
using ChatBranch.Data.Channels;
using ChatBranch.Data.Integrations;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;

namespace ChatBranch.Api.Security;

/// <summary>
/// The receipt email for a paid plan invoice (<see cref="PlanSubscriptions.ReceiptSender"/>),
/// sent through Settings → System email to the person who bought the plan, in their own
/// language, with Stripe's receipt link. Stripe may send its own receipt too (a Stripe
/// dashboard setting); this one does not depend on it. Best effort: a missing mail server
/// or a refused send is audited, never retried, and never touches the payment.
/// </summary>
public static class PlanReceipts
{
    private sealed record Words(string Subject, string Body, string Button);

    private static readonly Dictionary<string, Words> Dictionary = new()
    {
        ["en"] = new Words(
            "Receipt: ChatBranch {plan} plan — {amount}",
            "Hello {name},\n\nThank you — we received {amount} for {company}'s ChatBranch {plan} plan{period}.\n\n"
            + "Invoice: {number}\n\nYour receipt and invoice are here:\n\n{link}\n\n"
            + "You can see every payment, change plan or cancel on the Billing page in ChatBranch.",
            "View receipt"),
        ["ms"] = new Words(
            "Resit: Pelan ChatBranch {plan} — {amount}",
            "Helo {name},\n\nTerima kasih — kami telah menerima {amount} untuk pelan ChatBranch {plan} {company}{period}.\n\n"
            + "Invois: {number}\n\nResit dan invois anda ada di sini:\n\n{link}\n\n"
            + "Anda boleh melihat setiap bayaran, menukar pelan atau membatalkannya di halaman Bil dalam ChatBranch.",
            "Lihat resit"),
        ["zh"] = new Words(
            "收据：ChatBranch {plan} 套餐 — {amount}",
            "{name}，您好：\n\n谢谢！我们已收到 {company} 的 ChatBranch {plan} 套餐费用 {amount}{period}。\n\n"
            + "发票：{number}\n\n您的收据和发票在这里：\n\n{link}\n\n"
            + "您可以在 ChatBranch 的账单页面查看每笔付款、更换套餐或取消。",
            "查看收据"),
    };

    public static async Task SendAsync(IServiceProvider root, AppDbContext db, ScopingService sc,
        PlanSubscription row, PlanInvoice inv)
    {
        if (row.CreatedByUserId is not int uid) return;
        var user = await db.Users.AsNoTracking().Where(u => u.Id == uid)
            .Select(u => new { u.Username, u.Email, u.FirstName, Prefs = u.Profile != null ? u.Profile.Preferences : "" })
            .FirstOrDefaultAsync();
        if (user == null || !SystemEmail.IsEmail(user.Email ?? "")) return;
        var (server, _) = SystemEmail.Resolve(sc);
        if (server == null)
        {
            AuditTrail.Write(db, "billing.plan.receipt_skipped", $"plan_invoice:{inv.Id}",
                "No receipt email: System email is not set up (Stripe's own receipt link is on the Billing page).",
                actor: PlanSubscriptions.Actor, source: AuditSources.System, entityId: row.EntityId);
            return;
        }
        var locale = "en";
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(user.Prefs) ? "{}" : user.Prefs);
            if (doc.RootElement.TryGetProperty("locale", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.String)
                locale = l.GetString() ?? "en";
        }
        catch { /* the default language */ }
        var lang = WelcomeEmail.Normalize(locale);
        var w = Dictionary.TryGetValue(lang, out var found) ? found : Dictionary["en"];
        var company = await db.Entities.AsNoTracking().Where(e => e.Id == row.EntityId).Select(e => e.Name).FirstOrDefaultAsync() ?? "";
        var amount = AiCredit.Money(inv.Currency, inv.AmountMinor / (double)(StripeConfig.MinorFactor(inv.Currency) ?? 100));
        var period = inv.PeriodStart is DateTime ps && inv.PeriodEnd is DateTime pe
            ? $" ({ps.ToString("d MMM yyyy", CultureInfo.InvariantCulture)} – {pe.ToString("d MMM yyyy", CultureInfo.InvariantCulture)})"
            : "";
        var link = inv.HostedUrl.Length > 0 ? inv.HostedUrl : inv.PdfUrl;
        string Fill(string t) => t.Replace("{name}", string.IsNullOrWhiteSpace(user.FirstName) ? user.Username : user.FirstName)
            .Replace("{amount}", amount).Replace("{company}", company).Replace("{plan}", row.PlanLabel)
            .Replace("{period}", period).Replace("{number}", inv.Number.Length > 0 ? inv.Number : inv.InvoiceId)
            .Replace("{link}", link);
        var transport = root.GetRequiredService<IEmailTransport>();
        var result = await SystemEmail.SendAsync(transport, server, user.Email!, user.Username, Fill(w.Subject),
            Fill(w.Body), link.Length > 0 ? w.Button : null, link.Length > 0 ? link : null);
        AuditTrail.Write(db, result.Ok ? "billing.plan.receipt_sent" : "billing.plan.receipt_failed", $"plan_invoice:{inv.Id}",
            result.Ok
                ? $"Receipt for {amount} ({row.PlanLabel}) emailed to {SystemEmail.MaskEmail(user.Email!)}"
                : $"Receipt email to {SystemEmail.MaskEmail(user.Email!)} not sent: {MailKitEmailTransport.Scrub(result.Detail, server)}",
            actor: PlanSubscriptions.Actor, source: AuditSources.System, entityId: row.EntityId);
    }
}
