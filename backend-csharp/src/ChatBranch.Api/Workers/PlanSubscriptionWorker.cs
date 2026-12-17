using ChatBranch.Data;
using ChatBranch.Data.Ai;
using ChatBranch.Data.Integrations;

namespace ChatBranch.Api.Workers;

/// <summary>
/// Re-reads monthly plan subscriptions from Stripe (<see cref="PlanSubscriptions.SyncDueAsync"/>):
/// each running one every few hours (renewals, failed payments, cancellations, receipts)
/// and each open checkout every few minutes for a day (activates a paid one whose webhook
/// never arrived). So plans keep working even on a Stripe webhook that only sends the
/// events AI-credit top-ups need.
///
/// Env <c>PLAN_SYNC_WORKER=0</c> disables it (the test host does, and calls the service
/// directly); <c>PLAN_SYNC_INTERVAL</c> = seconds between passes (default 300, minimum 60).
/// </summary>
public class PlanSubscriptionWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<PlanSubscriptionWorker> _log;

    public PlanSubscriptionWorker(IServiceScopeFactory scopes, ILogger<PlanSubscriptionWorker> log)
    {
        _scopes = scopes;
        _log = log;
    }

    public static bool Enabled =>
        Environment.GetEnvironmentVariable("PLAN_SYNC_WORKER") is not ("0" or "false" or "off");

    public static TimeSpan Interval =>
        TimeSpan.FromSeconds(Math.Max(60,
            int.TryParse(Environment.GetEnvironmentVariable("PLAN_SYNC_INTERVAL"), out var s) ? s : 300));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) return;
        try { await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken); }
        catch (TaskCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var sp = scope.ServiceProvider;
                var db = sp.GetRequiredService<AppDbContext>();
                var sc = sp.GetRequiredService<ScopingService>();
                var stripe = sp.GetService<IStripeGateway>()
                             ?? new StripeHttpGateway(sp.GetRequiredService<IHttpClientFactory>());
                var n = await PlanSubscriptions.SyncDueAsync(db, sc, stripe, stoppingToken);
                if (n > 0) _log.LogInformation("Plan subscriptions: re-read {Count} from Stripe", n);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { _log.LogError(ex, "Plan subscription sync failed"); }
            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
