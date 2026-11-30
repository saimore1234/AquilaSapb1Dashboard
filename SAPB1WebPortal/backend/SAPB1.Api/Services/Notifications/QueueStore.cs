using System.Data.Common;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Notifications;

public sealed class QueueRecord
{
    public long Id { get; set; }
    public string CompanyCode { get; set; } = "";
    public int? RuleId { get; set; }
    public string? RuleName { get; set; }
    public string EventId { get; set; } = "";
    public string EventReference { get; set; } = "";
    public string? DocumentNumber { get; set; }
    public string ToAddresses { get; set; } = "";
    public string? CcAddresses { get; set; }
    public string? BccAddresses { get; set; }
    public string Subject { get; set; } = "";
    public string BodyHtml { get; set; } = "";
    public string? BodyText { get; set; }
    public string Status { get; set; } = "Pending";
    public int Attempts { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime ScheduledAtUtc { get; set; }
    public DateTime? SentAtUtc { get; set; }
    public string? LockedBy { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    public string? LastError { get; set; }
    public int? SalespersonCode { get; set; }
    public string? ContextJson { get; set; }
    public string? RecipientDetailJson { get; set; }
    public string? RecipientSetHash { get; set; }
    public string? MessageId { get; set; }
    public DateTime? SendStartedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
    public DateTime? BodyPurgedAtUtc { get; set; }
    public string? ResolvedBy { get; set; }
    public DateTime? ResolvedAtUtc { get; set; }
    public string? ResolutionNote { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public string? CancelReason { get; set; }
}

public enum InsertOutcome { Inserted, Duplicate, Refused }

public sealed class QueueSummaryRecord
{
    public string Status { get; set; } = "";
    public int Total { get; set; }
}

public sealed class AttemptRecord
{
    public DateTime StartedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
    public string? Outcome { get; set; }
    public string? Detail { get; set; }
    public string? ToAddresses { get; set; }
    public string? CcAddresses { get; set; }
    public string? BccAddresses { get; set; }
}

public sealed class DeliverySettings
{
    public bool EngineEnabled { get; set; }
    public int HourlyLimit { get; set; } = NotificationDelivery.MaxPerHour;
    public int MaxAttempts { get; set; } = 5;
    public int RetryMinutes { get; set; } = 5;
    public int BatchSize { get; set; } = 20;
    public int MaxRecipientsPerRun { get; set; } = 100;
    public int LogRetentionDays { get; set; } = 90;
    public DateTime? PausedUntilUtc { get; set; }
    public string? PauseReason { get; set; }
    public bool Paused { get; set; }
    /// <summary>Identifies the current "engine on" period; null while the engine is off.</summary>
    public string? EngineEpoch { get; set; }
}

public enum ReserveStatus { Reserved, LimitReached, LeaseLost, NotAllowed }

public sealed record Reservation(ReserveStatus Status, long AttemptId = 0, int WaitMinutes = 0);

public sealed record QueueFilter(IReadOnlyList<string> Statuses, int? RuleId, DateTime? FromUtc, DateTime? ToUtc, string? Search, bool SearchContent, int Skip, int Take);

public sealed class DashboardCount
{
    public string EventId { get; set; } = "";
    public int? RuleId { get; set; }
    public string? RuleName { get; set; }
    public string Status { get; set; } = "";
    public int Expired { get; set; }
    public int Held { get; set; }
    public int Total { get; set; }
}

public sealed class DashboardMessage
{
    public long Id { get; set; }
    public string EventId { get; set; } = "";
    public string? RuleName { get; set; }
    public string EventReference { get; set; } = "";
    public string? DocumentNumber { get; set; }
    public string Status { get; set; } = "";
    public string? CancelReason { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class DashboardProblem
{
    public string Level { get; set; } = "";
    public string Stage { get; set; } = "";
    public int Total { get; set; }
    public DateTime LastAtUtc { get; set; }
}

public sealed class DashboardData
{
    public string CompanyCode { get; set; } = "";
    public int Days { get; set; }
    public bool SendingAvailable { get; set; }
    public List<DashboardCount> Counts { get; set; } = new();
    public List<DashboardMessage> Recent { get; set; } = new();
    public int RecentTotal { get; set; }
    public List<DashboardProblem> Problems { get; set; } = new();
}

public sealed record CleanupResult(int Expired, int BodiesRemoved, int LogsDeleted)
{
    public bool Any => Expired + BodiesRemoved + LogsDeleted > 0;
}

/// <summary>
/// The queue, the send ledger and the delivery log. Locking and the rate limit are enforced by the database, so they hold across
/// several processes (IIS runs the old and new one together during a recycle) and across restarts. All times are the server's UTC.
/// </summary>
public class QueueStore
{
    private readonly IPortalConnectionFactory _portal;
    private readonly string _p;

    public QueueStore(IPortalConnectionFactory portal, string tablePrefix = "dbo.")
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

    private Task<T> InTransactionAsync<T>(Func<DbConnection, DbTransaction, Task<T>> work, CancellationToken ct) => RunAsync(async db =>
    {
        await using var tx = await db.BeginTransactionAsync(ct);
        var result = await work(db, tx);
        await tx.CommitAsync(ct);
        return result;
    }, ct);

    private static string? Cut(string? text, int length) => text is null || text.Length <= length ? text : text[..length];

    public Task<DeliverySettings> GetSettingsAsync(string company, CancellationToken ct = default) => RunAsync(async db =>
        await db.QuerySingleOrDefaultAsync<DeliverySettings>(new CommandDefinition($@"
            SELECT EngineEnabled, HourlyLimit, MaxAttempts, RetryMinutes, BatchSize, MaxRecipientsPerRun, LogRetentionDays, PausedUntilUtc, PauseReason,
                   CONVERT(varchar(33), EngineActivatedAtUtc, 126) AS EngineEpoch,
                   CAST(CASE WHEN PausedUntilUtc > SYSUTCDATETIME() THEN 1 ELSE 0 END AS BIT) AS Paused
            FROM {_p}Setting WHERE CompanyCode = @company", new { company }, cancellationToken: ct)) ?? new DeliverySettings(), ct);

    public Task<bool> PauseAsync(string company, int minutes, string reason, CancellationToken ct = default) => RunAsync(async db =>
        await db.ExecuteAsync(new CommandDefinition(
            $"UPDATE {_p}Setting SET PausedUntilUtc = DATEADD(minute, @minutes, SYSUTCDATETIME()), PauseReason = @reason WHERE CompanyCode = @company",
            new { company, minutes, reason = Cut(RecipientResolver.MaskText(reason), 500) }, cancellationToken: ct)) > 0, ct);

    // ---- queueing -------------------------------------------------------------------------------

    /// <summary>
    /// The only way into the queue, and the engine switch is part of the statement itself: with the engine off, or switched since
    /// <paramref name="requiredEpoch"/>, or with an expiry already past, nothing is inserted. The unique key makes a second copy
    /// impossible, even when two callers try at the same moment. Without <see cref="QueueRecord.ExpiresAtUtc"/> it expires in 24 hours.
    /// </summary>
    public Task<(InsertOutcome Outcome, long Id, string? RecipientSetHash)> InsertAsync(QueueRecord q, string? requiredEpoch = null, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var args = new DynamicParameters(q);
            args.Add("RequiredEpoch", requiredEpoch);
            args.Add("ExpiryHours", NotificationDelivery.NormalExpiryHours);
            try
            {
                var id = await db.ExecuteScalarAsync<long?>(new CommandDefinition($@"
                    INSERT INTO {_p}Queue (CompanyCode, RuleId, EventId, EventReference, DocumentNumber, ToAddresses, CcAddresses, BccAddresses, Subject, BodyHtml, BodyText,
                        IdempotencyKey, SalespersonCode, ContextJson, RecipientDetailJson, RecipientSetHash, MessageId, ExpiresAtUtc, EngineActivatedAtUtc)
                    OUTPUT INSERTED.Id
                    SELECT @CompanyCode, @RuleId, @EventId, @EventReference, @DocumentNumber, @ToAddresses, @CcAddresses, @BccAddresses, @Subject, @BodyHtml, @BodyText,
                        @IdempotencyKey, @SalespersonCode, @ContextJson, @RecipientDetailJson, @RecipientSetHash, @MessageId,
                        ISNULL(@ExpiresAtUtc, DATEADD(hour, @ExpiryHours, SYSUTCDATETIME())), s.EngineActivatedAtUtc
                    FROM {_p}Setting s
                    WHERE s.CompanyCode = @CompanyCode AND s.EngineEnabled = 1 AND s.EngineActivatedAtUtc IS NOT NULL
                      AND (@RequiredEpoch IS NULL OR CONVERT(varchar(33), s.EngineActivatedAtUtc, 126) = @RequiredEpoch)
                      AND (@ExpiresAtUtc IS NULL OR @ExpiresAtUtc > SYSUTCDATETIME())", args, cancellationToken: ct));
                return id is { } inserted ? (InsertOutcome.Inserted, inserted, q.RecipientSetHash) : (InsertOutcome.Refused, 0L, (string?)null);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                var existing = await db.QuerySingleAsync<(long Id, string? Hash)>(new CommandDefinition(
                    $"SELECT Id, RecipientSetHash FROM {_p}Queue WHERE IdempotencyKey = @IdempotencyKey", new { q.IdempotencyKey }, cancellationToken: ct));
                return (InsertOutcome.Duplicate, existing.Id, existing.Hash);
            }
        }, ct);

    // ---- expiry ---------------------------------------------------------------------------------

    /// <summary>A message may be claimed or sent only while it is unexpired and the engine is in the period it was queued in.</summary>
    private string Sendable(string q) => $@"{q}.ExpiresAtUtc > SYSUTCDATETIME() AND EXISTS (
        SELECT 1 FROM {_p}Setting s WHERE s.CompanyCode = {q}.CompanyCode AND s.EngineEnabled = 1 AND s.EngineActivatedAtUtc = {q}.EngineActivatedAtUtc)";

    /// <summary>
    /// Cancels waiting messages that may never be sent: expired, or queued before the engine was last switched on. Runs whether or not
    /// anything is being sent. Each cancellation is audited and logged.
    /// </summary>
    public Task<int> ExpireAsync(string company, CancellationToken ct = default) => InTransactionAsync(async (db, tx) =>
    {
        var cancelled = (await db.QueryAsync<(long Id, int? RuleId, string Reason)>($@"
            UPDATE TOP (500) q SET Status = 'Cancelled', LockedBy = NULL, LockedUntilUtc = NULL, FinishedAtUtc = SYSUTCDATETIME(),
                CancelReason = CASE WHEN q.ExpiresAtUtc IS NULL OR q.ExpiresAtUtc <= SYSUTCDATETIME() THEN 'Expired' ELSE 'EngineRestarted' END,
                LastError = CASE WHEN q.ExpiresAtUtc IS NULL OR q.ExpiresAtUtc <= SYSUTCDATETIME() THEN 'Cancelled: it expired before it could be sent.'
                                 ELSE 'Cancelled: it was queued before the engine was last switched on.' END
            OUTPUT INSERTED.Id, INSERTED.RuleId, INSERTED.CancelReason
            FROM {_p}Queue q
            WHERE q.CompanyCode = @company AND q.Status IN ('Pending', 'RetryPending')
              AND (q.ExpiresAtUtc IS NULL OR q.ExpiresAtUtc <= SYSUTCDATETIME()
                   OR EXISTS (SELECT 1 FROM {_p}Setting s WHERE s.CompanyCode = q.CompanyCode AND s.EngineEnabled = 1
                              AND (q.EngineActivatedAtUtc IS NULL OR q.EngineActivatedAtUtc <> s.EngineActivatedAtUtc)))", new { company }, tx)).ToList();
        foreach (var row in cancelled)
        {
            var args = new { company, row.Id, row.RuleId, row.Reason, key = row.Id.ToString(CultureInfo.InvariantCulture) };
            await db.ExecuteAsync($"INSERT INTO {_p}Audit (CompanyCode, Username, Action, Entity, EntityId, Detail) VALUES (@company, 'system', @Reason, 'Queue', @key, NULL)", args, tx);
            await db.ExecuteAsync($@"INSERT INTO {_p}Log (CompanyCode, Level, Stage, RuleId, QueueId, Message) VALUES (@company, 'Warning', 'Expiry', @RuleId, @Id,
                CASE WHEN @Reason = 'Expired' THEN 'Cancelled: expired before it could be sent.' ELSE 'Cancelled: queued before the engine was last switched on.' END)", args, tx);
        }
        return cancelled.Count;
    }, ct);

    public Task<(List<QueueSummaryRecord> ByStatus, int ExpiredLast7Days, DateTime? OldestWaitingUtc)> SummaryAsync(string company, CancellationToken ct = default) => RunAsync(async db =>
    {
        var byStatus = (await db.QueryAsync<QueueSummaryRecord>(new CommandDefinition(
            $"SELECT Status, COUNT(*) AS Total FROM {_p}Queue WHERE CompanyCode = @company GROUP BY Status", new { company }, cancellationToken: ct))).ToList();
        var expired = await db.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {_p}Queue WHERE CompanyCode = @company AND CancelReason = 'Expired' AND FinishedAtUtc > DATEADD(day, -7, SYSUTCDATETIME())", new { company }, cancellationToken: ct));
        var oldest = await db.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
            $"SELECT MIN(CreatedAtUtc) FROM {_p}Queue WHERE CompanyCode = @company AND Status IN ('Pending', 'RetryPending')", new { company }, cancellationToken: ct));
        return (byStatus, expired, oldest);
    }, ct);

    // ---- dashboard ------------------------------------------------------------------------------

    /// <summary>Counts and recent messages of one company. No addresses, subjects or content: those need the history permission.</summary>
    public Task<DashboardData> DashboardAsync(string company, DateTime sinceUtc, string? eventId, string? search, int skip, int take, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var like = string.IsNullOrWhiteSpace(search) ? null : "%" + search.Trim().Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
            var args = new { company, sinceUtc, eventId = string.IsNullOrWhiteSpace(eventId) ? null : eventId, like, skip, take };
            var where = "q.CompanyCode = @company AND q.CreatedAtUtc >= @sinceUtc AND (@eventId IS NULL OR q.EventId = @eventId)";
            var matching = where + " AND (@like IS NULL OR q.EventReference LIKE @like OR q.DocumentNumber LIKE @like OR r.Name LIKE @like)";
            var from = $"FROM {_p}Queue q LEFT JOIN {_p}Rule r ON r.Id = q.RuleId";
            using var grid = await db.QueryMultipleAsync(new CommandDefinition($@"
                SELECT q.EventId, q.RuleId, r.Name AS RuleName, q.Status,
                       CASE WHEN q.CancelReason = 'Expired' THEN 1 ELSE 0 END AS Expired,
                       CASE WHEN q.Status IN ('Pending', 'RetryPending') AND q.LastError IS NOT NULL THEN 1 ELSE 0 END AS Held,
                       COUNT(*) AS Total
                {from} WHERE {where}
                GROUP BY q.EventId, q.RuleId, r.Name, q.Status, CASE WHEN q.CancelReason = 'Expired' THEN 1 ELSE 0 END,
                         CASE WHEN q.Status IN ('Pending', 'RetryPending') AND q.LastError IS NOT NULL THEN 1 ELSE 0 END;
                SELECT COUNT(*) {from} WHERE {matching};
                SELECT q.Id, q.EventId, r.Name AS RuleName, q.EventReference, q.DocumentNumber, q.Status, q.CancelReason, q.CreatedAtUtc
                {from} WHERE {matching} ORDER BY q.Id DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
                SELECT Level, Stage, COUNT(*) AS Total, MAX(AtUtc) AS LastAtUtc FROM {_p}Log
                WHERE CompanyCode = @company AND AtUtc >= @sinceUtc AND Level <> 'Info' GROUP BY Level, Stage ORDER BY MAX(AtUtc) DESC;",
                args, cancellationToken: ct));
            var counts = (await grid.ReadAsync<DashboardCount>()).ToList();
            var total = await grid.ReadSingleAsync<int>();
            var recent = (await grid.ReadAsync<DashboardMessage>()).ToList();
            var problems = (await grid.ReadAsync<DashboardProblem>()).ToList();
            foreach (var m in recent) m.CreatedAtUtc = DateTime.SpecifyKind(m.CreatedAtUtc, DateTimeKind.Utc);
            foreach (var p in problems) p.LastAtUtc = DateTime.SpecifyKind(p.LastAtUtc, DateTimeKind.Utc);
            return new DashboardData { Counts = counts, Recent = recent, RecentTotal = total, Problems = problems };
        }, ct);

    // ---- worker ---------------------------------------------------------------------------------

    /// <summary>One statement: READPAST makes two workers take different rows instead of waiting for, or sharing, one.</summary>
    public Task<QueueRecord?> ClaimAsync(string company, string worker, int leaseSeconds, CancellationToken ct = default) => RunAsync(db =>
        db.QuerySingleOrDefaultAsync<QueueRecord?>(new CommandDefinition($@"
            WITH next AS (
                SELECT TOP (1) q.* FROM {_p}Queue q WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE q.CompanyCode = @company AND q.Status IN ('Pending', 'RetryPending') AND q.ScheduledAtUtc <= SYSUTCDATETIME() AND {Sendable("q")}
                ORDER BY q.ScheduledAtUtc, q.Id)
            UPDATE next SET Status = 'Processing', LockedBy = @worker, LockedUntilUtc = DATEADD(second, @leaseSeconds, SYSUTCDATETIME()), SendStartedAtUtc = NULL
            OUTPUT INSERTED.*", new { company, worker, leaseSeconds }, cancellationToken: ct)), ct);

    /// <summary>
    /// Messages whose worker disappeared. Sending not started: back to the queue. Sending started: the outcome cannot be known, so the
    /// message is held for a person (LockedBy is kept so that a slow worker can still record what really happened).
    /// </summary>
    public Task<List<(long Id, string Status)>> RecoverExpiredAsync(string company, CancellationToken ct = default) => InTransactionAsync(async (db, tx) =>
    {
        var rows = (await db.QueryAsync<(long Id, string Status)>($@"
            UPDATE {_p}Queue SET
                Status = CASE WHEN SendStartedAtUtc IS NULL THEN 'RetryPending' ELSE 'CheckNeeded' END,
                LockedBy = CASE WHEN SendStartedAtUtc IS NULL THEN NULL ELSE LockedBy END,
                LockedUntilUtc = NULL,
                LastError = CASE WHEN SendStartedAtUtc IS NULL THEN 'Processing was interrupted before sending began.'
                                 ELSE 'Delivery outcome unknown: processing was interrupted after sending began. Check the mailbox before doing anything.' END
            OUTPUT INSERTED.Id, INSERTED.Status
            WHERE CompanyCode = @company AND Status = 'Processing' AND LockedUntilUtc < SYSUTCDATETIME()", new { company }, tx)).ToList();
        foreach (var held in rows.Where(r => r.Status == "CheckNeeded"))
            await db.ExecuteAsync($"UPDATE {_p}SendAttempt SET Outcome = 'Unknown', Detail = 'Interrupted.', FinishedAtUtc = SYSUTCDATETIME() WHERE QueueId = @Id AND Outcome IS NULL",
                new { held.Id }, tx);
        return rows;
    }, ct);

    /// <summary>How many emails may still be sent now, for this company and in total.</summary>
    public Task<int> RemainingThisHourAsync(string company, CancellationToken ct = default) => RunAsync(db => RemainingAsync(db, null, company), ct);

    // The mail leaves some time between start and finish, so an attempt counts until an hour after it finished: no 60 minutes can
    // then hold more than the limit. The first condition only lets the index on StartedAtUtc be used.
    private const string LastHour = @"StartedAtUtc > DATEADD(hour, -2, SYSUTCDATETIME())
        AND (StartedAtUtc > DATEADD(hour, -1, SYSUTCDATETIME()) OR FinishedAtUtc > DATEADD(hour, -1, SYSUTCDATETIME()))";

    private async Task<int> RemainingAsync(DbConnection db, DbTransaction? tx, string company)
    {
        var used = await db.QuerySingleAsync<(int All, int Own)>($@"
            SELECT COUNT(*), ISNULL(SUM(CASE WHEN CompanyCode = @company THEN 1 ELSE 0 END), 0)
            FROM {_p}SendAttempt WHERE {LastHour}", new { company }, tx);
        var limit = await db.ExecuteScalarAsync<int?>($"SELECT HourlyLimit FROM {_p}Setting WHERE CompanyCode = @company", new { company }, tx) ?? NotificationDelivery.MaxPerHour;
        return Math.Max(0, Math.Min(NotificationDelivery.MaxPerHour - used.All, Math.Min(limit, NotificationDelivery.MaxPerHour) - used.Own));
    }

    /// <summary>One lock for the whole ledger, held until commit: counting and adding cannot interleave between processes.</summary>
    private async Task LockLedgerAsync(DbConnection db, DbTransaction tx)
    {
        var got = await db.ExecuteScalarAsync<int>(
            "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000; SELECT @r;",
            new { resource = _p + "SendLedger" }, tx);
        if (got < 0) throw new TimeoutException("The send ledger is busy.");
    }

    private Task<int> WaitMinutesAsync(DbConnection db, DbTransaction? tx) => db.ExecuteScalarAsync<int>($@"
        SELECT ISNULL(DATEDIFF(minute, SYSUTCDATETIME(), DATEADD(hour, 1, MIN(ISNULL(FinishedAtUtc, StartedAtUtc)))), 0) + 1
        FROM {_p}SendAttempt WHERE {LastHour}", transaction: tx);

    /// <summary>
    /// The last step before the mail server is contacted, all or nothing: the worker still holds the message, the hourly limit allows it,
    /// the attempt is in the ledger and the message is marked as sending.
    /// </summary>
    public Task<Reservation> ReserveSendAsync(string company, long id, string worker, IReadOnlyList<string> to, IReadOnlyList<string> cc, IReadOnlyList<string> bcc,
        CancellationToken ct = default) => InTransactionAsync(async (db, tx) =>
    {
        await LockLedgerAsync(db, tx);
        var held = await db.ExecuteScalarAsync<int>($@"
            SELECT COUNT(*) FROM {_p}Queue WITH (UPDLOCK)
            WHERE Id = @id AND CompanyCode = @company AND Status = 'Processing' AND LockedBy = @worker AND LockedUntilUtc > SYSUTCDATETIME() AND SendStartedAtUtc IS NULL",
            new { id, company, worker }, tx);
        if (held == 0) return new Reservation(ReserveStatus.LeaseLost);
        // checked in the same transaction that marks it as sending: an expired message cannot slip through
        var allowed = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {_p}Queue q WHERE q.Id = @id AND {Sendable("q")}", new { id }, tx);
        if (allowed == 0) return new Reservation(ReserveStatus.NotAllowed);
        if (await RemainingAsync(db, tx, company) == 0) return new Reservation(ReserveStatus.LimitReached, WaitMinutes: await WaitMinutesAsync(db, tx));

        var attempt = await db.ExecuteScalarAsync<long>($@"
            INSERT INTO {_p}SendAttempt (CompanyCode, QueueId, WorkerId, ToAddresses, CcAddresses, BccAddresses)
            OUTPUT INSERTED.Id VALUES (@company, @id, @worker, @to, @cc, @bcc)",
            new { company, id, worker, to = NotificationDelivery.Join(to), cc = NotificationDelivery.Join(cc), bcc = NotificationDelivery.Join(bcc) }, tx);
        await db.ExecuteAsync($@"UPDATE {_p}Queue SET SendStartedAtUtc = SYSUTCDATETIME(), Attempts = Attempts + 1,
            LockedUntilUtc = DATEADD(second, @lease, SYSUTCDATETIME()) WHERE Id = @id", new { id, lease = NotificationDelivery.LeaseSeconds }, tx);
        return new Reservation(ReserveStatus.Reserved, attempt);
    }, ct);

    /// <summary>Counts a test message against the hourly limit. Null: the limit is used up.</summary>
    public Task<long?> ReserveTestAsync(string company, string user, CancellationToken ct = default) => InTransactionAsync<long?>(async (db, tx) =>
    {
        await LockLedgerAsync(db, tx);
        if (await RemainingAsync(db, tx, company) == 0) return null;
        return await db.ExecuteScalarAsync<long>($"INSERT INTO {_p}SendAttempt (CompanyCode, WorkerId) OUTPUT INSERTED.Id VALUES (@company, @worker)",
            new { company, worker = Cut("test: " + user, 100) }, tx);
    }, ct);

    public Task<bool> FinishAttemptAsync(long attemptId, string outcome, string? detail, CancellationToken ct = default) => RunAsync(async db =>
        await db.ExecuteAsync(new CommandDefinition(
            $"UPDATE {_p}SendAttempt SET Outcome = @outcome, Detail = @detail, FinishedAtUtc = SYSUTCDATETIME() WHERE Id = @attemptId",
            new { attemptId, outcome, detail = Cut(RecipientResolver.MaskText(detail), 500) }, cancellationToken: ct)) > 0, ct);

    /// <summary>
    /// Records what happened to a message this worker holds. Returns false if it no longer does (someone resolved it meanwhile).
    /// </summary>
    /// <param name="delayMinutes">When to try again; null for a final state.</param>
    /// <param name="refundAttempt">The failure was the account's, not the message's: it does not use up an attempt.</param>
    public Task<bool> CompleteAsync(long id, string worker, string status, string? error, int? delayMinutes = null, bool refundAttempt = false,
        CancellationToken ct = default, string? cancelReason = null) => RunAsync(async db =>
        await db.ExecuteAsync(new CommandDefinition($@"
            UPDATE {_p}Queue SET Status = @status, LastError = @error, LockedBy = NULL, LockedUntilUtc = NULL,
                SentAtUtc = CASE WHEN @status = 'Sent' THEN SYSUTCDATETIME() ELSE SentAtUtc END,
                FinishedAtUtc = CASE WHEN @status IN ('Sent', 'Failed', 'Cancelled') THEN SYSUTCDATETIME() ELSE NULL END,
                ScheduledAtUtc = CASE WHEN @delayMinutes IS NULL THEN ScheduledAtUtc ELSE DATEADD(minute, @delayMinutes, SYSUTCDATETIME()) END,
                SendStartedAtUtc = CASE WHEN @status IN ('Pending', 'RetryPending') THEN NULL ELSE SendStartedAtUtc END,
                Attempts = CASE WHEN @refundAttempt = 1 AND Attempts > 0 THEN Attempts - 1 ELSE Attempts END,
                CancelReason = @cancelReason
            WHERE Id = @id AND LockedBy = @worker AND Status IN ('Processing', 'CheckNeeded')",
            new { id, worker, status, error = Cut(error is null ? null : RecipientResolver.MaskText(error), 500), delayMinutes, refundAttempt, cancelReason }, cancellationToken: ct)) > 0, ct);

    // ---- screens --------------------------------------------------------------------------------

    private const string ListColumns = @"q.Id, q.CompanyCode, q.RuleId, r.Name AS RuleName, q.EventId, q.EventReference, q.DocumentNumber, q.ToAddresses, q.CcAddresses,
        q.BccAddresses, q.Subject, q.Status, q.Attempts, q.CreatedAtUtc, q.ScheduledAtUtc, q.SentAtUtc, q.LockedUntilUtc, q.LastError, q.SalespersonCode,
        q.SendStartedAtUtc, q.FinishedAtUtc, q.BodyPurgedAtUtc, q.ResolvedBy, q.ResolvedAtUtc, q.ResolutionNote, q.ExpiresAtUtc, q.CancelReason";

    public Task<(List<QueueRecord> Items, int Total)> ListAsync(string company, QueueFilter f, CancellationToken ct = default) => RunAsync(async db =>
    {
        var like = string.IsNullOrWhiteSpace(f.Search) ? null : "%" + f.Search.Trim().Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
        // subject and addresses are only searched for people who may see them: otherwise a search would reveal them
        var content = f.SearchContent ? " OR q.Subject LIKE @like OR q.ToAddresses LIKE @like OR q.CcAddresses LIKE @like OR q.BccAddresses LIKE @like" : "";
        var where = $@"FROM {_p}Queue q LEFT JOIN {_p}Rule r ON r.Id = q.RuleId
            WHERE q.CompanyCode = @company AND q.Status IN @Statuses AND (@RuleId IS NULL OR q.RuleId = @RuleId)
              AND (@FromUtc IS NULL OR q.CreatedAtUtc >= @FromUtc) AND (@ToUtc IS NULL OR q.CreatedAtUtc < @ToUtc)
              AND (@like IS NULL OR q.DocumentNumber LIKE @like OR q.EventReference LIKE @like OR q.EventId LIKE @like OR r.Name LIKE @like{content})";
        var args = new { company, f.Statuses, f.RuleId, f.FromUtc, f.ToUtc, like, f.Skip, f.Take };
        var total = await db.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COUNT(*) {where}", args, cancellationToken: ct));
        var items = (await db.QueryAsync<QueueRecord>(new CommandDefinition(
            $"SELECT {ListColumns} {where} ORDER BY q.Id DESC OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", args, cancellationToken: ct))).ToList();
        return (items, total);
    }, ct);

    /// <summary>The rules that have messages, for the filter.</summary>
    public Task<List<(int Id, string Name)>> RulesInQueueAsync(string company, CancellationToken ct = default) => RunAsync(async db =>
        (await db.QueryAsync<(int Id, string Name)>(new CommandDefinition(
            $"SELECT r.Id, r.Name FROM {_p}Rule r WHERE r.CompanyCode = @company AND EXISTS (SELECT 1 FROM {_p}Queue q WHERE q.RuleId = r.Id) ORDER BY r.Name",
            new { company }, cancellationToken: ct))).ToList(), ct);

    public Task<QueueRecord?> GetAsync(string company, long id, CancellationToken ct = default) => RunAsync(db =>
        db.QuerySingleOrDefaultAsync<QueueRecord?>(new CommandDefinition(
            $"SELECT {ListColumns}, q.BodyHtml, q.BodyText, q.RecipientDetailJson, q.MessageId FROM {_p}Queue q LEFT JOIN {_p}Rule r ON r.Id = q.RuleId WHERE q.Id = @id AND q.CompanyCode = @company",
            new { id, company }, cancellationToken: ct)), ct);

    public Task<List<AttemptRecord>> AttemptsAsync(string company, long queueId, CancellationToken ct = default) => RunAsync(async db =>
        (await db.QueryAsync<AttemptRecord>(new CommandDefinition(
            $"SELECT StartedAtUtc, FinishedAtUtc, Outcome, Detail, ToAddresses, CcAddresses, BccAddresses FROM {_p}SendAttempt WHERE CompanyCode = @company AND QueueId = @queueId ORDER BY Id",
            new { company, queueId }, cancellationToken: ct))).ToList(), ct);

    /// <summary>
    /// A manual change, allowed only from the listed states, in one transaction with its audit row and log line. The state check and the
    /// change are one statement, so two people (or a person and the worker) cannot both act on the same message.
    /// </summary>
    public Task<bool> ManualChangeAsync(string company, long id, string[] from, string to, bool needsBody, string user, string action, string? note,
        CancellationToken ct = default) => InTransactionAsync(async (db, tx) =>
    {
        var requeue = to == "Pending" ? " AND " + Sendable("q") : "";
        var changed = await db.ExecuteAsync($@"
            UPDATE q SET Status = @to,
                CancelReason = CASE WHEN @to = 'Cancelled' THEN 'Manual' ELSE NULL END, LockedBy = NULL, LockedUntilUtc = NULL,
                Attempts = CASE WHEN @to = 'Pending' THEN 0 ELSE Attempts END,
                ScheduledAtUtc = CASE WHEN @to = 'Pending' THEN SYSUTCDATETIME() ELSE ScheduledAtUtc END,
                SendStartedAtUtc = CASE WHEN @to = 'Pending' THEN NULL ELSE SendStartedAtUtc END,
                SentAtUtc = CASE WHEN @to = 'Sent' THEN ISNULL(SendStartedAtUtc, SYSUTCDATETIME()) ELSE SentAtUtc END,
                FinishedAtUtc = CASE WHEN @to IN ('Sent', 'Cancelled') THEN SYSUTCDATETIME() ELSE NULL END,
                ResolvedBy = @user, ResolvedAtUtc = SYSUTCDATETIME(), ResolutionNote = @note
            FROM {_p}Queue q
            WHERE q.Id = @id AND q.CompanyCode = @company AND q.Status IN @from AND (@needsBody = 0 OR q.BodyPurgedAtUtc IS NULL){requeue}",
            new { id, company, from, to, needsBody, user, note }, tx);
        if (changed == 0) return false;
        await db.ExecuteAsync($"INSERT INTO {_p}Audit (CompanyCode, Username, Action, Entity, EntityId, Detail) VALUES (@company, @user, @action, 'Queue', @key, @note)",
            new { company, user, action, key = id.ToString(CultureInfo.InvariantCulture), note }, tx);
        await db.ExecuteAsync($@"INSERT INTO {_p}Log (CompanyCode, Level, Stage, QueueId, RuleId, Message)
            SELECT @company, 'Info', 'Manual', Id, RuleId, @message FROM {_p}Queue WHERE Id = @id",
            new { company, id, message = Cut(RecipientResolver.MaskText($"{action} by {user}" + (note is null ? "" : $": {note}")), 1000) }, tx);
        return true;
    }, ct);

    // ---- log and retention ----------------------------------------------------------------------

    public Task<bool> AuditAsync(string company, string user, string action, string entity, string id, string? detail, CancellationToken ct = default) => RunAsync(async db =>
        await db.ExecuteAsync(new CommandDefinition(
            $"INSERT INTO {_p}Audit (CompanyCode, Username, Action, Entity, EntityId, Detail) VALUES (@company, @user, @action, @entity, @id, @detail)",
            new { company, user, action, entity, id, detail }, cancellationToken: ct)) > 0, ct);

    /// <summary>Every address in a message is masked here, whoever calls.</summary>
    public Task<bool> LogAsync(string company, string level, string stage, int? ruleId, long? queueId, string message, CancellationToken ct = default) => RunAsync(async db =>
        await db.ExecuteAsync(new CommandDefinition(
            $"INSERT INTO {_p}Log (CompanyCode, Level, Stage, RuleId, QueueId, Message) VALUES (@company, @level, @stage, @ruleId, @queueId, @message)",
            new { company, level, stage, ruleId, queueId, message = Cut(RecipientResolver.MaskText(message), 1000) }, cancellationToken: ct)) > 0, ct);

    /// <summary>
    /// Removes message bodies after 90 days and old log lines. Only notification rows of this company are touched. The queue record
    /// (who, what, when, outcome), the send ledger including test messages, and the audit table are never deleted. A message still
    /// waiting after 90 days is cancelled rather than sent late.
    /// </summary>
    public async Task<CleanupResult> CleanupAsync(string company, CancellationToken ct = default)
    {
        var settings = await GetSettingsAsync(company, ct);
        var result = await RunAsync(async db =>
        {
            async Task<int> InBatches(string sql, object args)
            {
                int total = 0, done;
                do { total += done = await db.ExecuteAsync(new CommandDefinition(sql, args, cancellationToken: ct)); } while (done > 0);
                return total;
            }

            var bodyArgs = new { company, days = NotificationDelivery.BodyRetentionDays };
            var expired = await InBatches($@"UPDATE TOP (1000) {_p}Queue SET Status = 'Cancelled', CancelReason = 'Expired', FinishedAtUtc = SYSUTCDATETIME(),
                    LastError = 'Cancelled: it was never sent and is older than the retention period.'
                WHERE CompanyCode = @company AND Status IN ('Pending', 'RetryPending') AND CreatedAtUtc < DATEADD(day, -@days, SYSUTCDATETIME())", bodyArgs);
            var bodies = await InBatches($@"UPDATE TOP (500) {_p}Queue SET BodyHtml = N'', BodyText = NULL, ContextJson = NULL, BodyPurgedAtUtc = SYSUTCDATETIME()
                WHERE CompanyCode = @company AND BodyPurgedAtUtc IS NULL AND Status IN ('Sent', 'Failed', 'Cancelled', 'CheckNeeded')
                  AND CreatedAtUtc < DATEADD(day, -@days, SYSUTCDATETIME())", bodyArgs);
            var logs = await InBatches($"DELETE TOP (2000) FROM {_p}Log WHERE CompanyCode = @company AND AtUtc < DATEADD(day, -@days, SYSUTCDATETIME())",
                new { company, days = settings.LogRetentionDays });
            return new CleanupResult(expired, bodies, logs);
        }, ct);

        if (result.Any)
        {
            var summary = $"Cancelled {result.Expired} expired message(s), removed {result.BodiesRemoved} message bodies and deleted {result.LogsDeleted} log line(s).";
            await AuditAsync(company, "system", "Cleanup", "Retention", company, summary, ct);
            await LogAsync(company, "Info", "Retention", null, null, summary, ct);
        }
        return result;
    }
}
