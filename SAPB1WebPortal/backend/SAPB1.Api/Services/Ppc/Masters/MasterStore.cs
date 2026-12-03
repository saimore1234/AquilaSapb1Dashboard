using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Ppc.Masters;

public class MasterQuery
{
    public string? Search { get; set; }
    public string? Status { get; set; }
    public int? DepartmentId { get; set; }
    public int? WorkstationId { get; set; }
    public string? Sort { get; set; }
    public bool Desc { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}

public class MasterAuditEntry
{
    public string Action { get; set; } = "";
    public string? Detail { get; set; }
    public string ChangedBy { get; set; } = "";
    public DateTime ChangedAt { get; set; }
}

/// <summary>Shared plumbing for the production master tables: connection, transaction under the company lock, audit.</summary>
public class MasterDb
{
    private readonly IPortalConnectionFactory _portal;
    public MasterDb(IPortalConnectionFactory portal) => _portal = portal;

    public async Task<T> Run<T>(Func<IDbConnection, Task<T>> work)
    {
        try
        {
            using var db = _portal.CreateConnection();
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number == 208) // the migration has not been run
        {
            throw new PpcNotSetUpException("Production masters", "db/017_PpcMasters.sql");
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            throw new PpcConflictException("A record with the same code already exists.");
        }
    }

    /// <summary>Writes are serialised per company, so duplicate, overlap and "still in use" checks cannot race.</summary>
    public Task<T> Write<T>(string company, Func<IDbConnection, IDbTransaction, Task<T>> work) => Run(async db =>
    {
        db.Open();
        using var tx = db.BeginTransaction();
        await PpcLock.TakeAsync(db, tx, company);
        var result = await work(db, tx);
        tx.Commit();
        return result;
    });

    public static Task LogAsync(IDbConnection db, IDbTransaction tx, string company, string entity, int id, string action, object? detail, string user) =>
        db.ExecuteAsync("INSERT INTO dbo.PpcMasterAudit (CompanyCode, Entity, RecordId, Action, Detail, ChangedBy) VALUES (@company, @entity, @id, @action, @detail, @user)",
            new { company, entity, id, action, detail = detail is null ? null : detail as string ?? JsonSerializer.Serialize(detail), user }, tx);

    public Task<List<MasterAuditEntry>> AuditAsync(string company, string entity, int id) => Run(async db =>
        (await db.QueryAsync<MasterAuditEntry>("SELECT TOP 200 Action, Detail, ChangedBy, ChangedAt FROM dbo.PpcMasterAudit WHERE CompanyCode = @company AND Entity = @entity AND RecordId = @id ORDER BY Id DESC",
            new { company, entity, id })).ToList());

    public Task<List<PpcCode>> ActiveUsersAsync() => Run(async db =>
        (await db.QueryAsync<PpcCode>("SELECT Username AS Code, DisplayName AS Name FROM dbo.Users WHERE IsActive = 1 ORDER BY Username")).ToList());

    public static string? Like(string? term)
    {
        if (string.IsNullOrWhiteSpace(term)) return null;
        var t = term.Trim();
        if (t.Length > 100) t = t[..100];
        return "%" + Regex.Replace(t, @"[\[%_]", "[$0]") + "%";
    }
}

/// <summary>Create, read, update, status and delete for any defined master. Every statement is limited to one company.</summary>
public class MasterStore
{
    private readonly MasterDb _db;
    private readonly TimeProvider _clock;

