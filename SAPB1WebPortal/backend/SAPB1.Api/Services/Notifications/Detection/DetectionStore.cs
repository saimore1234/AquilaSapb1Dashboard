using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Notifications.Detection;

public sealed class DetectorStateRecord
{
    public string CompanyCode { get; set; } = "";
    public int RuleId { get; set; }
    public string? RuleName { get; set; }
    public string? RuleStatus { get; set; }
    public string Detector { get; set; } = "";
    public string EventId { get; set; } = "";
    public long? RuleVersion { get; set; }
    public string? EngineEpoch { get; set; }
    public long? FloorPosition { get; set; }
    public long? HighPosition { get; set; }
    public string Status { get; set; } = "New";
    public string? Note { get; set; }
    public DateTime? LastRunAtUtc { get; set; }
    public DateTime? LastSuccessAtUtc { get; set; }
    public DateTime? NextRunAtUtc { get; set; }
    public int ConsecutiveFailures { get; set; }
    public int QueuedTotal { get; set; }
    /// <summary>Seconds since the last successful run, measured on the database's clock.</summary>
    public int? SecondsSinceSuccess { get; set; }
}

/// <summary>
/// Detector positions, leases and the ledger. Leases are database rows, so they hold across processes and restarts. Every change to a
/// position is fenced: it applies only while the caller still owns an unexpired lease.
/// </summary>
public class DetectionStore
{
    private readonly IPortalConnectionFactory _portal;
    private readonly string _p;

    public DetectionStore(IPortalConnectionFactory portal, string tablePrefix = "dbo.")
    {
        _portal = portal;
        _p = tablePrefix + "Notification";
    }

    private async Task<T> RunAsync<T>(Func<DbConnection, Task<T>> work, CancellationToken ct)
    {
        using var db = (DbConnection)_portal.CreateConnection();
        try
        {
            await db.OpenAsync(ct);
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number is 208 or 207) { throw new NotificationSchemaMissingException(ex); }
    }

    private const string Columns = "CompanyCode, RuleId, Detector, EventId, RuleVersion, EngineEpoch, FloorPosition, HighPosition, Status, Note, LastRunAtUtc, LastSuccessAtUtc, NextRunAtUtc, ConsecutiveFailures, QueuedTotal";

    private const string Owned = "CompanyCode = @company AND RuleId = @ruleId AND Detector = @detector AND LeaseOwner = @owner AND LeaseUntilUtc > SYSUTCDATETIME()";

