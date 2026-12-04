using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Ppc.Masters;

public class RoutingLine
{
    public int Sequence { get; set; }
    public int OperationId { get; set; }
    public string? OperationCode { get; set; }
    public string? OperationName { get; set; }
    public int? WorkstationId { get; set; }
    public string? WorkstationName { get; set; }
    public decimal SetupMinutes { get; set; }
    public decimal RunMinutes { get; set; }
    public decimal PlannedMinutes => SetupMinutes + RunMinutes;
    public int OperatorCount { get; set; } = 1;
    public bool Mandatory { get; set; } = true;
    public bool QualityCheck { get; set; }
    public string? Instructions { get; set; }
    public string? Remarks { get; set; }
    /// <summary>May start on the good units the previous mandatory step has handed over, before that step is completed.</summary>
    public bool AllowOverlap { get; set; }
}

public class Routing
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public int VersionNo { get; set; }
    public string Name { get; set; } = "";
    public string? ItemCode { get; set; }
    public string? ItemName { get; set; }
    public string? BomCode { get; set; }
    public DateTime? EffectiveDate { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public string Status { get; set; } = "Draft";
    public DateTime? ActivatedAt { get; set; }
    public string? Remarks { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
    public int Version { get; set; }
    public int OperationCount { get; set; }
    public bool Editable => Status == "Draft" && ActivatedAt is null;
    public List<RoutingLine> Lines { get; set; } = new();
    /// <summary>Problems that appeared after activation, e.g. a workstation now blocked.</summary>
    public List<string> Warnings { get; set; } = new();
}

public record RoutingInput(string? Code, string? Name, string? ItemCode, string? BomCode, DateTime? EffectiveDate, DateTime? ExpiryDate, string? Remarks, int Version, List<RoutingLine>? Lines);

/// <summary>
/// Routings and their versions. A version that has ever been activated is frozen: changes are made on a new version, so anything
/// that used the old one keeps what it used.
/// </summary>
public class RoutingService
{
    private readonly MasterDb _db;
    private readonly ICompanyConnectionFactory _sap;
    private readonly TimeProvider _clock;

    public RoutingService(MasterDb db, ICompanyConnectionFactory sap, TimeProvider clock)
    {
        _db = db;
        _sap = sap;
        _clock = clock;
    }

    private const string Columns = "r.Id, r.Code, r.VersionNo, r.Name, r.ItemCode, r.ItemName, r.BomCode, r.EffectiveDate, r.ExpiryDate, r.Status, r.ActivatedAt, r.Remarks, r.CreatedBy, r.CreatedAt, r.UpdatedBy, r.UpdatedAt, r.Version, " +
                                   "(SELECT COUNT(*) FROM dbo.PpcRoutingOperations o WHERE o.RoutingId = r.Id) AS OperationCount";

    public Task<PagedResult<Routing>> ListAsync(string company, string? search, string? status, string? itemCode, int page, int size) => _db.Run(async db =>
    {
        page = Math.Clamp(page, 1, 100_000);
        size = Math.Clamp(size, 1, 500);
        var args = new { company, search = MasterDb.Like(search), status = string.IsNullOrWhiteSpace(status) ? null : status, item = string.IsNullOrWhiteSpace(itemCode) ? null : itemCode.Trim(), skip = (page - 1) * size, size };
        const string where = "WHERE r.CompanyCode = @company AND (@status IS NULL OR r.Status = @status) AND (@item IS NULL OR r.ItemCode = @item) " +
                             "AND (@search IS NULL OR r.Code LIKE @search OR r.Name LIKE @search OR r.ItemCode LIKE @search OR r.ItemName LIKE @search)";
        var total = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PpcRoutings r {where}", args);
        var rows = await db.QueryAsync<Routing>($"SELECT {Columns} FROM dbo.PpcRoutings r {where} ORDER BY r.Code, r.VersionNo DESC OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", args);
        return new PagedResult<Routing> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    private static async Task<Routing> LoadAsync(IDbConnection db, IDbTransaction? tx, string company, int id)
    {
        var routing = await db.QuerySingleOrDefaultAsync<Routing>($"SELECT {Columns} FROM dbo.PpcRoutings r WHERE r.CompanyCode = @company AND r.Id = @id", new { company, id }, tx)
                      ?? throw new KeyNotFoundException("Routing not found.");
        routing.Lines = (await db.QueryAsync<RoutingLine>(
            "SELECT Sequence, OperationId, OperationCode, OperationName, WorkstationId, WorkstationName, SetupMinutes, RunMinutes, OperatorCount, Mandatory, QualityCheck, Instructions, Remarks, AllowOverlap " +
            "FROM dbo.PpcRoutingOperations WHERE CompanyCode = @company AND RoutingId = @id ORDER BY Sequence", new { company, id }, tx)).ToList();
        return routing;
    }

    private static async Task<List<string>> ProblemsAsync(IDbConnection db, IDbTransaction? tx, string company, Routing routing)
    {
        var problems = new List<string>();
        foreach (var line in routing.Lines)
        {
            var operation = await db.ExecuteScalarAsync<string?>("SELECT Status FROM dbo.PpcOperations WHERE CompanyCode = @company AND Id = @OperationId", new { company, line.OperationId }, tx);
            if (operation != "Active") problems.Add($"Step {line.Sequence}: operation {line.OperationCode} is {operation ?? "missing"}.");
            if (line.WorkstationId is null) { problems.Add($"Step {line.Sequence}: no workstation is assigned."); continue; }
            var station = await db.ExecuteScalarAsync<string?>("SELECT Status FROM dbo.PpcWorkstations WHERE CompanyCode = @company AND Id = @WorkstationId", new { company, line.WorkstationId }, tx);
            if (station != "Active") problems.Add($"Step {line.Sequence}: workstation {line.WorkstationName} is {station ?? "missing"}.");
        }
        return problems;
    }

    public Task<Routing> GetAsync(string company, int id) => _db.Run(async db =>
    {
        var routing = await LoadAsync(db, null, company, id);
        if (routing.Status == "Active") routing.Warnings = await ProblemsAsync(db, null, company, routing);
        return routing;
    });

    /// <summary>Item and BOM are checked against SAP (read only); the name always comes from SAP.</summary>
    private async Task<(string? Item, string? Name, string? Bom)> SapItemAsync(string? itemCode, string? bomCode)
    {
        var item = string.IsNullOrWhiteSpace(itemCode) ? null : itemCode.Trim();
        var bom = string.IsNullOrWhiteSpace(bomCode) ? null : bomCode.Trim();
        if (item is null) return bom is null ? (null, null, null) : throw new ArgumentException("Choose the item before the BOM.");
        using var sap = _sap.CreateConnection();
        var found = await sap.QuerySingleOrDefaultAsync<(string ItemCode, string? ItemName)?>("SELECT ItemCode, ItemName FROM OITM WHERE ItemCode = @item", new { item })
                    ?? throw new ArgumentException($"Item {item} does not exist in SAP.");
        if (bom is not null)
        {
            // SAP B1 keys a production BOM by its parent item
            if (!bom.Equals(found.ItemCode, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("The BOM must be the production BOM of the routing's item.");
            if (await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OITT WHERE Code = @bom AND TreeType = 'P'", new { bom }) == 0)
                throw new ArgumentException($"Item {item} has no production BOM in SAP.");
            bom = found.ItemCode;
        }
        return (found.ItemCode, found.ItemName, bom);
    }

    private static string? Trimmed(string? value, string field, int max)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is null || text.Length <= max ? text : throw new ArgumentException($"{field} can be at most {max} characters.");
    }

    private static string CodeOf(string? code)
    {
        var text = (code ?? "").Trim().ToUpperInvariant();
        return text.Length is > 0 and <= 20 && Regex.IsMatch(text, @"^[A-Z0-9][A-Z0-9_\-./]*$") ? text
            : throw new ArgumentException("Routing code is required: up to 20 letters, digits and - _ . / without spaces.");
    }

    private async Task<Routing> HeaderAsync(RoutingInput input)
    {
        var name = Trimmed(input.Name, "Name", 100) ?? throw new ArgumentException("Name is required.");
        if (input.EffectiveDate is { } from && input.ExpiryDate is { } to && to.Date < from.Date) throw new ArgumentException("Expiry date cannot be before the effective date.");
        var sap = await SapItemAsync(input.ItemCode, input.BomCode);
        return new Routing
        {
            Name = name, ItemCode = sap.Item, ItemName = sap.Name, BomCode = sap.Bom, EffectiveDate = input.EffectiveDate?.Date, ExpiryDate = input.ExpiryDate?.Date,
            Remarks = Trimmed(input.Remarks, "Remarks", 500), Lines = input.Lines ?? new()
        };
    }

    private static async Task SaveLinesAsync(IDbConnection db, IDbTransaction tx, string company, int id, List<RoutingLine> lines)
    {
        if (lines.Count > 200) throw new ArgumentException("A routing can have at most 200 steps.");
        if (lines.Any(l => l.Sequence <= 0)) throw new ArgumentException("Every step needs a sequence number above zero.");
        if (lines.GroupBy(l => l.Sequence).Any(g => g.Count() > 1)) throw new ArgumentException("Sequence numbers must be different.");
        await db.ExecuteAsync("DELETE FROM dbo.PpcRoutingOperations WHERE CompanyCode = @company AND RoutingId = @id", new { company, id }, tx);
        foreach (var line in lines.OrderBy(l => l.Sequence))
        {
            if (line.SetupMinutes is < 0 or > 1_000_000 || line.RunMinutes is < 0 or > 1_000_000) throw new ArgumentException($"Step {line.Sequence}: times must be zero or more.");
            if (line.PlannedMinutes <= 0) throw new ArgumentException($"Step {line.Sequence}: setup plus run time must be more than zero.");
            if (line.OperatorCount is < 0 or > 1000) throw new ArgumentException($"Step {line.Sequence}: operator count must be from 0 to 1000.");
            var operation = await db.QuerySingleOrDefaultAsync<(string Code, string Name, string Status)?>(
                                "SELECT Code, Name, Status FROM dbo.PpcOperations WHERE CompanyCode = @company AND Id = @OperationId", new { company, line.OperationId }, tx)
                            ?? throw new ArgumentException($"Step {line.Sequence}: choose an operation.");
            if (operation.Status != "Active") throw new ArgumentException($"Step {line.Sequence}: operation {operation.Code} is inactive and cannot be assigned.");
            string? stationName = null;
            if (line.WorkstationId is not null)
            {
                var station = await db.QuerySingleOrDefaultAsync<(string Name, string Status)?>(
                                  "SELECT Name, Status FROM dbo.PpcWorkstations WHERE CompanyCode = @company AND Id = @WorkstationId", new { company, line.WorkstationId }, tx)
                              ?? throw new ArgumentException($"Step {line.Sequence}: that workstation does not exist.");
                if (station.Status != "Active") throw new ArgumentException($"Step {line.Sequence}: workstation {station.Name} is {station.Status} and cannot be assigned.");
                stationName = station.Name;
            }
            await db.ExecuteAsync(@"INSERT INTO dbo.PpcRoutingOperations (RoutingId, CompanyCode, Sequence, OperationId, OperationCode, OperationName, WorkstationId, WorkstationName,
                    SetupMinutes, RunMinutes, OperatorCount, Mandatory, QualityCheck, Instructions, Remarks, AllowOverlap)
                VALUES (@id, @company, @Sequence, @OperationId, @code, @name, @WorkstationId, @stationName, @SetupMinutes, @RunMinutes, @OperatorCount, @Mandatory, @QualityCheck, @instructions, @remarks, @AllowOverlap)",
                new
                {
                    id, company, line.Sequence, line.OperationId, code = operation.Code, name = operation.Name, line.WorkstationId, stationName, line.SetupMinutes, line.RunMinutes,
                    line.OperatorCount, line.Mandatory, line.QualityCheck, line.AllowOverlap, instructions = Trimmed(line.Instructions, "Instructions", 2000), remarks = Trimmed(line.Remarks, "Step remarks", 500)
                }, tx);
        }
    }

    private static Task<int> InsertHeaderAsync(IDbConnection db, IDbTransaction tx, string company, Routing r, string code, int versionNo, string user) =>
        db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcRoutings (CompanyCode, Code, VersionNo, Name, ItemCode, ItemName, BomCode, EffectiveDate, ExpiryDate, Status, Remarks, CreatedBy, UpdatedBy)
            VALUES (@company, @code, @versionNo, @Name, @ItemCode, @ItemName, @BomCode, @EffectiveDate, @ExpiryDate, 'Draft', @Remarks, @user, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
            new { company, code, versionNo, r.Name, r.ItemCode, r.ItemName, r.BomCode, r.EffectiveDate, r.ExpiryDate, r.Remarks, user }, tx);

    private static async Task EnsureNewCodeAsync(IDbConnection db, IDbTransaction tx, string company, string code)
    {
        if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcRoutings WHERE CompanyCode = @company AND Code = @code", new { company, code }, tx) > 0)
            throw new PpcConflictException($"Routing code {code} already exists.");
    }

    public async Task<Routing> CreateAsync(string company, RoutingInput input, string user)
    {
        var code = CodeOf(input.Code);
        var header = await HeaderAsync(input);
        var id = await _db.Write(company, async (db, tx) =>
        {
            await EnsureNewCodeAsync(db, tx, company, code);
            var newId = await InsertHeaderAsync(db, tx, company, header, code, 1, user);
            await SaveLinesAsync(db, tx, company, newId, header.Lines);
            await MasterDb.LogAsync(db, tx, company, "routings", newId, "Created", $"{header.Lines.Count} step(s)", user);
            return newId;
        });
        return await GetAsync(company, id);
    }

    private static PpcConflictException Stale() => new("This routing was changed by someone else. Reload it and try again.");

    public async Task<Routing> UpdateAsync(string company, int id, RoutingInput input, string user)
    {
        var header = await HeaderAsync(input);
        await _db.Write(company, async (db, tx) =>
        {
            var current = await LoadAsync(db, tx, company, id);
            if (current.Version != input.Version) throw Stale();
            if (!current.Editable) throw new PpcConflictException("A routing that has been activated cannot be changed. Create a new version.");
            if (!string.IsNullOrWhiteSpace(input.Code) && !current.Code.Equals(input.Code.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The routing code cannot be changed after creation.");
            await db.ExecuteAsync(@"UPDATE dbo.PpcRoutings SET Name = @Name, ItemCode = @ItemCode, ItemName = @ItemName, BomCode = @BomCode, EffectiveDate = @EffectiveDate, ExpiryDate = @ExpiryDate,
                    Remarks = @Remarks, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND Id = @id",
                new { header.Name, header.ItemCode, header.ItemName, header.BomCode, header.EffectiveDate, header.ExpiryDate, header.Remarks, user, company, id }, tx);
            await SaveLinesAsync(db, tx, company, id, header.Lines);
            await MasterDb.LogAsync(db, tx, company, "routings", id, "Edited",
                $"Steps before: {string.Join(", ", current.Lines.Select(l => $"{l.Sequence} {l.OperationCode}"))}; after: {header.Lines.Count} step(s)", user);
            return true;
        });
        return await GetAsync(company, id);
    }

    /// <summary>With a code: a new routing copied from this one. Without: the next version of the same routing.</summary>
    public async Task<Routing> CopyAsync(string company, int id, string? newCode, string user)
    {
        var code = string.IsNullOrWhiteSpace(newCode) ? null : CodeOf(newCode);
        var newId = await _db.Write(company, async (db, tx) =>
        {
            var source = await LoadAsync(db, tx, company, id);
            var versionNo = 1;
            if (code is null)
            {
                if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcRoutings WHERE CompanyCode = @company AND Code = @Code AND Status = 'Draft'", new { company, source.Code }, tx) > 0)
                    throw new PpcConflictException("This routing already has a draft version. Edit that one.");
                versionNo = 1 + await db.ExecuteScalarAsync<int>("SELECT MAX(VersionNo) FROM dbo.PpcRoutings WHERE CompanyCode = @company AND Code = @Code", new { company, source.Code }, tx);
            }
            else await EnsureNewCodeAsync(db, tx, company, code);
            var created = await InsertHeaderAsync(db, tx, company, source, code ?? source.Code, versionNo, user);
            // steps are copied as they are; saving or activating the draft re-checks every operation and workstation
            await db.ExecuteAsync(@"INSERT INTO dbo.PpcRoutingOperations (RoutingId, CompanyCode, Sequence, OperationId, OperationCode, OperationName, WorkstationId, WorkstationName, SetupMinutes, RunMinutes, OperatorCount, Mandatory, QualityCheck, Instructions, Remarks, AllowOverlap)
                SELECT @created, CompanyCode, Sequence, OperationId, OperationCode, OperationName, WorkstationId, WorkstationName, SetupMinutes, RunMinutes, OperatorCount, Mandatory, QualityCheck, Instructions, Remarks, AllowOverlap
                FROM dbo.PpcRoutingOperations WHERE CompanyCode = @company AND RoutingId = @id", new { created, company, id }, tx);
            await MasterDb.LogAsync(db, tx, company, "routings", created, code is null ? "New version" : "Copied", $"From {source.Code} v{source.VersionNo}", user);
            return created;
        });
        return await GetAsync(company, newId);
    }

    public async Task<Routing> SetStatusAsync(string company, int id, string? to, int version, string user)
    {
        if (to is not ("Active" or "Inactive")) throw new ArgumentException("Status must be Active or Inactive.");
        await _db.Write(company, async (db, tx) =>
        {
            var routing = await LoadAsync(db, tx, company, id);
            if (routing.Version != version) throw Stale();
            if (routing.Status == to) throw new ArgumentException($"The routing is already {to}.");
            if (to == "Inactive" && routing.Status != "Active") throw new ArgumentException("Only an active routing can be deactivated.");
            if (to == "Active")
            {
                if (routing.Lines.Count == 0) throw new ArgumentException("Add at least one operation before activating.");
                if (routing.EffectiveDate is null) throw new ArgumentException("Set the effective date before activating.");
                if (routing.ExpiryDate is { } expiry && expiry.Date < _clock.GetLocalNow().Date) throw new ArgumentException("The routing has expired. Create a new version with later dates.");
                var problems = await ProblemsAsync(db, tx, company, routing);
                if (problems.Count > 0) throw new ArgumentException(string.Join(" ", problems));
                // one active version per routing code
                var replaced = (await db.QueryAsync<int>("SELECT Id FROM dbo.PpcRoutings WHERE CompanyCode = @company AND Code = @Code AND Status = 'Active' AND Id <> @id", new { company, routing.Code, id }, tx)).ToList();
                foreach (var other in replaced)
                {
                    await db.ExecuteAsync("UPDATE dbo.PpcRoutings SET Status = 'Inactive', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND Id = @other", new { company, other, user }, tx);
                    await MasterDb.LogAsync(db, tx, company, "routings", other, "Status", $"Active -> Inactive (replaced by v{routing.VersionNo})", user);
                }
            }
            await db.ExecuteAsync(@"UPDATE dbo.PpcRoutings SET Status = @to, ActivatedAt = CASE WHEN @to = 'Active' THEN ISNULL(ActivatedAt, SYSUTCDATETIME()) ELSE ActivatedAt END,
                    Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND Id = @id", new { to, user, company, id }, tx);
            await MasterDb.LogAsync(db, tx, company, "routings", id, "Status", $"{routing.Status} -> {to}", user);
            return true;
        });
        return await GetAsync(company, id);
    }

    public Task<bool> DeleteAsync(string company, int id, int version, string user) => _db.Write(company, async (db, tx) =>
    {
        var routing = await LoadAsync(db, tx, company, id);
        if (routing.Version != version) throw Stale();
        if (!routing.Editable) throw new PpcConflictException("Only a draft that was never activated can be deleted.");
        await db.ExecuteAsync("DELETE FROM dbo.PpcRoutingOperations WHERE CompanyCode = @company AND RoutingId = @id; DELETE FROM dbo.PpcRoutings WHERE CompanyCode = @company AND Id = @id;", new { company, id }, tx);
        await MasterDb.LogAsync(db, tx, company, "routings", id, "Deleted", $"{routing.Code} v{routing.VersionNo}", user);
        return true;
    });
}