    public MasterStore(MasterDb db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    private static string Select(MasterDefinition d)
    {
        var columns = "t.*";
        foreach (var f in d.Fields.Where(f => f.Kind == FieldKind.Ref))
        {
            var table = Masters.All[f.Ref!].Table;
            var stem = f.Name[..^2]; // drop "Id"
            columns += $", (SELECT r.Code FROM dbo.{table} r WHERE r.Id = t.{f.Name}) AS {stem}Code, (SELECT r.Name FROM dbo.{table} r WHERE r.Id = t.{f.Name}) AS {stem}Name";
        }
        return $"SELECT {columns} FROM dbo.{d.Table} t";
    }

    private static Dictionary<string, object?> Shape(object row) =>
        ((IDictionary<string, object?>)row).Where(p => p.Key != "CompanyCode")
            .ToDictionary(p => Camel(p.Key), p => p.Value switch
            {
                DateTime date when p.Key is "FromDate" or "ToDate" or "DateFrom" or "DateTo" => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                string s when p.Key is "StartTime" or "EndTime" => s.Trim(),
                var v => v
            });

    public Task<PagedResult<Dictionary<string, object?>>> ListAsync(MasterDefinition d, string company, MasterQuery q) => _db.Run(async db =>
    {
        var page = Math.Clamp(q.Page, 1, 100_000);
        var size = Math.Clamp(q.PageSize, 1, 500);
        var p = new DynamicParameters();
        p.Add("Company", company);
        p.Add("Status", string.IsNullOrWhiteSpace(q.Status) ? null : q.Status);
        p.Add("Search", MasterDb.Like(q.Search));
        p.Add("Skip", (page - 1) * size);
        p.Add("Take", size);
        var where = "WHERE t.CompanyCode = @Company AND (@Status IS NULL OR t.Status = @Status) AND (@Search IS NULL OR " +
                    string.Join(" OR ", d.Search.Select(c => $"t.{c} LIKE @Search")) + ")";
        foreach (var (name, value) in new[] { ("DepartmentId", q.DepartmentId), ("WorkstationId", q.WorkstationId) })
        {
            if (value is null) continue;
            var column = name == "WorkstationId" && d.Key == "operations" ? "DefaultWorkstationId" : name;
            if (d.Fields.All(f => f.Name != column)) continue;
            where += $" AND t.{column} = @{name}";
            p.Add(name, value);
        }
        var sort = d.Fields.Select(f => f.Name).Concat(d.Computed ?? Array.Empty<string>()).Append("Status").Append("UpdatedAt")
            .FirstOrDefault(n => string.Equals(n, q.Sort, StringComparison.OrdinalIgnoreCase)) ?? d.TitleColumn;
        var total = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.{d.Table} t {where}", p);
        var rows = await db.QueryAsync($"{Select(d)} {where} ORDER BY t.{sort} {(q.Desc ? "DESC" : "ASC")}, t.Id OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", p);
        return new PagedResult<Dictionary<string, object?>> { Items = rows.Select(r => (Dictionary<string, object?>)Shape((object)r)).ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    private static async Task<Dictionary<string, object?>?> FindAsync(IDbConnection db, IDbTransaction? tx, MasterDefinition d, string company, int id)
    {
        var row = await db.QuerySingleOrDefaultAsync($"{Select(d)} WHERE t.CompanyCode = @company AND t.Id = @id", new { company, id }, tx);
        return row is null ? null : Shape((object)row);
    }

    private static KeyNotFoundException Missing(MasterDefinition d) => new($"{d.Label} not found.");

    public Task<Dictionary<string, object?>> GetAsync(MasterDefinition d, string company, int id) =>
        _db.Run(async db => await FindAsync(db, null, d, company, id) ?? throw Missing(d));

    // ---------------------------------------------------------------- input

    private static object? Parse(MasterField f, JsonElement body)
    {
        var found = body.TryGetProperty(Camel(f.Name), out var v) ? v : default;
        var text = found.ValueKind switch
        {
            JsonValueKind.String => found.GetString()!.Trim(),
            JsonValueKind.Number => found.GetRawText(),
            JsonValueKind.Undefined or JsonValueKind.Null => "",
            _ => throw new ArgumentException($"{f.Name}: unexpected value.")
        };
        if (text.Length == 0) return f.Required ? throw new ArgumentException($"{f.Name} is required.") : null;
        switch (f.Kind)
        {
            case FieldKind.Text:
                return text.Length <= f.Max ? text : throw new ArgumentException($"{f.Name} can be at most {f.Max} characters.");
            case FieldKind.Choice:
                return f.Choices!.FirstOrDefault(c => c.Equals(text, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"{f.Name} must be one of: {string.Join(", ", f.Choices!)}.");
            case FieldKind.Int:
            case FieldKind.Ref:
                return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) && i >= 0 && i <= f.MaxValue ? i
                    : throw new ArgumentException($"{f.Name} must be a whole number from 0 to {f.MaxValue}.");
            case FieldKind.Number:
                return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n >= 0 && n <= f.MaxValue ? n
                    : throw new ArgumentException($"{f.Name} must be a number from 0 to {f.MaxValue}.");
            case FieldKind.Date:
                return DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date.Year is >= 2000 and <= 2100 ? date
                    : throw new ArgumentException($"{f.Name} must be a date (yyyy-MM-dd).");
            case FieldKind.Time:
                return TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? text : throw new ArgumentException($"{f.Name} must be a time (HH:mm).");
            default:
                throw new ArgumentOutOfRangeException(nameof(f));
        }
    }

    private static Dictionary<string, object?> Read(MasterDefinition d, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) throw new ArgumentException("Send the record as a JSON object.");
        var values = d.Fields.ToDictionary(f => f.Name, f => Parse(f, body));
        if (values.TryGetValue("Code", out var code))
        {
            var text = ((string)code!).ToUpperInvariant();
            if (!Regex.IsMatch(text, @"^[A-Z0-9][A-Z0-9_\-./]*$")) throw new ArgumentException("Code may use letters, digits and - _ . / only, without spaces.");
            values["Code"] = text;
        }
        return values;
    }

    // ---------------------------------------------------------------- rules

    private static object? Old(Dictionary<string, object?>? before, string field) => before?.GetValueOrDefault(Camel(field));

    /// <summary>A reference being set or changed must be an active record of the same company. Unchanged ones are history and stay.</summary>
    private static async Task CheckReferencesAsync(IDbConnection db, IDbTransaction tx, MasterDefinition d, string company, Dictionary<string, object?> values, Dictionary<string, object?>? before)
    {
        foreach (var f in d.Fields.Where(f => f.Kind == FieldKind.Ref))
        {
            if (values[f.Name] is not int id || (Old(before, f.Name) is int old && old == id)) continue;
            var target = Masters.All[f.Ref!];
            var status = await db.ExecuteScalarAsync<string?>($"SELECT Status FROM dbo.{target.Table} WHERE CompanyCode = @company AND Id = @id", new { company, id }, tx)
                         ?? throw new ArgumentException($"The selected {target.Label.ToLowerInvariant()} does not exist.");
            if (status != "Active") throw new ArgumentException($"The selected {target.Label.ToLowerInvariant()} is {status} and cannot be assigned.");
        }
    }

    private static async Task CheckUserAsync(IDbConnection db, IDbTransaction tx, string field, object? name)
    {
        if (name is null) return;
        if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Users WHERE Username = @name AND IsActive = 1", new { name }, tx) == 0)
            throw new ArgumentException($"{field}: '{name}' is not an active portal user.");
    }

    /// <summary>Minutes of the day covered; a shift that ends before it starts runs over midnight.</summary>
    private static List<(int From, int To)> Spans(string start, string end)
    {
        static int Minutes(string t) => (int)TimeOnly.ParseExact(t.Trim(), "HH:mm", CultureInfo.InvariantCulture).ToTimeSpan().TotalMinutes;
        var (from, to) = (Minutes(start), Minutes(end));
        return to > from ? new() { (from, to) } : new() { (from, 1440), (0, to) };
    }

    /// <summary>Active shifts of the same department (or the general ones) may not overlap, including across midnight.</summary>
    private static async Task CheckShiftOverlapAsync(IDbConnection db, IDbTransaction tx, string company, int? id, string start, string end, int? department)
    {
        var others = await db.QueryAsync<(string Code, string StartTime, string EndTime)>(@"SELECT Code, StartTime, EndTime FROM dbo.PpcShifts
            WHERE CompanyCode = @company AND Status = 'Active' AND (@id IS NULL OR Id <> @id) AND ISNULL(DepartmentId, 0) = ISNULL(@department, 0)", new { company, id, department }, tx);
        var mine = Spans(start, end);
        foreach (var other in others)
            if (Spans(other.StartTime, other.EndTime).Any(o => mine.Any(m => m.From < o.To && o.From < m.To)))
                throw new ArgumentException($"These hours overlap shift {other.Code}.");
    }

    private static async Task CheckSameAssignmentAsync(IDbConnection db, IDbTransaction tx, string company, int? id, object? user, object? role, object? department, object? workstation)
    {
        var count = await db.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM dbo.PpcOperators WHERE CompanyCode = @company AND Status = 'Active' AND (@id IS NULL OR Id <> @id)
            AND UserName = @user AND AssignmentRole = @role AND ISNULL(DepartmentId, 0) = ISNULL(@department, 0) AND ISNULL(WorkstationId, 0) = ISNULL(@workstation, 0)",
            new { company, id, user, role, department, workstation }, tx);
        if (count > 0) throw new PpcConflictException("This person already has the same active assignment.");
    }

    private static async Task ApplyRulesAsync(IDbConnection db, IDbTransaction tx, MasterDefinition d, string company, int? id, Dictionary<string, object?> v, Dictionary<string, object?>? before, string status)
    {
        await CheckReferencesAsync(db, tx, d, company, v, before);
        switch (d.Key)
        {
            case "departments":
                if (!Equals(v["Supervisor"], Old(before, "Supervisor"))) await CheckUserAsync(db, tx, "Supervisor", v["Supervisor"]);
                break;

            case "shifts":
                string start = (string)v["StartTime"]!, end = (string)v["EndTime"]!;
                if (start == end) throw new ArgumentException("Start and end time cannot be the same.");
                var length = Spans(start, end).Sum(s => s.To - s.From);
                var rest = (int?)v["BreakMinutes"] ?? 0;
                if (rest >= length) throw new ArgumentException("The break must be shorter than the shift.");
                v["BreakMinutes"] = rest;
                v["WorkingHours"] = Math.Round((length - rest) / 60m, 2);
                if (status == "Active") await CheckShiftOverlapAsync(db, tx, company, id, start, end, (int?)v["DepartmentId"]);
                break;

            case "workstations":
                v["MaintenanceStatus"] ??= "OK";
                if (v["Capacity"] is not null && v["CapacityUom"] is null) throw new ArgumentException("Give the capacity unit of measure with the capacity.");
                break;

            case "operations":
                decimal setup = (decimal?)v["SetupTime"] ?? 0, run = (decimal?)v["RunTime"] ?? 0;
                if (setup + run <= 0) throw new ArgumentException("Setup time plus run time must be more than zero.");
                (v["SetupTime"], v["RunTime"], v["TotalTime"]) = (setup, run, setup + run);
                break;

            case "operators":
                if (!Equals(v["UserName"], Old(before, "UserName"))) await CheckUserAsync(db, tx, "UserName", v["UserName"]);
                if (v["DepartmentId"] is null && v["WorkstationId"] is null) throw new ArgumentException("Choose a department or a workstation.");
                if (v["ToDate"] is DateTime to && to < (DateTime)v["FromDate"]!) throw new ArgumentException("To date cannot be before from date.");
                if (status == "Active") await CheckSameAssignmentAsync(db, tx, company, id, v["UserName"], v["AssignmentRole"], v["DepartmentId"], v["WorkstationId"]);
                break;

            case "calendar":
                DateTime from = (DateTime)v["DateFrom"]!, until = (DateTime)v["DateTo"]!;
                if (until < from) throw new ArgumentException("To date cannot be before from date.");
                if ((until - from).TotalDays > 366) throw new ArgumentException("A calendar entry can cover at most one year.");
                var type = (string)v["ExceptionType"]!;
                if (type == "Maintenance" && v["WorkstationId"] is null) throw new ArgumentException("A maintenance period needs a workstation.");
                if (type is "Holiday" or "ExtraWorkingDay" && v["WorkstationId"] is not null) throw new ArgumentException("Holidays and extra working days apply to the whole plant; leave the workstation empty.");
                break;
        }
    }

    // ---------------------------------------------------------------- writes

    public async Task<Dictionary<string, object?>> CreateAsync(MasterDefinition d, string company, JsonElement body, string user)
    {
        var values = Read(d, body);
        var id = await _db.Write(company, async (db, tx) =>
        {
            await ApplyRulesAsync(db, tx, d, company, null, values, null, "Active");
            if (d.HasCode && await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.{d.Table} WHERE CompanyCode = @company AND Code = @code", new { company, code = values["Code"] }, tx) > 0)
                throw new PpcConflictException($"{d.Label} code {values["Code"]} already exists.");
            var p = new DynamicParameters(values);
            p.Add("CompanyCode", company);
            p.Add("Status", "Active");
            p.Add("CreatedBy", user);
            p.Add("UpdatedBy", user);
            var columns = values.Keys.Concat(new[] { "CompanyCode", "Status", "CreatedBy", "UpdatedBy" }).ToList();
            var newId = await db.ExecuteScalarAsync<int>(
                $"INSERT INTO dbo.{d.Table} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", columns.Select(c => "@" + c))}); SELECT CAST(SCOPE_IDENTITY() AS INT);", p, tx);
            await MasterDb.LogAsync(db, tx, company, d.Key, newId, "Created", values.Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value), user);
            return newId;
        });
        return await GetAsync(d, company, id);
    }

    private static int VersionOf(JsonElement body) =>
        body.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : throw new ArgumentException("version is required.");

    private static PpcConflictException Stale(MasterDefinition d) => new($"This {d.Label.ToLowerInvariant()} was changed by someone else. Reload it and try again.");

    private static string Plain(object? v) => v switch
    {
        null => "",
        DateTime date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        decimal n => n.ToString("0.####", CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
    };

    public async Task<Dictionary<string, object?>> UpdateAsync(MasterDefinition d, string company, int id, JsonElement body, string user)
    {
        var values = Read(d, body);
        var version = VersionOf(body);
        await _db.Write(company, async (db, tx) =>
        {
            var before = await FindAsync(db, tx, d, company, id) ?? throw Missing(d);
            if ((int)before["version"]! != version) throw Stale(d);
            if (d.HasCode && !string.Equals((string)before["code"]!, (string)values["Code"]!, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The code cannot be changed after creation.");
            await ApplyRulesAsync(db, tx, d, company, id, values, before, (string)before["status"]!);
            var p = new DynamicParameters(values);
            p.Add("Id", id);
            p.Add("Company", company);
            p.Add("User", user);
            await db.ExecuteAsync($"UPDATE dbo.{d.Table} SET {string.Join(", ", values.Keys.Select(c => $"{c} = @{c}"))}, Version = Version + 1, UpdatedBy = @User, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @Company AND Id = @Id", p, tx);
            var changes = values.Where(x => Plain(x.Value) != Plain(Old(before, x.Key)))
                .ToDictionary(x => x.Key, x => new { from = Plain(Old(before, x.Key)), to = Plain(x.Value) });
            await MasterDb.LogAsync(db, tx, company, d.Key, id, "Edited", changes, user);
            return true;
        });
        return await GetAsync(d, company, id);
    }

    /// <summary>Activate, deactivate, block, unblock, maintenance.</summary>
    public async Task<Dictionary<string, object?>> SetStatusAsync(MasterDefinition d, string company, int id, string? to, int version, string user)
    {
        var status = d.Statuses.FirstOrDefault(s => s.Equals(to, StringComparison.OrdinalIgnoreCase))
                     ?? throw new ArgumentException($"Status must be one of: {string.Join(", ", d.Statuses)}.");
        await _db.Write(company, async (db, tx) =>
        {
            var before = await FindAsync(db, tx, d, company, id) ?? throw Missing(d);
            if ((int)before["version"]! != version) throw Stale(d);
            var from = (string)before["status"]!;
            if (from == status) throw new ArgumentException($"The status is already {status}.");
            if (d.Key == "shifts" && status == "Active")
                await CheckShiftOverlapAsync(db, tx, company, id, (string)before["startTime"]!, (string)before["endTime"]!, (int?)before["departmentId"]);
            var extra = "";
            if (d.Key == "operators")
            {
                if (status == "Active") await CheckSameAssignmentAsync(db, tx, company, id, before["userName"], before["assignmentRole"], before["departmentId"], before["workstationId"]);
                // ending an assignment records when; re-activating re-opens it
                extra = status == "Active" ? ", ToDate = NULL" : ", ToDate = ISNULL(ToDate, CASE WHEN FromDate > @today THEN FromDate ELSE @today END)";
            }
            await db.ExecuteAsync($"UPDATE dbo.{d.Table} SET Status = @status, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(){extra} WHERE CompanyCode = @company AND Id = @id",
                new { status, user, company, id, today = _clock.GetLocalNow().Date }, tx);
            await MasterDb.LogAsync(db, tx, company, d.Key, id, "Status", $"{from} -> {status}", user);
            return true;
        });
        return await GetAsync(d, company, id);
    }

    public Task<bool> DeleteAsync(MasterDefinition d, string company, int id, int version, string user)
    {
        if (!d.CanDelete) throw new ArgumentException($"{d.Label} records are history and cannot be deleted; deactivate instead.");
        return _db.Write(company, async (db, tx) =>
        {
            var before = await FindAsync(db, tx, d, company, id) ?? throw Missing(d);
            if ((int)before["version"]! != version) throw Stale(d);
            foreach (var (table, column, what) in d.UsedBy)
                if (await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.{table} WHERE CompanyCode = @company AND {column} = @id", new { company, id }, tx) > 0)
                    throw new PpcConflictException($"This {d.Label.ToLowerInvariant()} is used by {what} and cannot be deleted. Deactivate it instead.");
            if (d.Key == "workstations" && await db.ExecuteScalarAsync<int>(
                    "IF OBJECT_ID('dbo.PpcJobCards', 'U') IS NULL SELECT 0 ELSE SELECT COUNT(*) FROM dbo.PpcJobCards WHERE CompanyCode = @company AND WorkstationId = @id", new { company, id }, tx) > 0)
                throw new PpcConflictException("This workstation is used by job cards and cannot be deleted. Deactivate it instead.");
            await db.ExecuteAsync($"DELETE FROM dbo.{d.Table} WHERE CompanyCode = @company AND Id = @id", new { company, id }, tx);
            await MasterDb.LogAsync(db, tx, company, d.Key, id, "Deleted", Plain(before.GetValueOrDefault(Camel(d.TitleColumn))), user);
            return true;
        });
    }
}