    /// <summary>
    /// Takes the lease for one company, rule and detector, creating the row the first time. Null when someone else holds it or it is not
    /// yet time to run.
    /// </summary>
    public Task<DetectorStateRecord?> TryLeaseAsync(string company, int ruleId, string detector, string eventId, string owner, int leaseSeconds, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var key = new { company, ruleId, detector, eventId, owner, leaseSeconds };
            try
            {
                await db.ExecuteAsync(new CommandDefinition($@"
                    INSERT INTO {_p}DetectorState (CompanyCode, RuleId, Detector, EventId)
                    SELECT @company, @ruleId, @detector, @eventId
                    WHERE NOT EXISTS (SELECT 1 FROM {_p}DetectorState WHERE CompanyCode = @company AND RuleId = @ruleId AND Detector = @detector)", key, cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627) { /* another process created it */ }

            return await db.QuerySingleOrDefaultAsync<DetectorStateRecord?>(new CommandDefinition($@"
                UPDATE {_p}DetectorState SET LeaseOwner = @owner, LeaseUntilUtc = DATEADD(second, @leaseSeconds, SYSUTCDATETIME()),
                    LastRunAtUtc = SYSUTCDATETIME(), EventId = @eventId
                OUTPUT INSERTED.CompanyCode, INSERTED.RuleId, INSERTED.Detector, INSERTED.EventId, INSERTED.RuleVersion, INSERTED.EngineEpoch,
                       INSERTED.FloorPosition, INSERTED.HighPosition, INSERTED.Status, INSERTED.Note, INSERTED.ConsecutiveFailures, INSERTED.QueuedTotal,
                       DATEDIFF(second, INSERTED.LastSuccessAtUtc, SYSUTCDATETIME()) AS SecondsSinceSuccess
                WHERE CompanyCode = @company AND RuleId = @ruleId AND Detector = @detector
                  AND (LeaseOwner IS NULL OR LeaseUntilUtc <= SYSUTCDATETIME())
                  AND (NextRunAtUtc IS NULL OR NextRunAtUtc <= SYSUTCDATETIME())", key, cancellationToken: ct));
        }, ct);

    public Task<bool> RenewAsync(string company, int ruleId, string detector, string owner, int leaseSeconds, CancellationToken ct = default) => RunAsync(async db =>
        await db.ExecuteAsync(new CommandDefinition(
            $"UPDATE {_p}DetectorState SET LeaseUntilUtc = DATEADD(second, @leaseSeconds, SYSUTCDATETIME()) WHERE {Owned}",
            new { company, ruleId, detector, owner, leaseSeconds }, cancellationToken: ct)) == 1, ct);

    /// <summary>Start (again) from the present: nothing up to <paramref name="current"/> will be announced.</summary>
    public Task<bool> BaselineAsync(string company, int ruleId, string detector, string owner, long ruleVersion, string epoch, long current, string note, CancellationToken ct = default) =>
        RunAsync(async db => await db.ExecuteAsync(new CommandDefinition($@"
            UPDATE {_p}DetectorState SET RuleVersion = @ruleVersion, EngineEpoch = @epoch, FloorPosition = @current, HighPosition = @current, Note = @note
            WHERE {Owned}", new { company, ruleId, detector, owner, ruleVersion, epoch, current, note }, cancellationToken: ct)) == 1, ct);

    /// <summary>Moves the position forward only, and only for the lease owner.</summary>
    public Task<bool> AdvanceAsync(string company, int ruleId, string detector, string owner, long high, int queued, CancellationToken ct = default) => RunAsync(async db =>
        await db.ExecuteAsync(new CommandDefinition($@"
            UPDATE {_p}DetectorState SET HighPosition = CASE WHEN @high > HighPosition THEN @high ELSE HighPosition END, QueuedTotal = QueuedTotal + @queued
            WHERE {Owned}", new { company, ruleId, detector, owner, high, queued }, cancellationToken: ct)) == 1, ct);

    /// <summary>Ends a run and releases the lease. A failure keeps the position and waits longer each time, at most an hour.</summary>
    public Task<bool> FinishAsync(string company, int ruleId, string detector, string owner, string status, string? note, int pollSeconds, CancellationToken ct = default) =>
        RunAsync(async db => await db.ExecuteAsync(new CommandDefinition($@"
            UPDATE {_p}DetectorState SET Status = @status, Note = ISNULL(@note, Note), LeaseOwner = NULL, LeaseUntilUtc = NULL,
                LastSuccessAtUtc = CASE WHEN @status = 'Ok' THEN SYSUTCDATETIME() ELSE LastSuccessAtUtc END,
                ConsecutiveFailures = CASE WHEN @status = 'Error' THEN ConsecutiveFailures + 1 ELSE 0 END,
                NextRunAtUtc = DATEADD(second,
                    CASE WHEN @status <> 'Error' THEN @pollSeconds
                         WHEN @pollSeconds * POWER(2, CASE WHEN ConsecutiveFailures > 4 THEN 4 ELSE ConsecutiveFailures END) > 3600 THEN 3600
                         ELSE @pollSeconds * POWER(2, CASE WHEN ConsecutiveFailures > 4 THEN 4 ELSE ConsecutiveFailures END) END, SYSUTCDATETIME())
            WHERE {Owned}", new { company, ruleId, detector, owner, status, note = Cut(note, 300), pollSeconds }, cancellationToken: ct)) == 1, ct);

    /// <summary>The engine is off: every position of the company is marked so; the next "on" period starts afresh.</summary>
    public Task<int> MarkEngineOffAsync(string company, CancellationToken ct = default) => RunAsync(db => db.ExecuteAsync(new CommandDefinition($@"
        UPDATE {_p}DetectorState SET Status = 'EngineOff', EngineEpoch = NULL, Note = 'The engine is off. Detection will restart from the present.'
        WHERE CompanyCode = @company AND Status <> 'EngineOff'", new { company }, cancellationToken: ct)), ct);

    public Task<List<DetectorStateRecord>> ListAsync(string company, CancellationToken ct = default) => RunAsync(async db =>
        (await db.QueryAsync<DetectorStateRecord>(new CommandDefinition($@"
            SELECT {string.Join(", ", Columns.Split(", ").Select(c => "s." + c))}, r.Name AS RuleName, r.Status AS RuleStatus
            FROM {_p}DetectorState s LEFT JOIN {_p}Rule r ON r.Id = s.RuleId
            WHERE s.CompanyCode = @company AND (r.IsDeleted = 0 OR r.IsDeleted IS NULL) ORDER BY r.Name, s.Detector", new { company }, cancellationToken: ct))).ToList(), ct);

    // ---- ledger ---------------------------------------------------------------------------------

    public Task<bool> SeenAsync(string company, int ruleId, string fingerprint, CancellationToken ct = default) => RunAsync(async db =>
        await db.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {_p}DetectionLedger WHERE CompanyCode = @company AND RuleId = @ruleId AND Fingerprint = @fingerprint",
            new { company, ruleId, fingerprint }, cancellationToken: ct)) > 0, ct);

    /// <summary>Written after the queue insert: if the process stops in between, the queue's unique key absorbs the repeat.</summary>
    public Task<bool> RecordAsync(string company, int ruleId, string fingerprint, long position, string reference, string outcome, long? queueId, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            try
            {
                await db.ExecuteAsync(new CommandDefinition($@"
                    INSERT INTO {_p}DetectionLedger (CompanyCode, RuleId, Fingerprint, Position, EventReference, Outcome, QueueId)
                    VALUES (@company, @ruleId, @fingerprint, @position, @reference, @outcome, @queueId)",
                    new { company, ruleId, fingerprint, position, reference = Cut(reference, 100), outcome, queueId }, cancellationToken: ct));
                return true;
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627) { return false; }
        }, ct);

    /// <summary>Old ledger rows are removed only when the position is far enough past them that they cannot be read again.</summary>
    public Task<int> CleanupLedgerAsync(string company, int olderThanDays, int overlap, CancellationToken ct = default) => RunAsync(db => db.ExecuteAsync(new CommandDefinition($@"
        DELETE TOP (5000) l FROM {_p}DetectionLedger l
        WHERE l.CompanyCode = @company AND l.AtUtc < DATEADD(day, -@olderThanDays, SYSUTCDATETIME())
          AND NOT EXISTS (SELECT 1 FROM {_p}DetectorState s WHERE s.CompanyCode = l.CompanyCode AND s.RuleId = l.RuleId
                          AND l.Position > ISNULL(s.HighPosition, 0) - @overlap)",
        new { company, olderThanDays, overlap }, cancellationToken: ct)), ct);

    private static string? Cut(string? text, int length) => text is null || text.Length <= length ? text : text[..length];
}
