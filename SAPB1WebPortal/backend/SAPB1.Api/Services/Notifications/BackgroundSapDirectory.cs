using System.Data;
using System.Data.Common;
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
/// Reuses the portal's existing company connection logic (server configuration or CompanyConnectionStrings, same encryption and
/// allow-list) with a fixed company code, and runs the same read-only queries the screens use. Only those exact statements are
/// accepted on the connection. Connection failures are thrown to the caller, which then sends nothing.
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

    public ISapEmailDirectory For(string companyCode) => new SapEmailDirectory(
        new ReadOnlyConnections(new CompanyConnectionFactory(new Company(companyCode), _registry, _databaseConfig, _config, new WholeCompany())));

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
        private readonly ICompanyConnectionFactory _inner;
        public ReadOnlyConnections(ICompanyConnectionFactory inner) => _inner = inner;
        public IDbConnection CreateConnection() => ReadOnlySql.Wrap((DbConnection)_inner.CreateUnscopedConnection());
        public IDbConnection CreateUnscopedConnection() => throw new NotSupportedException("Background SAP access is read-only.");
    }
}
