using System.Text.RegularExpressions;

namespace SAPB1.Api.Services.Ppc;

/// <summary>
/// A second lock for connections that must only read SAP: a statement runs only if it is a single SELECT (or WITH ... SELECT).
/// The first lock is a database login that has no write permission; this does not replace it.
/// </summary>
public static class PpcReadOnlyGuard
{
    private static readonly Regex LiteralsAndComments = new(@"'(?:[^']|'')*'|--[^\r\n]*|/\*.*?\*/|\[[^\]]*\]", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Forbidden = new(
        @"\b(INSERT|UPDATE|DELETE|MERGE|UPSERT|TRUNCATE|DROP|ALTER|CREATE|GRANT|REVOKE|DENY|EXEC|EXECUTE|INTO|BACKUP|RESTORE|DBCC|KILL|SHUTDOWN|OPENROWSET|OPENQUERY|OPENDATASOURCE|WAITFOR|USE|SET|DECLARE|BEGIN|COMMIT|ROLLBACK|BULK)\b|\b(sp|xp)_\w+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Returns the statement unchanged, or throws: it is never rewritten into something allowed.</summary>
    public static string Require(string sql)
    {
        var bare = LiteralsAndComments.Replace(sql ?? "", " ").Trim().TrimEnd(';').Trim();
        var starts = bare.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) || bare.StartsWith("WITH", StringComparison.OrdinalIgnoreCase);
        if (!starts || bare.Contains(';') || Forbidden.IsMatch(bare))
            throw new InvalidOperationException("SAP access is read-only: the command was refused.");
        return sql!;
    }
}
