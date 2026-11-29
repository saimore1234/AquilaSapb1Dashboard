using System.Data.Common;
using System.Text.RegularExpressions;
using SAPB1.Api.Services.Email;
using SAPB1.Api.Services.Notifications.Detection.SalesOrders;

namespace SAPB1.Api.Data;

/// <summary>
/// Background (userless) SAP connections run only the statements listed here, compared as whole texts just before execution. No
/// attempt is made to judge other SQL: anything not on the list is refused. This is a guard in the application, not a database
/// permission; a SQL login that can only read the listed columns is still needed for that.
/// </summary>
public static class ReadOnlySql
{
    // Dapper turns "IN @name" into "IN (@name1,@name2)" before the command runs; every number must belong to the same name
    private static readonly Regex ExpandedList = new(@"\(@([A-Za-z_]+)1(?!\d)(,\s*@\1\d+)*\)", RegexOptions.Compiled);

    private static readonly HashSet<string> Allowed = SapEmailDirectory.Statements.Concat(SqlSalesOrderSource.Statements).Select(Normal).ToHashSet(StringComparer.Ordinal);

    // only line breaks and indentation are evened out; every other character must match
    private static string Normal(string sql) => Regex.Replace(ExpandedList.Replace(sql, "@$1"), @"\s+", " ").Trim();

    public static string Require(string sql) =>
        Allowed.Contains(Normal(sql)) ? sql : throw new InvalidOperationException("Background SAP access is read-only: the command was refused.");

    /// <param name="connection">The SAP connection.</param>
    /// <param name="then">Applied after the check; tests use it to point the real queries at temporary tables.</param>
    public static DbConnection Wrap(DbConnection connection, Func<string, string>? then = null) =>
        new ScopedDbConnection(connection, then is null ? Require : sql => then(Require(sql)));
}
