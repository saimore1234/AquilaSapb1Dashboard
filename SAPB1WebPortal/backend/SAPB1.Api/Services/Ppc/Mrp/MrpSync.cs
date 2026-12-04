using System.Collections.Concurrent;
using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Data;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Notifications;
using SAPB1.Api.Services.Ppc.Bom;
using SAPB1.Api.Services.Ppc.Execution;

namespace SAPB1.Api.Services.Ppc.Mrp;

/// <summary>Settings of the automatic sales order synchronisation (section Mrp:Sync). Off unless Enabled is true.</summary>
public sealed class MrpSyncOptions
{
    public bool Enabled { get; init; }
    public int IntervalSeconds { get; init; } = 300;
    public int LookbackDays { get; init; } = 60;
    public int MaxBackoffSeconds { get; init; } = 3600;
    /// <summary>Companies to synchronise; empty = every configured company.</summary>
    public string[] Companies { get; init; } = Array.Empty<string>();

    public static MrpSyncOptions From(IConfiguration config)
    {
        var s = config.GetSection("Mrp:Sync");
        return new MrpSyncOptions
        {
            Enabled = s.GetValue("Enabled", false),
            IntervalSeconds = Math.Clamp(s.GetValue("IntervalSeconds", 300), 5, 86_400),
            LookbackDays = Math.Clamp(s.GetValue("LookbackDays", 60), 1, 366),
            MaxBackoffSeconds = Math.Clamp(s.GetValue("MaxBackoffSeconds", 3600), 30, 86_400),
            Companies = (s["Companies"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        };
    }
}

public class MrpSyncCompanyState
{
    public string Company { get; set; } = "";
    public bool Running { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public DateTime? LastSuccessAt { get; set; }
    public string? LastError { get; set; }
    public int ConsecutiveFailures { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public MrpSyncResult? LastResult { get; set; }
}

public class MrpSyncRun
{
    public int Id { get; set; }
    public string RunTrigger { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string Outcome { get; set; } = "";
    public int Seen { get; set; }
    public int Created { get; set; }
    public int Amended { get; set; }
    public int Cancelled { get; set; }
    public int FailedCount { get; set; }
    public string? Message { get; set; }
    public string StartedBy { get; set; } = "";
}

public record MrpSyncStatus(bool Enabled, int IntervalSeconds, int LookbackDays, string Mode, MrpSyncCompanyState? State, DateTime? LastSuccessAt, List<MrpSyncRun> Recent);

/// <summary>
/// One synchronisation at a time per company, scheduled or manual: an in-process lock and a database application lock (so two API instances
/// never overlap either). Every run is written to PpcMrpSyncRuns with its outcome. Failures back off exponentially up to MaxBackoffSeconds.
/// </summary>
public class MrpSyncCoordinator
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MrpSyncCompanyState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _clock;
    public MrpSyncOptions Options { get; }

    public MrpSyncCoordinator(IConfiguration config, TimeProvider clock)
    {
        Options = MrpSyncOptions.From(config);
        _clock = clock;
    }

    // the schedule uses real elapsed time (the application clock may be fixed in tests and previews)
    private static DateTime Now => DateTime.UtcNow;
    public MrpSyncCompanyState State(string company) => _states.GetOrAdd(company, c => new MrpSyncCompanyState { Company = c });
    public bool Due(string company) => State(company) is { Running: false } s && (s.NextAttemptAt is null || s.NextAttemptAt <= Now);

    /// <summary>Runs <paramref name="work"/> if no other synchronisation of the company is running; otherwise returns null (scheduled) or throws (manual).</summary>
    public async Task<MrpSyncResult?> RunAsync(string company, string trigger, string user, IPortalConnectionFactory portal, Func<CancellationToken, Task<MrpSyncResult>> work, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(company, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct)) return Busy(trigger);
        var state = State(company);
        try
        {
            using var held = portal.CreateConnection();
            held.Open();
            // session lock on the portal database: held while the work runs, released when the connection closes
            if (await held.ExecuteScalarAsync<int>("DECLARE @r int; EXEC @r = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r;",
                    new { resource = "mrp-sync:" + company }) < 0)
                return Busy(trigger);
            // closing a pooled connection does not end its session, so a session lock would outlive this run: release it explicitly
            await using var release = new AppLockRelease(held, "mrp-sync:" + company);
            state.Running = true;
            state.LastAttemptAt = Now;
            var runId = await held.ExecuteScalarAsync<int>("INSERT INTO dbo.PpcMrpSyncRuns (CompanyCode, RunTrigger, Outcome, StartedBy) VALUES (@company, @trigger, 'Running', @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { company, trigger, user });
            try
            {
                var result = await work(ct);
                var outcome = result.Failed == 0 ? "Success" : result.Failed < result.Seen ? "Partial" : "Failed";
                await held.ExecuteAsync(@"UPDATE dbo.PpcMrpSyncRuns SET FinishedAt = SYSUTCDATETIME(), Outcome = @outcome, Seen = @Seen, Created = @Created, Amended = @Amended, Cancelled = @Cancelled,
                        FailedCount = @Failed, Message = @message WHERE Id = @runId",
                    new { outcome, result.Seen, result.Created, result.Amended, result.Cancelled, result.Failed, message = Cut(string.Join(" ", result.Messages)), runId });
                state.LastResult = result;
                state.LastSuccessAt = Now;   // SAP was read; order-level failures are retried by the event table
                state.LastError = result.Failed > 0 ? Cut(string.Join(" ", result.Messages)) : null;
                state.ConsecutiveFailures = 0;
                state.NextAttemptAt = Now.AddSeconds(Options.IntervalSeconds);
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // SAP could not be read (connection, permissions, missing migration): back off and try again later
                state.ConsecutiveFailures++;
                state.LastError = Cut(Describe(ex));
                var wait = Math.Min(Options.MaxBackoffSeconds, Options.IntervalSeconds * Math.Pow(2, Math.Min(state.ConsecutiveFailures, 16)));
                state.NextAttemptAt = Now.AddSeconds(wait);
                await held.ExecuteAsync("UPDATE dbo.PpcMrpSyncRuns SET FinishedAt = SYSUTCDATETIME(), Outcome = 'Failed', Message = @message WHERE Id = @runId", new { message = state.LastError, runId });
                throw;
            }
        }
        finally
        {
            state.Running = false;
            gate.Release();
        }
    }

    private sealed class AppLockRelease(System.Data.IDbConnection db, string resource) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await db.ExecuteAsync("EXEC sp_releaseapplock @Resource = @resource, @LockOwner = 'Session';", new { resource }); }
            catch (SqlException) { /* the connection is gone, and its lock with it */ }
        }
    }

    private static MrpSyncResult? Busy(string trigger) =>
        trigger == "Manual" ? throw new PpcConflictException("A sales order synchronisation is already running for this company. Try again when it has finished.") : null;

    private static string Describe(Exception ex) => ex switch
    {
        SqlException s => $"SQL Server error {s.Number}: SAP or the portal database could not be read.",
        _ => ex.Message
    };

    private static string Cut(string s) => s.Length > 1000 ? s[..997] + "..." : s;

    public async Task<MrpSyncStatus> StatusAsync(string company, IPortalConnectionFactory portal)
    {
        using var db = portal.CreateConnection();
        var recent = (await db.QueryAsync<MrpSyncRun>("SELECT TOP 20 Id, RunTrigger, StartedAt, FinishedAt, Outcome, Seen, Created, Amended, Cancelled, FailedCount, Message, StartedBy FROM dbo.PpcMrpSyncRuns WHERE CompanyCode = @company ORDER BY Id DESC", new { company })).ToList();
        var lastSuccess = await db.ExecuteScalarAsync<DateTime?>("SELECT MAX(FinishedAt) FROM dbo.PpcMrpSyncRuns WHERE CompanyCode = @company AND Outcome IN ('Success','Partial')", new { company });
        var mode = Options.Enabled ? (Options.Companies.Length == 0 || Options.Companies.Contains(company, StringComparer.OrdinalIgnoreCase) ? "Automatic" : "Manual only (company not in Mrp:Sync:Companies)") : "Manual only (Mrp:Sync:Enabled is off)";
        return new MrpSyncStatus(Options.Enabled, Options.IntervalSeconds, Options.LookbackDays, mode, _states.GetValueOrDefault(company), lastSuccess, recent);
    }
}

/// <summary>The read-only SAP connection a background synchronisation uses for one company (no signed-in user).</summary>
public interface IMrpBackgroundSap
{
    ICompanyConnectionFactory For(string company);
}

/// <summary>
/// The same rule as the notification worker: only the dedicated read-only login Notifications:SapReadConnectionStrings:{Code}, checked by
/// <see cref="BackgroundSapDirectory"/>, and every statement must be a single SELECT (<see cref="PpcReadOnlyGuard"/>). No fallback.
/// </summary>
public class MrpBackgroundSap : IMrpBackgroundSap
{
    private readonly BackgroundSapDirectory _directory;
    public MrpBackgroundSap(ICompanyRegistry registry, ICompanyConfigurationProvider databaseConfig, IConfiguration config) => _directory = new BackgroundSapDirectory(registry, databaseConfig, config);

