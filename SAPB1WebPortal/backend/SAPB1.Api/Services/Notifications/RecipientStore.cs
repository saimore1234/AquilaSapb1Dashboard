using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Notifications;

public sealed class SettingsRecord
{
    public bool EngineEnabled { get; set; }
    public bool AllowCustomerEmails { get; set; }
    public bool AllowSupplierEmails { get; set; }
    public bool AllowTypedExternal { get; set; }
    public bool AllowTestSend { get; set; }
    public string? ApprovedDomains { get; set; }
    public string? TestRecipients { get; set; }
    public string? AdministratorEmails { get; set; }
    public int HourlyLimit { get; set; } = NotificationDelivery.MaxPerHour;
}

public sealed class ManagerRecord
{
    public int SapSlpCode { get; set; }
    public string ManagerName { get; set; } = "";
    public string ManagerEmail { get; set; } = "";
    public string? ManagerUsername { get; set; }
    public bool IsActive { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class UserEmailRecord
{
    public string Username { get; set; } = "";
    public string Email { get; set; } = "";
}

public sealed class LogRecord
{
    public DateTime AtUtc { get; set; }
    public string Level { get; set; } = "";
    public string Stage { get; set; } = "";
    public int? RuleId { get; set; }
    public long? QueueId { get; set; }
    public string Message { get; set; } = "";
}

public sealed record LogFilter(int? RuleId = null, string? Stage = null, string? Level = null, long? QueueId = null,
    DateTime? FromUtc = null, DateTime? ToUtc = null, string? Search = null, int Skip = 0, int Take = 200);

/// <summary>Settings, manager mapping, user addresses and the notification log, always for one company.</summary>
public class RecipientStore
{
    private readonly IPortalConnectionFactory _portal;
    private readonly string _p;

    public RecipientStore(IPortalConnectionFactory portal, string tablePrefix = "dbo.")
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
        // 208 = missing table (011 not run), 207 = missing column (012 or 013 not run)
        catch (SqlException ex) when (ex.Number is 208 or 207) { throw new NotificationSchemaMissingException(ex); }
    }

    private Task<T> InTransactionAsync<T>(Func<DbConnection, DbTransaction, Task<T>> work, CancellationToken ct) => RunAsync(async db =>
    {
        await using var tx = await db.BeginTransactionAsync(ct);
        var result = await work(db, tx);
        await tx.CommitAsync(ct);
        return result;
    }, ct);

    private Task WriteAuditAsync(DbConnection db, DbTransaction tx, string company, string user, string action, string entity, string id, string? detail) =>
        db.ExecuteAsync($"INSERT INTO {_p}Audit (CompanyCode, Username, Action, Entity, EntityId, Detail) VALUES (@company, @user, @action, @entity, @id, @detail)",
            new { company, user, action, entity, id = id.Length > 40 ? id[..40] : id, detail }, tx);

    // ---- settings: a company without a row has every switch off ----------------------------------

    public Task<SettingsRecord> GetSettingsAsync(string company, CancellationToken ct = default) => RunAsync(async db =>
        await db.QuerySingleOrDefaultAsync<SettingsRecord>(new CommandDefinition(
            $"SELECT EngineEnabled, AllowCustomerEmails, AllowSupplierEmails, AllowTypedExternal, AllowTestSend, ApprovedDomains, TestRecipients, AdministratorEmails, HourlyLimit FROM {_p}Setting WHERE CompanyCode = @company",
            new { company }, cancellationToken: ct)) ?? new SettingsRecord(), ct);

    /// <summary>The engine switch is not written here: nothing in this version may turn production sending on.</summary>
    public Task<bool> SaveSettingsAsync(string company, SettingsRecord s, string user, string auditDetail, CancellationToken ct = default) => InTransactionAsync(async (db, tx) =>
    {
        var args = new { company, s.AllowCustomerEmails, s.AllowSupplierEmails, s.AllowTypedExternal, s.AllowTestSend, s.ApprovedDomains, s.TestRecipients, s.AdministratorEmails, s.HourlyLimit, user };
        await db.ExecuteAsync($@"
            UPDATE {_p}Setting WITH (UPDLOCK, SERIALIZABLE) SET AllowCustomerEmails = @AllowCustomerEmails, AllowSupplierEmails = @AllowSupplierEmails, AllowTypedExternal = @AllowTypedExternal,
                AllowTestSend = @AllowTestSend, ApprovedDomains = @ApprovedDomains, TestRecipients = @TestRecipients, AdministratorEmails = @AdministratorEmails, HourlyLimit = @HourlyLimit, UpdatedBy = @user, UpdatedAtUtc = SYSUTCDATETIME()
            WHERE CompanyCode = @company;
            IF @@ROWCOUNT = 0
                INSERT INTO {_p}Setting (CompanyCode, AllowCustomerEmails, AllowSupplierEmails, AllowTypedExternal, AllowTestSend, ApprovedDomains, TestRecipients, AdministratorEmails, HourlyLimit, UpdatedBy)
                VALUES (@company, @AllowCustomerEmails, @AllowSupplierEmails, @AllowTypedExternal, @AllowTestSend, @ApprovedDomains, @TestRecipients, @AdministratorEmails, @HourlyLimit, @user)", args, tx);
        await WriteAuditAsync(db, tx, company, user, "Update", "Settings", company, auditDetail);
        return true;
    }, ct);

    // ---- manager mapping ------------------------------------------------------------------------

    public Task<List<ManagerRecord>> GetManagersAsync(string company, CancellationToken ct = default) => RunAsync(async db =>
        (await db.QueryAsync<ManagerRecord>(new CommandDefinition(
            $"SELECT SapSlpCode, ManagerName, ManagerEmail, ManagerUsername, IsActive, UpdatedBy, UpdatedAtUtc FROM {_p}Manager WHERE CompanyCode = @company ORDER BY SapSlpCode",
            new { company }, cancellationToken: ct))).ToList(), ct);

    /// <summary>One manager per salesperson (primary key). All rows are saved, or none.</summary>
    public Task<bool> SaveManagersAsync(string company, IReadOnlyList<ManagerRecord> rows, string user, CancellationToken ct = default) => InTransactionAsync(async (db, tx) =>
    {
        foreach (var m in rows)
        {
            var existed = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {_p}Manager WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND SapSlpCode = @SapSlpCode", new { company, m.SapSlpCode }, tx) > 0;
            var args = new { company, m.SapSlpCode, m.ManagerName, m.ManagerEmail, m.ManagerUsername, m.IsActive, user };
            await db.ExecuteAsync(existed
                ? $"UPDATE {_p}Manager SET ManagerName = @ManagerName, ManagerEmail = @ManagerEmail, ManagerUsername = @ManagerUsername, IsActive = @IsActive, UpdatedBy = @user, UpdatedAtUtc = SYSUTCDATETIME() WHERE CompanyCode = @company AND SapSlpCode = @SapSlpCode"
                : $"INSERT INTO {_p}Manager (CompanyCode, SapSlpCode, ManagerName, ManagerEmail, ManagerUsername, IsActive, UpdatedBy) VALUES (@company, @SapSlpCode, @ManagerName, @ManagerEmail, @ManagerUsername, @IsActive, @user)", args, tx);
            await WriteAuditAsync(db, tx, company, user, !existed ? "Create" : m.IsActive ? "Update" : "Deactivate", "Manager", m.SapSlpCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                System.Text.Json.JsonSerializer.Serialize(new { m.ManagerName, m.ManagerEmail, m.ManagerUsername, m.IsActive }));
        }
        return true;
    }, ct);

    // ---- user addresses -------------------------------------------------------------------------

    public Task<List<UserEmailRecord>> GetUserEmailsAsync(string company, CancellationToken ct = default) => RunAsync(async db =>
        (await db.QueryAsync<UserEmailRecord>(new CommandDefinition($"SELECT Username, Email FROM {_p}UserEmail WHERE CompanyCode = @company ORDER BY Username", new { company }, cancellationToken: ct))).ToList(), ct);

    /// <summary>An empty address removes the user's entry.</summary>
    public Task<bool> SaveUserEmailsAsync(string company, IReadOnlyList<UserEmailRecord> rows, string user, CancellationToken ct = default) => InTransactionAsync(async (db, tx) =>
    {
        foreach (var r in rows)
        {
            await db.ExecuteAsync($"DELETE FROM {_p}UserEmail WHERE CompanyCode = @company AND Username = @Username", new { company, r.Username }, tx);
            if (r.Email.Length > 0)
                await db.ExecuteAsync($"INSERT INTO {_p}UserEmail (CompanyCode, Username, Email, UpdatedBy) VALUES (@company, @Username, @Email, @user)", new { company, r.Username, r.Email, user }, tx);
            await WriteAuditAsync(db, tx, company, user, r.Email.Length > 0 ? "Update" : "Delete", "UserEmail", r.Username, r.Email);
        }
        return true;
    }, ct);

    public Task<List<NotificationAuditDto>> GetAuditAsync(string company, string entity, string? id, CancellationToken ct = default) => RunAsync(async db =>
        (await db.QueryAsync<NotificationAuditDto>(new CommandDefinition(
            $"SELECT TOP 200 AtUtc, Username, Action, Detail, EntityId FROM {_p}Audit WHERE CompanyCode = @company AND Entity = @entity AND (@id IS NULL OR EntityId = @id) ORDER BY Id DESC",
            new { company, entity, id }, cancellationToken: ct))).ToList(), ct);

    // ---- log ------------------------------------------------------------------------------------

    public Task<bool> LogAsync(string company, string stage, int? ruleId, IEnumerable<(string Level, string Message)> entries, CancellationToken ct = default) => InTransactionAsync(async (db, tx) =>
    {
        foreach (var (level, message) in entries.Take(200))
            await db.ExecuteAsync($"INSERT INTO {_p}Log (CompanyCode, Level, Stage, RuleId, Message) VALUES (@company, @level, @stage, @ruleId, @message)",
                new { company, level, stage, ruleId, message = message.Length > 1000 ? message[..1000] : message }, tx);
        return true;
    }, ct);

    public Task<List<LogRecord>> GetLogsAsync(string company, LogFilter f, CancellationToken ct = default) => RunAsync(async db =>
    {
        var like = string.IsNullOrWhiteSpace(f.Search) ? null : "%" + f.Search.Trim().Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
        return (await db.QueryAsync<LogRecord>(new CommandDefinition($@"
            SELECT AtUtc, Level, Stage, RuleId, QueueId, Message FROM {_p}Log
            WHERE CompanyCode = @company AND (@RuleId IS NULL OR RuleId = @RuleId) AND (@Stage IS NULL OR Stage = @Stage)
              AND (@Level IS NULL OR Level = @Level) AND (@QueueId IS NULL OR QueueId = @QueueId)
              AND (@FromUtc IS NULL OR AtUtc >= @FromUtc) AND (@ToUtc IS NULL OR AtUtc < @ToUtc) AND (@like IS NULL OR Message LIKE @like)
            ORDER BY Id DESC OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY",
            new
            {
                company, f.RuleId, Stage = string.IsNullOrWhiteSpace(f.Stage) ? null : f.Stage, Level = string.IsNullOrWhiteSpace(f.Level) ? null : f.Level,
                f.QueueId, f.FromUtc, f.ToUtc, like, Skip = Math.Max(0, f.Skip), Take = Math.Clamp(f.Take, 1, 200)
            }, cancellationToken: ct))).ToList();
    }, ct);
}
