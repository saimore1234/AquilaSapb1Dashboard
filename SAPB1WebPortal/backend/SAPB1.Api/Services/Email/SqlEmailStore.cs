using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Email;

/// <summary>Raised when db/010 has not been run yet; the controller turns it into a clear message.</summary>
public class EmailSchemaMissingException : Exception
{
    public EmailSchemaMissingException(Exception inner)
        : base("Email tables are not set up yet. Run backend/SAPB1.Api/db/010_EmailConfiguration.sql in SSMS against the portal database.", inner) { }
}

public class SqlEmailStore : IEmailStore
{
    private readonly IPortalConnectionFactory _portal;
    private readonly string _config;
    private readonly string _map;

    /// <param name="portal">Portal database connections.</param>
    /// <param name="tablePrefix">"dbo." in the application; the tests point it at temporary tables.</param>
    public SqlEmailStore(IPortalConnectionFactory portal, string tablePrefix = "dbo.")
    {
        _portal = portal;
        _config = tablePrefix + "EmailConfiguration";
        _map = tablePrefix + "SalespersonEmailMapping";
    }

    private async Task<T> RunAsync<T>(Func<DbConnection, Task<T>> work, CancellationToken ct)
    {
        using var db = (DbConnection)_portal.CreateConnection();
        try
        {
            await db.OpenAsync(ct);
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number == 208) { throw new EmailSchemaMissingException(ex); }
    }

    public Task<EmailConfigurationRecord?> GetAsync(string companyCode, CancellationToken ct = default) =>
        RunAsync(db => db.QuerySingleOrDefaultAsync<EmailConfigurationRecord?>(new CommandDefinition($@"
            SELECT CompanyCode, SmtpHost, SmtpPort, Encryption, UseAuthentication, Username, PasswordProtected, SenderEmail, SenderName,
                   DefaultCc, DefaultBcc, IsEnabled, LastSuccessAtUtc, LastFailureAtUtc, LastError
            FROM {_config} WHERE CompanyCode = @companyCode", new { companyCode }, cancellationToken: ct)), ct);

    public Task SaveAsync(EmailConfigurationRecord r, string user, CancellationToken ct = default) =>
        RunAsync(db => db.ExecuteAsync(new CommandDefinition($@"
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            UPDATE {_config} WITH (UPDLOCK, SERIALIZABLE) SET
                SmtpHost = @SmtpHost, SmtpPort = @SmtpPort, Encryption = @Encryption, UseAuthentication = @UseAuthentication, Username = @Username,
                PasswordProtected = @PasswordProtected, SenderEmail = @SenderEmail, SenderName = @SenderName, DefaultCc = @DefaultCc,
                DefaultBcc = @DefaultBcc, IsEnabled = @IsEnabled, LastSuccessAtUtc = @LastSuccessAtUtc, LastFailureAtUtc = @LastFailureAtUtc,
                LastError = @LastError, UpdatedBy = @User, UpdatedAtUtc = SYSUTCDATETIME()
            WHERE CompanyCode = @CompanyCode;
            IF @@ROWCOUNT = 0
                INSERT INTO {_config} (CompanyCode, SmtpHost, SmtpPort, Encryption, UseAuthentication, Username, PasswordProtected, SenderEmail,
                    SenderName, DefaultCc, DefaultBcc, IsEnabled, LastSuccessAtUtc, LastFailureAtUtc, LastError, CreatedBy, UpdatedBy)
                VALUES (@CompanyCode, @SmtpHost, @SmtpPort, @Encryption, @UseAuthentication, @Username, @PasswordProtected, @SenderEmail,
                    @SenderName, @DefaultCc, @DefaultBcc, @IsEnabled, @LastSuccessAtUtc, @LastFailureAtUtc, @LastError, @User, @User);
            COMMIT TRANSACTION;",
            new
            {
                r.CompanyCode, r.SmtpHost, r.SmtpPort, r.Encryption, r.UseAuthentication, r.Username, r.PasswordProtected, r.SenderEmail,
                r.SenderName, r.DefaultCc, r.DefaultBcc, r.IsEnabled, r.LastSuccessAtUtc, r.LastFailureAtUtc, r.LastError, User = user
            }, cancellationToken: ct)), ct);

    public Task RecordTestAsync(string companyCode, bool success, string? error, CancellationToken ct = default) =>
        RunAsync(db => db.ExecuteAsync(new CommandDefinition($@"
            UPDATE {_config} SET
                LastSuccessAtUtc = CASE WHEN @success = 1 THEN SYSUTCDATETIME() ELSE LastSuccessAtUtc END,
                LastFailureAtUtc = CASE WHEN @success = 0 THEN SYSUTCDATETIME() ELSE LastFailureAtUtc END,
                LastError = CASE WHEN @success = 0 THEN @error ELSE LastError END
            WHERE CompanyCode = @companyCode", new { companyCode, success, error }, cancellationToken: ct)), ct);

    public Task<List<SalespersonEmailRecord>> GetMappingsAsync(string companyCode, CancellationToken ct = default) =>
        RunAsync(async db => (await db.QueryAsync<SalespersonEmailRecord>(new CommandDefinition(
            $"SELECT SapSlpCode, SalespersonName, Email, IsEnabled FROM {_map} WHERE CompanyCode = @companyCode",
            new { companyCode }, cancellationToken: ct))).ToList(), ct);

    public Task SaveMappingsAsync(string companyCode, IReadOnlyList<SalespersonEmailRecord> changes, string user, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            using var tx = db.BeginTransaction();
            foreach (var c in changes)
            {
                var args = new { companyCode, c.SapSlpCode, c.SalespersonName, c.Email, c.IsEnabled, user };
                var sql = c.Email.Length == 0
                    ? $"DELETE FROM {_map} WHERE CompanyCode = @companyCode AND SapSlpCode = @SapSlpCode"
                    : $@"UPDATE {_map} WITH (UPDLOCK, SERIALIZABLE) SET SalespersonName = @SalespersonName, Email = @Email, IsEnabled = @IsEnabled,
                             UpdatedBy = @user, UpdatedAtUtc = SYSUTCDATETIME()
                         WHERE CompanyCode = @companyCode AND SapSlpCode = @SapSlpCode;
                         IF @@ROWCOUNT = 0
                             INSERT INTO {_map} (CompanyCode, SapSlpCode, SalespersonName, Email, IsEnabled, CreatedBy, UpdatedBy)
                             VALUES (@companyCode, @SapSlpCode, @SalespersonName, @Email, @IsEnabled, @user, @user);";
                await db.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct));
            }
            tx.Commit();
            return changes.Count;
        }, ct);
}
