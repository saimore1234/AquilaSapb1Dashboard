using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

public class QualityParam
{
    public int Position { get; set; }
    public string Name { get; set; } = "";
    /// <summary>"Numeric" (a measured value between a minimum and a maximum) or "PassFail".</summary>
    public string ParamType { get; set; } = "Numeric";
    public decimal? TargetValue { get; set; }
    public decimal? MinValue { get; set; }
    public decimal? MaxValue { get; set; }
    public string? Unit { get; set; }
}

public class QualityTemplate
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Incoming (a material), InProcess (an operation) or Final (the finished item).</summary>
    public string InspectionType { get; set; } = "InProcess";
    public string Status { get; set; } = "Active";
    public int Version { get; set; }
    public int Parameters { get; set; }
    public List<QualityParam> Params { get; set; } = new();
}

public class QualityResult
{
    public string ParamName { get; set; } = "";
    public string ParamType { get; set; } = "Numeric";
    public decimal? TargetValue { get; set; }
    public decimal? MinValue { get; set; }
    public decimal? MaxValue { get; set; }
    public string? Unit { get; set; }
    public decimal? ActualValue { get; set; }
    public bool Passed { get; set; }
    public string? Remarks { get; set; }
}

public class QualityInspection
{
    public int Id { get; set; }
    public string Number => $"QI-{Id:D6}";
    public int TemplateId { get; set; }
    public string TemplateName { get; set; } = "";
    public string InspectionType { get; set; } = "";
    public int WorkOrderId { get; set; }
    public string WorkOrderNumber => $"WO-{WorkOrderId:D6}";
    public int? JobCardId { get; set; }
    public int? OperationRowId { get; set; }
    public string ItemCode { get; set; } = "";
    public decimal SampleQty { get; set; }
    public string Status { get; set; } = "Passed";
    public string InspectorName { get; set; } = "";
    public DateTime InspectedAt { get; set; }
    public string? Remarks { get; set; }
    public List<QualityResult> Results { get; set; } = new();
    /// <summary>The batches this inspection applies to, one line per batch (empty when the inspected thing is not batch tracked).</summary>
    public List<InspectionBatch> Batches { get; set; } = new();
}

public class InspectionBatch
{
    public string ItemCode { get; set; } = "";
    public string BatchNo { get; set; } = "";
    public string? Warehouse { get; set; }
    public decimal? InspectedQty { get; set; }
    public decimal? AcceptedQty { get; set; }
    public decimal? RejectedQty { get; set; }
}

public record InspectionBatchInput(string? ItemCode, string? BatchNo, string? Warehouse, decimal? InspectedQty, decimal? AcceptedQty, decimal? RejectedQty);

public record QualityParamInput(string? Name, string? ParamType, decimal? TargetValue, decimal? MinValue, decimal? MaxValue, string? Unit);
public record QualityTemplateInput(string? Code, string? Name, string? InspectionType, List<QualityParamInput>? Params, int Version);
public record QualityResultInput(int Position, decimal? ActualValue, bool? Passed, string? Remarks);
public record InspectionInput(string? RequestKey, int TemplateId, int? JobCardId, int? OperationRowId, string? ItemCode, decimal SampleQty, string? Remarks, List<QualityResultInput>? Results, List<InspectionBatchInput>? Batches = null);

/// <summary>
/// Quality templates and inspections. A numeric parameter passes when the measured value is inside its minimum and maximum (whichever are given);
/// a pass/fail parameter passes when the inspector says so. An inspection passes only when every parameter does. The result is worked out here, never taken from the client.
/// </summary>
public class QualityService
{
    private readonly IPortalConnectionFactory _portal;
    private readonly ICompanyConnectionFactory _sap;

    public QualityService(IPortalConnectionFactory portal, ICompanyConnectionFactory sap)
    {
        _portal = portal;
        _sap = sap;
    }

    private async Task<T> Run<T>(Func<IDbConnection, Task<T>> work)
    {
        try
        {
            using var db = _portal.CreateConnection();
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number == 208) { throw new PpcNotSetUpException("Quality inspections", "db/021_PpcMaterialsQuality.sql"); }
        catch (SqlException ex) when (ex.Number == 1205) { throw new PpcConflictException("The database was busy and nothing was saved. Try again."); }
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { throw new PpcConflictException("This code or request was already used."); }
    }

