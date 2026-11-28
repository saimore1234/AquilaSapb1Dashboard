using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Tests;

/// <summary>A minimal SMTP server on loopback, for automated tests only. Records what it receives.</summary>
public sealed class FakeSmtpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    public bool RejectAuth { get; set; }
    /// <summary>Answer to RCPT instead of "250 ok", e.g. "550 no such user". "{address}" is replaced with the recipient, as real servers quote it.</summary>
    public string? RcptReply { get; set; }
    /// <summary>Limits RcptReply to the recipient whose line contains this.</summary>
    public string? RcptReplyOnlyFor { get; set; }
    /// <summary>The server takes the whole message, then the connection drops before it answers: the sender cannot know the outcome.</summary>
    public bool DropAfterData { get; set; }
    public List<string> Messages { get; } = new();
    public List<string> Recipients { get; } = new();
    public int Port { get; }

    public FakeSmtpServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (Exception) { return; }
                _ = Task.Run(() => Serve(client));
            }
        });
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 fake ready");
            while (await reader.ReadLineAsync() is { } line)
            {
                var verb = line.Split(' ')[0].ToUpperInvariant();
                if (verb is "EHLO" or "HELO") { await writer.WriteLineAsync("250-fake"); await writer.WriteLineAsync("250 AUTH PLAIN"); }
                else if (verb == "AUTH")
                {
                    // a rude server that echoes the credential back, to prove it gets scrubbed
                    await writer.WriteLineAsync(RejectAuth ? $"535 bad credentials {line}" : "235 ok");
                }
                else if (verb == "RCPT")
                {
                    if (RcptReply is { } refusal && (RcptReplyOnlyFor is null || line.Contains(RcptReplyOnlyFor, StringComparison.OrdinalIgnoreCase))) { await writer.WriteLineAsync(refusal.Replace("{address}", line[(line.IndexOf('<') + 1)..].TrimEnd('>'))); continue; }
                    lock (Recipients) Recipients.Add(line);
                    await writer.WriteLineAsync("250 ok");
                }
                else if (verb == "DATA")
                {
                    await writer.WriteLineAsync("354 go");
                    var body = new StringBuilder();
                    while (await reader.ReadLineAsync() is { } data && data != ".") body.AppendLine(data);
                    lock (Messages) Messages.Add(body.ToString());
                    if (DropAfterData) return;
                    await writer.WriteLineAsync("250 queued");
                }
                else if (verb == "QUIT") { await writer.WriteLineAsync("221 bye"); return; }
                else await writer.WriteLineAsync("250 ok");
            }
        }
    }

    public void Dispose() { _stop.Cancel(); _listener.Stop(); }
}

/// <summary>
/// The real db/010 script run on a real SQL Server, but against global temporary tables in tempdb, so the live portal database
/// is never written. Needs PORTAL_TEST_SQL (any login that can reach the SQL Server).
/// </summary>
public sealed class TempEmailSchema : IDisposable, IPortalConnectionFactory
{
    public string Prefix { get; } = $"##et{Guid.NewGuid():N}"[..14] + "_";
    public string ConnectionString { get; }
    private readonly SqlConnection _holder;   // global temp tables live as long as the session that created them

