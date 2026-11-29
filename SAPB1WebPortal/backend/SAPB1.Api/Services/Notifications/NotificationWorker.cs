using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Notifications.Detection;

namespace SAPB1.Api.Services.Notifications;

/// <summary>
/// The background loop. Sending runs only when server configuration has Notifications:Worker:Enabled=true (default false) and then
/// still needs the engine switch, the email service and, in this version, a local test mail server. Retention clean-up runs by
/// default (Notifications:Retention:Enabled). IIS must keep the application running for either to happen while nobody uses the portal.
/// </summary>
public class NotificationWorker : BackgroundService
{
    private static readonly TimeSpan CleanupEvery = TimeSpan.FromHours(12);

    private readonly IServiceScopeFactory _scopes;
    private readonly ICompanyRegistry _companies;
    private readonly IConfiguration _config;
    private readonly ILogger<NotificationWorker> _log;
    // identifies this process in the queue lock and the send ledger
    private readonly string _id = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    public NotificationWorker(IServiceScopeFactory scopes, ICompanyRegistry companies, IConfiguration config, ILogger<NotificationWorker> log)
    {
        _scopes = scopes; _companies = companies; _config = config; _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // read leniently: an exception here would stop the whole application
        var sending = NotificationDelivery.Flag(_config, "Notifications:Worker:Enabled", false);
        var retention = NotificationDelivery.Flag(_config, "Notifications:Retention:Enabled", true);
        if (!sending && !retention) return;
        var poll = TimeSpan.FromSeconds(Math.Clamp(int.TryParse(_config["Notifications:Worker:PollSeconds"], out var seconds) ? seconds : 30, 5, 3600));
        var nextCleanup = DateTime.UtcNow;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(sending ? poll : TimeSpan.FromMinutes(5), stoppingToken); // never at the instant of start-up
                var cleanNow = retention && DateTime.UtcNow >= nextCleanup;
                if (cleanNow) nextCleanup = DateTime.UtcNow + CleanupEvery;

                IReadOnlyList<CompanyOption> companies;
                try { companies = _companies.GetPublicCompanyList(); }
                catch (Exception ex)
                {
                    _log.LogError("Notification worker could not list companies: {Error}", ex.GetType().Name);
                    continue;
                }
                foreach (var company in companies)
                {
                    await Safely(company.Code, "expiry", s => s.GetRequiredService<QueueStore>().ExpireAsync(company.Code, stoppingToken), stoppingToken);
                    if (cleanNow) await Safely(company.Code, "clean-up", async s =>
                    {
                        await s.GetRequiredService<QueueStore>().CleanupAsync(company.Code, stoppingToken);
                        await s.GetRequiredService<DetectionStore>().CleanupLedgerAsync(company.Code, NotificationDelivery.BodyRetentionDays,
                            DetectionOptions.From(_config).Overlap, stoppingToken);
                    }, stoppingToken);
                    if (sending) await Safely(company.Code, "delivery", s => s.GetRequiredService<DeliveryProcessor>().RunAsync(company.Code, _id, stoppingToken), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { /* shutting down */ }
    }

    /// <summary>One company's failure never stops the loop or the application.</summary>
    private async Task Safely(string company, string what, Func<IServiceProvider, Task> work, CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            await work(scope.ServiceProvider);
        }
        catch (NotificationSchemaMissingException) { /* the migration scripts have not been run: nothing to do */ }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogError("Notification {Task} for {Company} failed with {Error}", what, company, ex.GetType().Name);
        }
    }
}