    public ICompanyConnectionFactory For(string company) => new Connections(() => new ScopedDbConnection(new SqlConnection(_directory.ReadConnectionString(company)), PpcReadOnlyGuard.Require));

    private sealed class Connections(Func<IDbConnection> open) : ICompanyConnectionFactory
    {
        public IDbConnection CreateConnection() => open();
        public IDbConnection CreateUnscopedConnection() => open();
    }
}

/// <summary>The existing MRP services, built around an explicit SAP connection (background work has no signed-in company).</summary>
public static class MrpServices
{
    public static MrpService For(IServiceProvider sp, ICompanyConnectionFactory sap)
    {
        var sapData = ActivatorUtilities.CreateInstance<SqlPpcSapData>(sp, sap);
        var boms = ActivatorUtilities.CreateInstance<BomService>(sp, sap);
        var execution = ActivatorUtilities.CreateInstance<ExecutionService>(sp, sap, boms);
        return ActivatorUtilities.CreateInstance<MrpService>(sp, sap, (IPpcSapData)sapData, boms, execution);
    }

    /// <summary>The machine recommendations of a company outside a request (the background trigger), on that company's SAP connection.</summary>
    public static SAPB1.Api.Services.Ppc.Execution.MachineRecommendationService Recommendations(IServiceProvider sp, ICompanyConnectionFactory sap)
    {
        var sapData = ActivatorUtilities.CreateInstance<SqlPpcSapData>(sp, sap);
        var boms = ActivatorUtilities.CreateInstance<BomService>(sp, sap);
        var execution = ActivatorUtilities.CreateInstance<ExecutionService>(sp, sap, boms);
        var mrp = ActivatorUtilities.CreateInstance<MrpService>(sp, sap, (IPpcSapData)sapData, boms, execution);
        return ActivatorUtilities.CreateInstance<SAPB1.Api.Services.Ppc.Execution.MachineRecommendationService>(sp, mrp, execution);
    }
}

/// <summary>
/// The automatic MRP trigger: every IntervalSeconds it reads the submitted SAP sales orders of each company and plans new, amended and
/// cancelled ones through <see cref="MrpService.SyncAsync"/> (idempotent, versioned). Off unless Mrp:Sync:Enabled is true. A company that fails
/// backs off; the others go on. Stops cleanly on application shutdown.
/// </summary>
public class MrpSyncWorker : BackgroundService
{
    public const string User = "mrp-sync";
    private readonly IServiceScopeFactory _scopes;
    private readonly ICompanyRegistry _companies;
    private readonly MrpSyncCoordinator _coordinator;
    private readonly ILogger<MrpSyncWorker> _log;
    private readonly TimeProvider _clock;