    public TempEmailSchema()
    {
        var raw = Environment.GetEnvironmentVariable("PORTAL_TEST_SQL")
                  ?? throw new InvalidOperationException("Set PORTAL_TEST_SQL to a SQL Server connection string to run the database tests.");
        ConnectionString = new SqlConnectionStringBuilder(raw) { InitialCatalog = "tempdb", Pooling = false }.ConnectionString;
        _holder = new SqlConnection(ConnectionString);
        _holder.Open();
        _holder.Execute($@"
            CREATE TABLE {Prefix}Permissions (Id INT IDENTITY PRIMARY KEY, Module NVARCHAR(50), Action NVARCHAR(50), PermissionKey NVARCHAR(101) UNIQUE, Description NVARCHAR(255));
            CREATE TABLE {Prefix}Roles (Id INT IDENTITY PRIMARY KEY, Name NVARCHAR(100));
            CREATE TABLE {Prefix}RolePermissions (RoleId INT, PermissionId INT);
            INSERT INTO {Prefix}Roles (Name) VALUES ('Administrator'), ('Manager'), ('Sales');");
    }

    /// <summary>The script next to this source file, so it is found wherever the tests are run from.</summary>
    public static string MigrationFile([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "SAPB1.Api", "db", "010_EmailConfiguration.sql"));

    public void RunMigration() => _holder.Execute(File.ReadAllText(MigrationFile()).Replace("dbo.", Prefix));

    public T Scalar<T>(string sql) => _holder.ExecuteScalar<T>(sql.Replace("dbo.", Prefix))!;
    public void Execute(string sql) => _holder.Execute(sql.Replace("dbo.", Prefix));

    public IDbConnection CreateConnection() => new SqlConnection(ConnectionString);

    public void Dispose() => _holder.Dispose();
}

public sealed class FakeSapDirectory : ISapEmailDirectory
{
    public const string CustomerAddress = "buyer@customer-example.com";
    public static readonly string[] CustomersOnPublicMail = { "shop.owner@gmail.com", "buyer@yahoo.co.in" };

    public static List<SapSalesperson> People { get; set; } = new()
    {
        new(2, "Test Person One", true, null), new(45, "Test Person Two", true, "two@company-example.com"),
        new(7, "Test Person Left", false, null)
    };

    public Task<List<SapSalesperson>> GetSalespersonsAsync(CancellationToken ct = default) => Task.FromResult(People.ToList());

    public const string SupplierAddress = "sales@supplier-example.com";
    public Task<List<string>> FindSupplierAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken ct = default) =>
        Task.FromResult(addresses.Where(a => a.Equals(SupplierAddress, StringComparison.OrdinalIgnoreCase)).ToList());

    public Task<List<string>> FindCustomerAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken ct = default) =>
        Task.FromResult(addresses.Where(a => a.Equals(CustomerAddress, StringComparison.OrdinalIgnoreCase) || CustomersOnPublicMail.Contains(a, StringComparer.OrdinalIgnoreCase)
                                             || a.Equals("sales@company-example.com", StringComparison.OrdinalIgnoreCase)).ToList());
}

public sealed class CapturingAudit : IAuditLogService
{
    public List<string> Entries { get; } = new();
    public Task LogAsync(string companyCode, int? serverConfigurationId, string action, bool success, string? detail, CancellationToken ct = default)
    {
        lock (Entries) Entries.Add($"{companyCode}|{action}|{success}|{detail}");
        return Task.CompletedTask;
    }
}

public static class TestAccounts
{
    /// <summary>Roles the tests treat as trusted staff, on top of Administrator and Manager from appsettings.json.</summary>
    public static void TrustRoles()
    {
        Environment.SetEnvironmentVariable("SalesScope__ExemptRoles__2", "UserDesk");
        Environment.SetEnvironmentVariable("SalesScope__ExemptRoles__3", "Viewer");
        Environment.SetEnvironmentVariable("SalesScope__ExemptRoles__4", "Mapper");
        Environment.SetEnvironmentVariable("SalesScope__ExemptRoles__5", "Tester");
        Environment.SetEnvironmentVariable("SalesScope__ExemptRoles__6", "SettingsOnly");
        Environment.SetEnvironmentVariable("SalesScope__ExemptRoles__7", "QueueDesk");
        Environment.SetEnvironmentVariable("SalesScope__ExemptRoles__8", "HistoryDesk");
        Environment.SetEnvironmentVariable("SalesScope__ExemptRoles__9", "Operator");
        Environment.SetEnvironmentVariable("SalesScope__ExemptRoles__10", "Sender");
    }

    /// <summary>A real hash in the portal's format with few rounds, so thousands of test requests stay quick.</summary>
    public static string QuickHash(string password)
    {
        var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        var hash = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(password, salt, 1000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
        return $"1000.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }
}

public class Fake : DispatchProxy
{
    private Func<MethodInfo, object?[], object?> _handler = (_, _) => null;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => _handler(method!, args!);
    public static T Of<T>(Func<MethodInfo, object?[], object?> handler) where T : class
    {
        var proxy = Create<T, Fake>();
        ((Fake)(object)proxy)._handler = handler;
        return proxy;
    }
}
