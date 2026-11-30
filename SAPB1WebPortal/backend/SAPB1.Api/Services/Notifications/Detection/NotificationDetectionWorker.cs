using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Notifications.Detection;

/// <summary>
/// The background polling loop. Off unless Notifications:Detector:Enabled is true and every detector setting is valid. With no detector
/// registered (the case in this version) a run finds nothing to do. One company's failure never stops the others or the application.
/// Started with Enabled set to false, it forgets the stored positions once, so that nothing from the switched-off time is announced later.
/// </summary>
public class NotificationDetectionWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ICompanyRegistry _companies;
    private readonly IConfiguration _config;
    private readonly ILogger<NotificationDetectionWorker> _log;
    private readonly string _id = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    public NotificationDetectionWorker(IServiceScopeFactory scopes, ICompanyRegistry companies, IConfiguration config, ILogger<NotificationDetectionWorker> log)
    {
        _scopes = scopes; _companies = companies; _config = config; _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = DetectionOptions.From(_config);
        if (options.Errors.Count > 0) _log.LogError("Notification detection is off because of its configuration: {Problems}", string.Join(" ", options.Errors));
        if (!options.Active)
        {
            // only when it says "false": an absent setting means detection was never configured, and nothing is touched
            if (bool.TryParse(_config["Notifications:Detector:Enabled"], out var on) && !on) await ForgetPositionsAsync(stoppingToken);
            return;
        }

        // wake often enough to honour each rule's next-run time; the per-rule interval is the poll setting
        var tick = TimeSpan.FromSeconds(Math.Min(options.PollSeconds, 60));
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(tick, stoppingToken);
                try
                {
                    foreach (var company in _companies.GetPublicCompanyList()) await RunCompanyAsync(company.Code, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _log.LogError("Notification detection could not run: {Error}", ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { /* shutting down */ }
    }

    private async Task ForgetPositionsAsync(CancellationToken ct)
    {
        await Task.Yield(); // never hold up application start
        try
        {
            foreach (var company in _companies.GetPublicCompanyList())
            {
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<DetectionStore>().MarkDetectionOffAsync(company.Code, ct);
            }
        }
        catch (NotificationSchemaMissingException) { /* the migration scripts have not been run: there are no positions */ }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogError("Notification detection positions could not be reset: {Error}", ex.GetType().Name);
        }
    }

    private async Task RunCompanyAsync(string company, CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<DetectionRunner>().RunAsync(company, _id, ct);
            await scope.ServiceProvider.GetRequiredService<Reminders.ReminderRunner>().RunAsync(company, _id, ct: ct);
        }
        catch (NotificationSchemaMissingException) { /* the migration scripts have not been run */ }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogError("Notification detection for {Company} failed with {Error}", company, ex.GetType().Name);
        }
    }
}