    public MrpSyncWorker(IServiceScopeFactory scopes, ICompanyRegistry companies, MrpSyncCoordinator coordinator, ILogger<MrpSyncWorker> log, TimeProvider clock)
    {
        _clock = clock;
        _scopes = scopes;
        _companies = companies;
        _coordinator = coordinator;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = _coordinator.Options;
        if (!options.Enabled)
        {
            _log.LogInformation("Automatic MRP synchronisation is off (Mrp:Sync:Enabled).");
            return;
        }
        _log.LogInformation("Automatic MRP synchronisation every {Seconds} s.", options.IntervalSeconds);
        var tick = TimeSpan.FromSeconds(Math.Min(options.IntervalSeconds, 30));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(5, options.IntervalSeconds)), stoppingToken);   // let the application start first
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var company in Companies()) await RunOnceAsync(company, stoppingToken);
                await Task.Delay(tick, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { /* shutting down */ }
    }

    private IEnumerable<string> Companies() => _coordinator.Options.Companies.Length > 0 ? _coordinator.Options.Companies : _companies.GetPublicCompanyList().Select(c => c.Code);

    /// <summary>One company, if it is due. Never throws except on shutdown.</summary>
    public async Task RunOnceAsync(string company, CancellationToken ct)
    {
        if (!_coordinator.Due(company)) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var sap = sp.GetRequiredService<IMrpBackgroundSap>().For(company);
            var mrp = MrpServices.For(sp, sap);
            var since = _clock.GetLocalNow().Date.AddDays(-_coordinator.Options.LookbackDays);
            var result = await _coordinator.RunAsync(company, "Schedule", User, sp.GetRequiredService<IPortalConnectionFactory>(), token => mrp.SyncAsync(company, since, User, token), ct);
            if (result is not null)
            {
                _log.LogInformation("MRP sync {Company}: {Seen} orders read, {Created} new, {Amended} amended, {Cancelled} cancelled, {Failed} failed.", company, result.Seen, result.Created, result.Amended, result.Cancelled, result.Failed);
                // preliminary machine recommendations for the sales orders just planned (advisory; reserves nothing)
                var made = await MrpServices.Recommendations(sp, sap).RefreshPendingAsync(company, User);
                if (made > 0) _log.LogInformation("Machine recommendations {Company}: {Count} MRP version(s) evaluated.", company, made);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogError("MRP sync {Company} failed: {Error}. Next attempt {Next:u}.", company, ex.GetType().Name, _coordinator.State(company).NextAttemptAt);
        }
    }
}
