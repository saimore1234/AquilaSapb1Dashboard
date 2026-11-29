using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Notifications;

/// <summary>Raised when db/011 has not been run yet.</summary>
public class NotificationSchemaMissingException : Exception
{
    public NotificationSchemaMissingException(Exception inner)
        : base("Notification tables are not set up yet. Run backend/SAPB1.Api/db/011_Notifications.sql, then 012 to 014, in SSMS against the portal database.", inner) { }
}

/// <summary>Someone else changed the record since it was read, or the name is taken.</summary>
public class NotificationConflictException : Exception
{
    public NotificationConflictException(string message) : base(message) { }
}

public sealed class RuleRecord
{
    public int Id { get; set; }
    public string CompanyCode { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Category { get; set; } = "";
    public string EventId { get; set; } = "";
    public string TriggerType { get; set; } = "";
    public string Priority { get; set; } = "Normal";
    public string Status { get; set; } = "Draft";
    public string? ConditionsJson { get; set; }
    public int? TemplateId { get; set; }
    public string Owner { get; set; } = "";
    public string? LastError { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAtUtc { get; set; }
    public List<RecipientRecord> Recipients { get; set; } = new();
    public ScheduleRecord? Schedule { get; set; }
}

public sealed class RecipientRecord
{
    public string Kind { get; set; } = "";
    public string RecipientType { get; set; } = "";
    public string? Value { get; set; }
    public string? ConditionsJson { get; set; }
}

public sealed class ScheduleRecord
{
    public string Frequency { get; set; } = "";
    public TimeSpan? TimeOfDay { get; set; }
    public string? DaysOfWeek { get; set; }
    public int? DayOfMonth { get; set; }
    public int? IntervalMinutes { get; set; }
    public string TimeZoneId { get; set; } = "";
    public DateTime StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public DateTime? NextRunAtUtc { get; set; }
}

public sealed class TemplateRecord
{
    public int Id { get; set; }
    public string CompanyCode { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public string EventId { get; set; } = "";
    public string Subject { get; set; } = "";
    public string BodyHtml { get; set; } = "";
    public string? BodyText { get; set; }
    public bool IsEnabled { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAtUtc { get; set; }
    public int UsedByRules { get; set; }
    public int UsedByActiveRules { get; set; }
}

/// <summary>Portal-database storage. Every query is limited to one company; every change writes its audit row in the same transaction.</summary>
public class NotificationStore
{
    private readonly IPortalConnectionFactory _portal;
    private readonly string _p;

    /// <param name="portal">Portal database connections.</param>
    /// <param name="tablePrefix">"dbo." in the application; the tests point it at temporary tables.</param>
    public NotificationStore(IPortalConnectionFactory portal, string tablePrefix = "dbo.")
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
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { throw new NotificationConflictException("That name is already used."); }
    }

    private Task<T> InTransactionAsync<T>(Func<DbConnection, DbTransaction, Task<T>> work, CancellationToken ct) => RunAsync(async db =>
    {
        await using var tx = await db.BeginTransactionAsync(ct);
        var result = await work(db, tx);
        await tx.CommitAsync(ct);
        return result;
    }, ct);

    private Task AuditAsync(DbConnection db, DbTransaction tx, string company, string user, string action, string entity, int id, string? detail) =>
        db.ExecuteAsync($"INSERT INTO {_p}Audit (CompanyCode, Username, Action, Entity, EntityId, Detail) VALUES (@company, @user, @action, @entity, @key, @detail)",
            new { company, user, action, entity, key = id.ToString(System.Globalization.CultureInfo.InvariantCulture), detail }, tx);

    private const string RuleColumns = "Id, CompanyCode, Name, Description, Category, EventId, TriggerType, Priority, Status, ConditionsJson, TemplateId, Owner, LastError, CreatedBy, CreatedAtUtc, UpdatedBy, UpdatedAtUtc";

    // ---- rules ----------------------------------------------------------------------------------

    public Task<(List<RuleRecord> Items, int Total)> ListRulesAsync(string company, string? status, string? eventId, string? search, int skip, int take, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var like = string.IsNullOrWhiteSpace(search) ? null : "%" + search.Trim().Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
            var where = $"FROM {_p}Rule WHERE CompanyCode = @company AND IsDeleted = 0 AND (@status IS NULL OR Status = @status) AND (@eventId IS NULL OR EventId = @eventId) AND (@like IS NULL OR Name LIKE @like)";
            var args = new { company, status = Blank(status), eventId = Blank(eventId), like, skip, take };
            var total = await db.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COUNT(*) {where}", args, cancellationToken: ct));
            var items = (await db.QueryAsync<RuleRecord>(new CommandDefinition($"SELECT {RuleColumns} {where} ORDER BY Name, Id OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY", args, cancellationToken: ct))).ToList();
            return (items, total);
        }, ct);

    public Task<RuleRecord?> GetRuleAsync(string company, int id, CancellationToken ct = default) => RunAsync(async db =>
    {
        var rule = await db.QuerySingleOrDefaultAsync<RuleRecord>(new CommandDefinition(
            $"SELECT {RuleColumns} FROM {_p}Rule WHERE Id = @id AND CompanyCode = @company AND IsDeleted = 0", new { id, company }, cancellationToken: ct));
        if (rule is null) return null;
        rule.Recipients = (await db.QueryAsync<RecipientRecord>(new CommandDefinition(
            $"SELECT Kind, RecipientType, Value, ConditionsJson FROM {_p}RuleRecipient WHERE RuleId = @id ORDER BY Id", new { id }, cancellationToken: ct))).ToList();
        rule.Schedule = await db.QuerySingleOrDefaultAsync<ScheduleRecord>(new CommandDefinition(
            $"SELECT Frequency, TimeOfDay, DaysOfWeek, DayOfMonth, IntervalMinutes, TimeZoneId, StartDate, EndDate, NextRunAtUtc FROM {_p}Schedule WHERE RuleId = @id", new { id }, cancellationToken: ct));
        return rule;
    }, ct);

    /// <summary>Inserts (rule.Id = 0) or replaces a rule with its recipients and schedule. A changed rule always goes back to Draft.</summary>
    public Task<int> SaveRuleAsync(RuleRecord rule, long? expectedVersion, string user, string auditDetail, CancellationToken ct = default) => InTransactionAsync(async (db, tx) =>
    {
        var clash = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {_p}Rule WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @CompanyCode AND IsDeleted = 0 AND Name = @Name AND Id <> @Id",
            new { rule.CompanyCode, rule.Name, rule.Id }, tx);
        if (clash > 0) throw new NotificationConflictException("A rule with that name already exists.");

        var isNew = rule.Id == 0;
        var args = new { rule.Id, rule.CompanyCode, rule.Name, rule.Description, rule.Category, rule.EventId, rule.TriggerType, rule.Priority, rule.ConditionsJson, rule.TemplateId, User = user };
        if (isNew)
        {
            rule.Id = await db.ExecuteScalarAsync<int>($@"
                INSERT INTO {_p}Rule (CompanyCode, Name, Description, Category, EventId, TriggerType, Priority, Status, ConditionsJson, TemplateId, Owner, CreatedBy, UpdatedBy)
                OUTPUT INSERTED.Id VALUES (@CompanyCode, @Name, @Description, @Category, @EventId, @TriggerType, @Priority, 'Draft', @ConditionsJson, @TemplateId, @User, @User, @User)", args, tx);
        }
        else
        {
            await CheckVersionAsync(db, tx, $"{_p}Rule", rule.CompanyCode, rule.Id, expectedVersion, " AND IsDeleted = 0");
            await db.ExecuteAsync($@"
                UPDATE {_p}Rule SET Name = @Name, Description = @Description, Category = @Category, EventId = @EventId, TriggerType = @TriggerType, Priority = @Priority,
                    Status = 'Draft', ConditionsJson = @ConditionsJson, TemplateId = @TemplateId, LastError = NULL, UpdatedBy = @User, UpdatedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id AND CompanyCode = @CompanyCode", args, tx);
            await db.ExecuteAsync($"DELETE FROM {_p}RuleRecipient WHERE RuleId = @Id; DELETE FROM {_p}Schedule WHERE RuleId = @Id", new { rule.Id }, tx);
        }

        foreach (var r in rule.Recipients)
            await db.ExecuteAsync($"INSERT INTO {_p}RuleRecipient (RuleId, Kind, RecipientType, Value, ConditionsJson) VALUES (@Id, @Kind, @RecipientType, @Value, @ConditionsJson)",
                new { rule.Id, r.Kind, r.RecipientType, r.Value, r.ConditionsJson }, tx);
        if (rule.Schedule is { } s)
            await db.ExecuteAsync($@"INSERT INTO {_p}Schedule (RuleId, Frequency, TimeOfDay, DaysOfWeek, DayOfMonth, IntervalMinutes, TimeZoneId, StartDate, EndDate)
                VALUES (@Id, @Frequency, @TimeOfDay, @DaysOfWeek, @DayOfMonth, @IntervalMinutes, @TimeZoneId, @StartDate, @EndDate)",
                new { rule.Id, s.Frequency, s.TimeOfDay, s.DaysOfWeek, s.DayOfMonth, s.IntervalMinutes, s.TimeZoneId, s.StartDate, s.EndDate }, tx);

        await AuditAsync(db, tx, rule.CompanyCode, user, isNew ? "Create" : "Update", "Rule", rule.Id, auditDetail);
        return rule.Id;
    }, ct);

    public Task<bool> SetRuleStatusAsync(string company, int id, string status, DateTime? nextRunUtc, long expectedVersion, string user, string action, CancellationToken ct = default) =>
        InTransactionAsync(async (db, tx) =>
        {
            await CheckVersionAsync(db, tx, $"{_p}Rule", company, id, expectedVersion, " AND IsDeleted = 0");
            await db.ExecuteAsync($"UPDATE {_p}Rule SET Status = @status, LastError = NULL, UpdatedBy = @user, UpdatedAtUtc = SYSUTCDATETIME() WHERE Id = @id AND CompanyCode = @company",
                new { status, user, id, company }, tx);
            await db.ExecuteAsync($"UPDATE {_p}Schedule SET NextRunAtUtc = @nextRunUtc WHERE RuleId = @id", new { nextRunUtc, id }, tx);
            await AuditAsync(db, tx, company, user, action, "Rule", id, null);
            return true;
        }, ct);

    /// <summary>Hides the rule and stops its pending messages; history keeps pointing at it.</summary>
    public Task<bool> DeleteRuleAsync(string company, int id, long expectedVersion, string user, CancellationToken ct = default) => InTransactionAsync(async (db, tx) =>
    {
        await CheckVersionAsync(db, tx, $"{_p}Rule", company, id, expectedVersion, " AND IsDeleted = 0");
        await db.ExecuteAsync($"UPDATE {_p}Rule SET IsDeleted = 1, Status = 'Disabled', UpdatedBy = @user, UpdatedAtUtc = SYSUTCDATETIME() WHERE Id = @id AND CompanyCode = @company", new { user, id, company }, tx);
        var cancelled = (await db.QueryAsync<long>($@"UPDATE {_p}Queue SET Status = 'Cancelled', CancelReason = 'RuleDeleted', FinishedAtUtc = SYSUTCDATETIME(),
                LastError = 'Cancelled: the rule was deleted.', LockedBy = NULL, LockedUntilUtc = NULL
            OUTPUT INSERTED.Id WHERE RuleId = @id AND CompanyCode = @company AND Status IN ('Pending', 'RetryPending')", new { id, company }, tx)).ToList();
        foreach (var message in cancelled)
            await db.ExecuteAsync($"INSERT INTO {_p}Audit (CompanyCode, Username, Action, Entity, EntityId) VALUES (@company, @user, 'RuleDeleted', 'Queue', @key)",
                new { company, user, key = message.ToString(System.Globalization.CultureInfo.InvariantCulture) }, tx);
        await AuditAsync(db, tx, company, user, "Delete", "Rule", id, null);
        return true;
    }, ct);

    // ---- templates ------------------------------------------------------------------------------

    private string TemplateSelect => $@"SELECT t.Id, t.CompanyCode, t.Name, t.Category, t.EventId, t.Subject, t.BodyHtml, t.BodyText, t.IsEnabled, t.UpdatedBy, t.UpdatedAtUtc,
        (SELECT COUNT(*) FROM {_p}Rule r WHERE r.TemplateId = t.Id AND r.IsDeleted = 0) AS UsedByRules,
        (SELECT COUNT(*) FROM {_p}Rule r WHERE r.TemplateId = t.Id AND r.IsDeleted = 0 AND r.Status = 'Active') AS UsedByActiveRules
        FROM {_p}Template t WHERE t.CompanyCode = @company";

    public Task<List<TemplateRecord>> ListTemplatesAsync(string company, string? eventId, CancellationToken ct = default) => RunAsync(async db =>
        (await db.QueryAsync<TemplateRecord>(new CommandDefinition($"{TemplateSelect} AND (@eventId IS NULL OR t.EventId = @eventId) ORDER BY t.Name",
            new { company, eventId = Blank(eventId) }, cancellationToken: ct))).ToList(), ct);

    public Task<TemplateRecord?> GetTemplateAsync(string company, int id, CancellationToken ct = default) => RunAsync(db =>
        db.QuerySingleOrDefaultAsync<TemplateRecord?>(new CommandDefinition($"{TemplateSelect} AND t.Id = @id", new { company, id }, cancellationToken: ct)), ct);

    public Task<int> SaveTemplateAsync(TemplateRecord t, long? expectedVersion, string user, string auditDetail, CancellationToken ct = default) => InTransactionAsync(async (db, tx) =>
    {
        var isNew = t.Id == 0;
        var args = new { t.Id, t.CompanyCode, t.Name, t.Category, t.EventId, t.Subject, t.BodyHtml, t.BodyText, t.IsEnabled, User = user };
        if (isNew)
        {
            t.Id = await db.ExecuteScalarAsync<int>($@"INSERT INTO {_p}Template (CompanyCode, Name, Category, EventId, Subject, BodyHtml, BodyText, IsEnabled, CreatedBy, UpdatedBy)
                OUTPUT INSERTED.Id VALUES (@CompanyCode, @Name, @Category, @EventId, @Subject, @BodyHtml, @BodyText, @IsEnabled, @User, @User)", args, tx);
        }
        else
        {
            await CheckVersionAsync(db, tx, $"{_p}Template", t.CompanyCode, t.Id, expectedVersion, "");
            await db.ExecuteAsync($@"UPDATE {_p}Template SET Name = @Name, Category = @Category, EventId = @EventId, Subject = @Subject, BodyHtml = @BodyHtml, BodyText = @BodyText,
                IsEnabled = @IsEnabled, UpdatedBy = @User, UpdatedAtUtc = SYSUTCDATETIME() WHERE Id = @Id AND CompanyCode = @CompanyCode", args, tx);
        }
        await AuditAsync(db, tx, t.CompanyCode, user, isNew ? "Create" : "Update", "Template", t.Id, auditDetail);
        return t.Id;
    }, ct);

    public Task<List<NotificationAuditDto>> AuditAsync(string company, string entity, int id, CancellationToken ct = default) => RunAsync(async db =>
        (await db.QueryAsync<NotificationAuditDto>(new CommandDefinition(
            $"SELECT TOP 200 AtUtc, Username, Action, Detail FROM {_p}Audit WHERE CompanyCode = @company AND Entity = @entity AND EntityId = @key ORDER BY Id DESC",
            new { company, entity, key = id.ToString(System.Globalization.CultureInfo.InvariantCulture) }, cancellationToken: ct))).ToList(), ct);

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static async Task CheckVersionAsync(DbConnection db, DbTransaction tx, string table, string company, int id, long? expected, string extra)
    {
        var current = await db.ExecuteScalarAsync<DateTime?>($"SELECT UpdatedAtUtc FROM {table} WITH (UPDLOCK) WHERE Id = @id AND CompanyCode = @company{extra}", new { id, company }, tx);
        if (current is null) throw new KeyNotFoundException("It no longer exists.");
        if (expected != current.Value.Ticks) throw new NotificationConflictException("Someone else changed it since you opened it. Reload and try again.");
    }
}