    private Task<T> Write<T>(string company, Func<IDbConnection, IDbTransaction, Task<T>> work) => Run(async db =>
    {
        db.Open();
        using var tx = db.BeginTransaction();
        await PpcLock.TakeAsync(db, tx, company);
        var result = await work(db, tx);
        tx.Commit();
        return result;
    });

    private static string? Text(string? value, string field, int max)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is null || text.Length <= max ? text : throw new ArgumentException($"{field} can be at most {max} characters.");
    }

    private static string D(decimal v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    // ================================================================ templates

    private static readonly string[] Types = { "Incoming", "InProcess", "Final" };

    public Task<PagedResult<QualityTemplate>> TemplatesAsync(string company, string? search, string? type, string? status, int page, int size) => Run(async db =>
    {
        page = Math.Clamp(page, 1, 100_000);
        size = Math.Clamp(size, 1, 200);
        var args = new { company, search = MasterDb.Like(search), type = string.IsNullOrWhiteSpace(type) ? null : type, status = string.IsNullOrWhiteSpace(status) ? null : status, skip = (page - 1) * size, size };
        const string where = "WHERE t.CompanyCode = @company AND (@type IS NULL OR t.InspectionType = @type) AND (@status IS NULL OR t.Status = @status) AND (@search IS NULL OR t.Code LIKE @search OR t.Name LIKE @search)";
        var total = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PpcQualityTemplates t {where}", args);
        var rows = await db.QueryAsync<QualityTemplate>($@"SELECT t.Id, t.Code, t.Name, t.InspectionType, t.Status, t.Version, (SELECT COUNT(*) FROM dbo.PpcQualityTemplateParams p WHERE p.TemplateId = t.Id) AS Parameters
            FROM dbo.PpcQualityTemplates t {where} ORDER BY t.Code OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", args);
        return new PagedResult<QualityTemplate> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    private static async Task<QualityTemplate> LoadTemplateAsync(IDbConnection db, IDbTransaction? tx, string company, int id)
    {
        var t = await db.QuerySingleOrDefaultAsync<QualityTemplate>("SELECT Id, Code, Name, InspectionType, Status, Version FROM dbo.PpcQualityTemplates WHERE CompanyCode = @company AND Id = @id", new { company, id }, tx)
                ?? throw new KeyNotFoundException("Quality template not found.");
        t.Params = (await db.QueryAsync<QualityParam>("SELECT Position, Name, ParamType, TargetValue, MinValue, MaxValue, Unit FROM dbo.PpcQualityTemplateParams WHERE TemplateId = @id ORDER BY Position", new { id }, tx)).ToList();
        t.Parameters = t.Params.Count;
        return t;
    }

    public Task<QualityTemplate> TemplateAsync(string company, int id) => Run(db => LoadTemplateAsync(db, null, company, id));

    private static List<QualityParam> CheckParams(List<QualityParamInput>? input)
    {
        if (input is null || input.Count == 0) throw new ArgumentException("A template needs at least one parameter.");
        if (input.Count > 100) throw new ArgumentException("A template can have at most 100 parameters.");
        var result = new List<QualityParam>();
        foreach (var (p, i) in input.Select((p, i) => (p, i)))
        {
            var name = Text(p.Name, "Parameter name", 100) ?? throw new ArgumentException("Every parameter needs a name.");
            if (result.Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException($"Parameter {name} is listed twice.");
            var type = p.ParamType is "Numeric" or "PassFail" ? p.ParamType : throw new ArgumentException($"{name}: the type must be Numeric or PassFail.");
            if (type == "PassFail" && (p.TargetValue is not null || p.MinValue is not null || p.MaxValue is not null)) throw new ArgumentException($"{name}: a pass/fail parameter has no target, minimum or maximum.");
            if (type == "Numeric")
            {
                if (p.MinValue is null && p.MaxValue is null) throw new ArgumentException($"{name}: give a minimum, a maximum or both.");
                if (p.MinValue > p.MaxValue) throw new ArgumentException($"{name}: the minimum is above the maximum.");
                if (p.TargetValue is decimal t && ((p.MinValue is decimal lo && t < lo) || (p.MaxValue is decimal hi && t > hi))) throw new ArgumentException($"{name}: the target is outside the minimum and maximum.");
            }
            result.Add(new QualityParam { Position = i + 1, Name = name, ParamType = type, TargetValue = p.TargetValue, MinValue = p.MinValue, MaxValue = p.MaxValue, Unit = Text(p.Unit, "Unit", 20) });
        }
        return result;
    }

    private static async Task SaveParamsAsync(IDbConnection db, IDbTransaction tx, int id, List<QualityParam> items)
    {
        await db.ExecuteAsync("DELETE FROM dbo.PpcQualityTemplateParams WHERE TemplateId = @id", new { id }, tx);
        foreach (var p in items)
            await db.ExecuteAsync("INSERT INTO dbo.PpcQualityTemplateParams (TemplateId, Position, Name, ParamType, TargetValue, MinValue, MaxValue, Unit) VALUES (@id, @Position, @Name, @ParamType, @TargetValue, @MinValue, @MaxValue, @Unit)",
                new { id, p.Position, p.Name, p.ParamType, p.TargetValue, p.MinValue, p.MaxValue, p.Unit }, tx);
    }

    public Task<QualityTemplate> CreateTemplateAsync(string company, QualityTemplateInput input, string user) => Write(company, async (db, tx) =>
    {
        var code = Text(input.Code, "Code", 20)?.ToUpperInvariant() ?? throw new ArgumentException("Give the template a code.");
        var name = Text(input.Name, "Name", 100) ?? throw new ArgumentException("Give the template a name.");
        var type = input.InspectionType is not null && Types.Contains(input.InspectionType) ? input.InspectionType : throw new ArgumentException("The inspection type must be Incoming, InProcess or Final.");
        var items = CheckParams(input.Params);
        var id = await db.ExecuteScalarAsync<int>("INSERT INTO dbo.PpcQualityTemplates (CompanyCode, Code, Name, InspectionType, Status, CreatedBy, UpdatedBy) VALUES (@company, @code, @name, @type, 'Active', @user, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
            new { company, code, name, type, user }, tx);
        await SaveParamsAsync(db, tx, id, items);
        await MasterDb.LogAsync(db, tx, company, "qualitytemplates", id, "Created", $"{code} {type}, {items.Count} parameters", user);
        return await LoadTemplateAsync(db, tx, company, id);
    });

    /// <summary>Inspections already made keep their own copy of the parameters, so a template can change without altering them.</summary>
    public Task<QualityTemplate> UpdateTemplateAsync(string company, int id, QualityTemplateInput input, string user) => Write(company, async (db, tx) =>
    {
        var name = Text(input.Name, "Name", 100) ?? throw new ArgumentException("Give the template a name.");
        var type = input.InspectionType is not null && Types.Contains(input.InspectionType) ? input.InspectionType : throw new ArgumentException("The inspection type must be Incoming, InProcess or Final.");
        var items = CheckParams(input.Params);
        if (await db.ExecuteAsync("UPDATE dbo.PpcQualityTemplates SET Name = @name, InspectionType = @type, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND Id = @id AND Version = @Version",
                new { name, type, user, company, id, input.Version }, tx) != 1) throw new PpcConflictException("This template was changed by someone else. Reload it.");
        await SaveParamsAsync(db, tx, id, items);
        await MasterDb.LogAsync(db, tx, company, "qualitytemplates", id, "Edited", $"{items.Count} parameters", user);
        return await LoadTemplateAsync(db, tx, company, id);
    });

    public Task<QualityTemplate> SetTemplateStatusAsync(string company, int id, string? to, int version, string user) => Write(company, async (db, tx) =>
    {
        if (to is not ("Active" or "Inactive")) throw new ArgumentException("The status must be Active or Inactive.");
        if (await db.ExecuteAsync("UPDATE dbo.PpcQualityTemplates SET Status = @to, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND Id = @id AND Version = @version", new { to, user, company, id, version }, tx) != 1)
            throw new PpcConflictException("This template was changed by someone else, or does not exist. Reload it.");
        await MasterDb.LogAsync(db, tx, company, "qualitytemplates", id, "Status", to, user);
        return await LoadTemplateAsync(db, tx, company, id);
    });

    // ================================================================ inspections

    private const string InspectionColumns = "i.Id, i.TemplateId, i.TemplateName, i.InspectionType, i.WorkOrderId, i.JobCardId, i.OperationRowId, i.ItemCode, i.SampleQty, i.Status, i.InspectorName, i.InspectedAt, i.Remarks";

    private static async Task<QualityInspection> LoadInspectionAsync(IDbConnection db, IDbTransaction? tx, string company, int id)
    {
        var i = await db.QuerySingleOrDefaultAsync<QualityInspection>($"SELECT {InspectionColumns} FROM dbo.PpcQualityInspections i WHERE i.CompanyCode = @company AND i.Id = @id", new { company, id }, tx)
                ?? throw new KeyNotFoundException("Inspection not found.");
        i.Results = (await db.QueryAsync<QualityResult>("SELECT ParamName, ParamType, TargetValue, MinValue, MaxValue, Unit, ActualValue, Passed, Remarks FROM dbo.PpcQualityResults WHERE InspectionId = @id ORDER BY Id", new { id }, tx)).ToList();
        try { i.Batches = (await db.QueryAsync<InspectionBatch>("SELECT ItemCode, BatchNo, Warehouse, InspectedQty, AcceptedQty, RejectedQty FROM dbo.PpcQualityInspectionBatches WHERE InspectionId = @id ORDER BY Id", new { id }, tx)).ToList(); }
        catch (SqlException ex) when (ex.Number == 208) { /* migration 038 is not applied: inspections have no batch lines yet */ }
        return i;
    }

    public Task<QualityInspection> InspectionAsync(string company, int id) => Run(db => LoadInspectionAsync(db, null, company, id));

    public Task<PagedResult<QualityInspection>> InspectionsAsync(string company, string? search, string? type, string? status, int? workOrderId, int page, int size) => Run(async db =>
    {
        page = Math.Clamp(page, 1, 100_000);
        size = Math.Clamp(size, 1, 200);
        var args = new { company, search = MasterDb.Like(search), type = string.IsNullOrWhiteSpace(type) ? null : type, status = string.IsNullOrWhiteSpace(status) ? null : status, workOrderId, skip = (page - 1) * size, size };
        const string where = "WHERE i.CompanyCode = @company AND (@type IS NULL OR i.InspectionType = @type) AND (@status IS NULL OR i.Status = @status) AND (@workOrderId IS NULL OR i.WorkOrderId = @workOrderId) AND (@search IS NULL OR i.ItemCode LIKE @search OR i.TemplateName LIKE @search OR i.InspectorName LIKE @search)";
        var total = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PpcQualityInspections i {where}", args);
        var rows = await db.QueryAsync<QualityInspection>($"SELECT {InspectionColumns} FROM dbo.PpcQualityInspections i {where} ORDER BY i.Id DESC OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", args);
        return new PagedResult<QualityInspection> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    public Task<QualityInspection> InspectAsync(string company, int workOrderId, InspectionInput input, string user)
    {
        var key = Text(input.RequestKey, "Request key", 40) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        if (input.SampleQty <= 0 || input.SampleQty > 1_000_000_000m || decimal.Round(input.SampleQty, 3) != input.SampleQty) throw new ArgumentException("The sample quantity must be above zero, with at most three decimals.");
        var remarks = Text(input.Remarks, "Remarks", 500);

        return Write(company, async (db, tx) =>
        {
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            var same = await db.QuerySingleOrDefaultAsync<(int Id, int WorkOrderId, int TemplateId)?>("SELECT Id, WorkOrderId, TemplateId FROM dbo.PpcQualityInspections WHERE CompanyCode = @company AND RequestKey = @key", new { company, key }, tx);
            if (same is { } s)
            {
                if (s.WorkOrderId == workOrderId && s.TemplateId == input.TemplateId) return await LoadInspectionAsync(db, tx, company, s.Id);
                throw new PpcConflictException("This request key was already used for a different inspection.");
            }
            if (order.Status is "Draft" or "Closed" or "Cancelled") throw new PpcConflictException($"Work order {order.Number} is {order.Status}; it cannot be inspected.");
            var template = await LoadTemplateAsync(db, tx, company, input.TemplateId);
            if (template.Status != "Active") throw new PpcConflictException($"Template {template.Code} is {template.Status}.");

            int? operationRow = input.OperationRowId;
            int? card = input.JobCardId;
            var item = order.ItemCode;
            if (card is int cardId)
            {
                var c = order.JobCards.FirstOrDefault(x => x.Id == cardId) ?? throw new ArgumentException("That job card does not belong to this work order.");
                if (operationRow is not null && operationRow != c.OperationRowId) throw new ArgumentException("That operation is not the operation of the job card.");
                operationRow = c.OperationRowId;
            }
            if (operationRow is int opId && order.Operations.All(o => o.Id != opId)) throw new ArgumentException("That operation does not belong to this work order.");
            switch (template.InspectionType)
            {
                case "InProcess":
                    if (operationRow is null) throw new ArgumentException("An in-process inspection is for an operation or a job card.");
                    break;
                case "Incoming":
                    item = Text(input.ItemCode, "Item", 50) ?? throw new ArgumentException("An incoming inspection is for a material: choose it.");
                    if (order.Materials.All(m => !string.Equals(m.ItemCode, item, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException($"{item} is not a material of {order.Number}.");
                    break;
                case "Final":
                    if (operationRow is not null || card is not null) throw new ArgumentException("A final inspection is for the finished item, not for an operation.");
                    break;
            }

            // the batches inspected: one line each, every one a batch that exists (SAP, read only, or one this work order moved or received)
            var batchLines = new List<InspectionBatchInput>();
            if (input.Batches is { Count: > 0 })
            {
                if (input.Batches.Count > 50) throw new ArgumentException("At most 50 batches can be listed on one inspection.");
                foreach (var b in input.Batches)
                {
                    var bItem = Text(b.ItemCode, "Batch item", 50) ?? item;
                    var bNo = Text(b.BatchNo, "Batch", 36) ?? throw new ArgumentException("Every batch line needs the batch number.");
                    if (template.InspectionType == "Final" && !string.Equals(bItem, order.ItemCode, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException($"A final inspection is of {order.ItemCode}, not {bItem}.");
                    if (template.InspectionType == "Incoming" && !string.Equals(bItem, item, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException($"This incoming inspection is of {item}, not {bItem}.");
                    if (template.InspectionType == "InProcess" && !string.Equals(bItem, order.ItemCode, StringComparison.OrdinalIgnoreCase) && order.Materials.All(m => !string.Equals(m.ItemCode, bItem, StringComparison.OrdinalIgnoreCase)))
                        throw new ArgumentException($"{bItem} is neither the product nor a material of {order.Number}.");
                    foreach (var (label, v) in new[] { ("Inspected", b.InspectedQty), ("Accepted", b.AcceptedQty), ("Rejected", b.RejectedQty) })
                        if (v is decimal d && (d < 0 || d > 1_000_000_000m || decimal.Round(d, 3) != d)) throw new ArgumentException($"{label} quantity of batch {bNo}: not negative, with at most three decimals.");
                    if (b.InspectedQty is decimal ins && (b.AcceptedQty ?? 0) + (b.RejectedQty ?? 0) > ins) throw new ArgumentException($"Batch {bNo}: accepted plus rejected is more than inspected.");
                    var known = false;
                    using (var sap = _sap.CreateConnection())
                        known = await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OBTN WHERE ItemCode = @bItem AND DistNumber = @bNo", new { bItem, bNo }) > 0;
                    if (!known)
                        known = await db.ExecuteScalarAsync<int>(@"SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND ItemCode = @bItem AND BatchNo = @bNo)
                            OR EXISTS (SELECT 1 FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND ItemCode = @bItem AND BatchNo = @bNo) THEN 1 ELSE 0 END", new { company, workOrderId, bItem, bNo }, tx) == 1;
                    if (!known) throw new ArgumentException($"There is no batch {bNo} of {bItem} in SAP or on {order.Number}.");
                    var whs = Text(b.Warehouse, "Batch warehouse", 20);
                    batchLines.Add(new InspectionBatchInput(bItem, bNo, whs, b.InspectedQty, b.AcceptedQty, b.RejectedQty));
                }
                var dup = batchLines.GroupBy(b => $"{b.ItemCode}|{b.BatchNo}".ToUpperInvariant()).FirstOrDefault(g => g.Count() > 1);
                if (dup is not null) throw new ArgumentException($"Batch {dup.First().BatchNo} is listed twice.");
            }

            var results = new List<QualityResult>();
            foreach (var p in template.Params)
            {
                var given = input.Results?.FirstOrDefault(r => r.Position == p.Position) ?? throw new ArgumentException($"Enter a result for {p.Name}.");
                bool passed;
                if (p.ParamType == "Numeric")
                {
                    var actual = given.ActualValue ?? throw new ArgumentException($"{p.Name}: enter the measured value.");
                    passed = (p.MinValue is null || actual >= p.MinValue) && (p.MaxValue is null || actual <= p.MaxValue);
                }
                else passed = given.Passed ?? throw new ArgumentException($"{p.Name}: say whether it passed.");
                results.Add(new QualityResult { ParamName = p.Name, ParamType = p.ParamType, TargetValue = p.TargetValue, MinValue = p.MinValue, MaxValue = p.MaxValue, Unit = p.Unit, ActualValue = p.ParamType == "Numeric" ? given.ActualValue : null, Passed = passed, Remarks = Text(given.Remarks, "Result remarks", 200) });
            }
            var status = results.All(r => r.Passed) ? "Passed" : "Failed";
            var id = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcQualityInspections (CompanyCode, RequestKey, TemplateId, TemplateName, InspectionType, WorkOrderId, JobCardId, OperationRowId, ItemCode, SampleQty, Status, InspectorName, Remarks)
                VALUES (@company, @key, @TemplateId, @TemplateName, @InspectionType, @workOrderId, @card, @operationRow, @item, @SampleQty, @status, @user, @remarks); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { company, key, template.Id, TemplateName = template.Name, template.InspectionType, workOrderId, card, operationRow, item, input.SampleQty, status, user, remarks, TemplateId = template.Id }, tx);
            foreach (var b in batchLines)
                await db.ExecuteAsync("INSERT INTO dbo.PpcQualityInspectionBatches (CompanyCode, InspectionId, ItemCode, BatchNo, Warehouse, InspectedQty, AcceptedQty, RejectedQty) VALUES (@company, @id, @ItemCode, @BatchNo, @Warehouse, @InspectedQty, @AcceptedQty, @RejectedQty)", new { company, id, b.ItemCode, b.BatchNo, b.Warehouse, b.InspectedQty, b.AcceptedQty, b.RejectedQty }, tx);
            foreach (var r in results)
                await db.ExecuteAsync("INSERT INTO dbo.PpcQualityResults (InspectionId, ParamName, ParamType, TargetValue, MinValue, MaxValue, Unit, ActualValue, Passed, Remarks) VALUES (@id, @ParamName, @ParamType, @TargetValue, @MinValue, @MaxValue, @Unit, @ActualValue, @Passed, @Remarks)",
                    new { id, r.ParamName, r.ParamType, r.TargetValue, r.MinValue, r.MaxValue, r.Unit, r.ActualValue, r.Passed, r.Remarks }, tx);
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "Inspection", $"QI-{id:D6} {template.Code} {template.InspectionType}: {status}{(batchLines.Count == 0 ? "" : "; batch " + string.Join(", ", batchLines.Select(b => b.BatchNo)))}", user);
            return await LoadInspectionAsync(db, tx, company, id);
        });
    }

    /// <summary>The newest inspection of an operation decides: a failed one must be followed by a passed one.</summary>
    public static async Task<string?> LatestForOperationAsync(IDbConnection db, IDbTransaction tx, string company, int workOrderId, int operationRowId) =>
        await db.QueryFirstOrDefaultAsync<string?>("SELECT TOP 1 Status FROM dbo.PpcQualityInspections WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND OperationRowId = @operationRowId ORDER BY Id DESC", new { company, workOrderId, operationRowId }, tx);
}
