using System.Globalization;
using System.Text;

namespace SAPB1.Api.Services;

/// <summary>
/// Writes a CSV file that Excel opens: every value quoted, UTF-8 with a byte order mark. The whole file is built before anything is
/// sent, so a failure part way through is reported as an error and can never arrive as a shorter file that looks complete.
/// </summary>
public static class CsvExport
{
    public const string CountHeader = "X-Record-Count";

    /// <summary>An Excel sheet has 1,048,576 rows, one of them the headings. More than this is refused, never cut off.</summary>
    public const int MaxRows = 1_048_575;

    public sealed record CsvFile(byte[] Content, int Count);

    public static async Task<CsvFile> WriteAsync<T>(IAsyncEnumerable<T> rows, string[] header, Func<T, object?[]> cells,
        CancellationToken ct = default, int maxRows = MaxRows)
    {
        using var buffer = new MemoryStream();
        var count = 0;
        await using (var writer = new StreamWriter(buffer, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true))
        {
            await writer.WriteAsync(Line(header));
            await foreach (var row in rows.WithCancellation(ct))
            {
                if (++count > maxRows)
                    throw new ArgumentException($"More than {maxRows.ToString("N0", CultureInfo.InvariantCulture)} records match, which is more than an Excel sheet holds. Narrow the search or status filter and export again.");
                await writer.WriteAsync('\n');
                await writer.WriteAsync(Line(cells(row)));
            }
        }
        return new CsvFile(buffer.ToArray(), count);
    }

    private static string Line(IEnumerable<object?> values) => string.Join(",", values.Select(Cell));

    private static string Cell(object? value)
    {
        var text = value switch
        {
            null => "",
            decimal d => d.ToString("0.############", CultureInfo.InvariantCulture), // 1500.500000 -> 1500.5
            string s => Inert(s),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? ""
        };
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>
    /// Excel runs a cell that starts like a formula, so such text gets a leading apostrophe. A phone number such as +91 98200 00000
    /// is left as it is.
    /// </summary>
    private static string Inert(string s)
    {
        if (s.Length == 0) return s;
        var formula = s[0] is '=' or '@' or '\t' or '\r'
                      || (s[0] is '+' or '-' && s.Skip(1).Any(c => !(char.IsDigit(c) || c is ' ' or '-' or '(' or ')' or '.' or '/')));
        return formula ? "'" + s : s;
    }
}
