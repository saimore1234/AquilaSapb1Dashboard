using System.Data;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Data;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Email;

namespace SAPB1.Api.Services.Notifications;

/// <summary>SAP lookups for work that runs without a signed-in user. Read-only, one explicit company at a time.</summary>
public interface IBackgroundSapDirectory
{
    ISapEmailDirectory For(string companyCode);
}

public static class SapReadiness
{
    /// <summary>
    /// An empty salesperson list means the answer cannot be trusted (wrong database, missing rights): without it no address would
    /// be recognised as an inactive salesperson's, so nothing may be queued or sent.
    /// </summary>
    public static async Task RequireAsync(ISapEmailDirectory sap, CancellationToken ct)
    {
        if ((await sap.GetSalespersonsAsync(ct)).Count == 0) throw new InvalidOperationException("SAP returned no salespersons.");
    }
}

/// <summary>
/// Background work reads SAP only through its own connection, Notifications:SapReadConnectionStrings:{Code}, meant for a dedicated
/// read-only SQL login. There is no fallback to the application's login: without the setting, or if it names the application's login,
/// the portal database's login, "sa", Windows authentication, another server or another database, nothing is read. Only the listed statements are accepted on the connection. Failures are thrown to the
/// caller, which then queues and sends nothing.
/// </summary>
public class BackgroundSapDirectory : IBackgroundSapDirectory
{
    private readonly ICompanyRegistry _registry;
    private readonly ICompanyConfigurationProvider _databaseConfig;
    private readonly IConfiguration _config;

    public BackgroundSapDirectory(ICompanyRegistry registry, ICompanyConfigurationProvider databaseConfig, IConfiguration config)
    {
        _registry = registry; _databaseConfig = databaseConfig; _config = config;
    }

    public static string SettingName(string companyCode) => $"Notifications:SapReadConnectionStrings:{companyCode}";

    public ISapEmailDirectory For(string companyCode) => new SapEmailDirectory(new ReadOnlyConnections(() => Connect(companyCode)));

    /// <summary>A read-only, allow-listed connection for background work, or an exception. Detectors use this and nothing else.</summary>
    public IDbConnection Connect(string companyCode) => ReadOnlySql.Wrap(new SqlConnection(ReadConnectionString(companyCode)));

    /// <summary>The checked read connection string. Throws, without repeating any of its content, when it may not be used.</summary>
    public string ReadConnectionString(string companyCode)
    {
        // the allow-list of companies is checked first
        if (_registry.FindByCode(companyCode) is null) throw new UnauthorizedAccessException("The company is not configured.");
        var configured = _config[SettingName(companyCode)];
        if (string.IsNullOrWhiteSpace(configured)) throw new InvalidOperationException("No read-only SAP connection is configured for this company.");

        SqlConnectionStringBuilder application;
        try
        {
            application = new SqlConnectionStringBuilder(new CompanyConnectionFactory(new Company(companyCode), _registry, _databaseConfig, _config, new WholeCompany())
                .CreateUnscopedConnection().ConnectionString);
        }
        // these exceptions quote pieces of the connection string, which may be pieces of the password
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException) { throw new InvalidOperationException("The company's SAP connection setting could not be read."); }
        SqlConnectionStringBuilder read;
        try { read = new SqlConnectionStringBuilder(configured); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException) { throw new InvalidOperationException("The read-only SAP connection setting is not a valid connection string."); }

        if (!string.Equals(read.InitialCatalog, application.InitialCatalog, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The read-only SAP connection points at a different database from this company's.");
        // the same database name on another server could be a stale copy or another company's data
        static string Server(string source) => (source.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) ? source[4..] : source).Trim();
        if (!string.Equals(Server(read.DataSource), Server(application.DataSource), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The read-only SAP connection points at a different server from this company's (write the server name the same way).");
        // Windows authentication would be the application pool's own identity, so a named SQL login is required
        if (read.IntegratedSecurity || string.IsNullOrWhiteSpace(read.UserID)
            || new[] { "sa", application.UserID, PortalUser() }.Contains(read.UserID, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("The read-only SAP connection must use its own SQL login, not the application's, the portal's or an administrator's.");

        read.ApplicationName = "SAPB1Portal-Notify";
        if (read.ConnectTimeout is <= 0 or > 15) read.ConnectTimeout = 15; // 0 would mean no limit
        read.MaxPoolSize = Math.Min(read.MaxPoolSize, 5);
        return read.ConnectionString;
    }

    private string PortalUser()
    {
        try { return new SqlConnectionStringBuilder(_config["PortalDb:ConnectionString"] ?? "").UserID; }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException) { return ""; }
    }

    private sealed record Company(string CompanyCode) : ICompanyContext
    {
        public string Username => "notification-worker";
    }

    // the checks must see every salesperson and partner: there is no user whose view could be narrowed
    private sealed class WholeCompany : ISalesScope
    {
        public SalesScopeInfo Current => SalesScopeInfo.Unrestricted;
    }

    private sealed class ReadOnlyConnections : ICompanyConnectionFactory
    {
        private readonly Func<IDbConnection> _create;
        public ReadOnlyConnections(Func<IDbConnection> create) => _create = create;
        public IDbConnection CreateConnection() => _create();
        public IDbConnection CreateUnscopedConnection() => throw new NotSupportedException("Background SAP access is read-only.");
    }
}
