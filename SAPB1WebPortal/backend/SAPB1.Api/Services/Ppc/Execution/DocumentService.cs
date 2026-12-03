using System.Data;
using System.Globalization;
using Dapper;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <summary>One field of a document header, already labelled and typed for display. Link is a portal route when the value is a document.</summary>
public record DocField(string Label, object? Value, string Type = "text", string? Link = null, string Group = "Details");
public record DocColumn(string Key, string Label, string Type = "text");
public record DocRelated(string Number, string Kind, string Link, string? Status = null);
public record DocEvent(DateTime At, string Who, string Action, string? Detail);

/// <summary>A read-only document for the common detail page: header fields, lines, related documents and its activity.</summary>
public class PpcDocument
{
    public string Kind { get; set; } = "";
    public string Number { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Title { get; set; }
    public string? ItemCode { get; set; }
    public string? ItemName { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? CreatedAt { get; set; }
    public int? WorkOrderId { get; set; }
    public List<DocField> Summary { get; set; } = new();
    public List<DocField> Fields { get; set; } = new();
    public List<DocColumn> LineColumns { get; set; } = new();
    public List<Dictionary<string, object?>> Lines { get; set; } = new();
    public List<DocRelated> Related { get; set; } = new();
    public List<DocEvent> Activity { get; set; } = new();
    public string? SapNote { get; set; }
}

/// <summary>
/// Loads any manufacturing document by kind and id for the shared document page, always within the caller's company.
/// Read only; every write still goes through the service that owns the document.
/// </summary>
public class DocumentService
{
    private readonly IPortalConnectionFactory _portal;
    public DocumentService(IPortalConnectionFactory portal) => _portal = portal;

    public static readonly string[] Kinds = { "material-request", "material-transfer", "scrap", "rework", "production-entry", "receipt", "inspection" };

    private static string N(string prefix, int id) => $"{prefix}-{id.ToString("D6", CultureInfo.InvariantCulture)}";
    private static Dictionary<string, object?> Row(object raw) => ((IDictionary<string, object>)raw).ToDictionary(kv => kv.Key, kv => kv.Value is DBNull ? null : kv.Value);

    public async Task<PpcDocument> GetAsync(string company, string kind, int id)
    {
        using var db = _portal.CreateConnection();
        var doc = kind switch
        {
            "material-request" => await MaterialRequestAsync(db, company, id),
            "material-transfer" => await TransferAsync(db, company, id),
            "scrap" => await ScrapAsync(db, company, id),
            "rework" => await ReworkAsync(db, company, id),
            "production-entry" => await ProductionEntryAsync(db, company, id),
            "receipt" => await ReceiptAsync(db, company, id),
            "inspection" => await InspectionAsync(db, company, id),
            _ => throw new KeyNotFoundException("Unknown document type.")
        } ?? throw new KeyNotFoundException("That document does not exist in this company.");

        if (doc.WorkOrderId is int wo)
        {
            var order = await db.QuerySingleOrDefaultAsync<(string ItemCode, string? ItemName, string Status, int? PlanId, int? MrpId, int? SalesOrderNum)>(
                "SELECT ItemCode, ItemName, Status, PlanId, MrpId, SalesOrderNum FROM dbo.PpcWorkOrders WHERE Id = @wo AND CompanyCode = @company", new { wo, company });
            if (order.ItemCode is not null)
            {
                doc.Related.Insert(0, new DocRelated(N("WO", wo), "Work order", $"/ppc/work-orders/{wo}", order.Status));
                if (order.PlanId is int p) doc.Related.Add(new DocRelated(N("PP", p), "Production plan", $"/ppc/plans/{p}"));
                if (order.MrpId is int m) doc.Related.Add(new DocRelated(N("MRP", m), "MRP", $"/ppc/mrp-runs/{m}"));
                if (order.SalesOrderNum is int so) doc.Related.Add(new DocRelated($"SO {so}", "SAP sales order", $"/ppc/sales-order/{so}"));
                doc.ItemCode ??= order.ItemCode;
                doc.ItemName ??= order.ItemName;
            }
            // the work order's audit entries that name this document
            var mentions = await db.QueryAsync<MasterAuditEntry>(
                "SELECT TOP 50 Action, Detail, ChangedBy, ChangedAt FROM dbo.PpcMasterAudit WHERE CompanyCode = @company AND Entity = 'workorders' AND RecordId = @wo AND Detail LIKE @like ORDER BY Id DESC",
                new { company, wo, like = $"%{doc.Number}%" });
            doc.Activity.AddRange(mentions.Select(a => new DocEvent(a.ChangedAt, a.ChangedBy, a.Action, a.Detail)));
        }
        doc.Activity = doc.Activity.OrderByDescending(a => a.At).ToList();
        return doc;
    }

    private static void Created(PpcDocument d, string? by, DateTime? at)
    {
        d.CreatedBy = by;
        d.CreatedAt = at;
        if (at is DateTime t && by is not null) d.Activity.Add(new DocEvent(t, by, "Created", null));
    }

    private static void Reversed(PpcDocument d, Dictionary<string, object?> r)
    {
        if (r.GetValueOrDefault("ReversedAt") is DateTime at)
        {
            d.Fields.Add(new DocField("Reversed at", at, "datetime", null, "Reversal"));
            d.Fields.Add(new DocField("Reversed by", r.GetValueOrDefault("ReversedBy"), "text", null, "Reversal"));
            d.Fields.Add(new DocField("Reversal reason", r.GetValueOrDefault("ReversalReason"), "text", null, "Reversal"));
            d.Activity.Add(new DocEvent(at, r.GetValueOrDefault("ReversedBy") as string ?? "", "Reversed", r.GetValueOrDefault("ReversalReason") as string));
        }
    }

    private static string? Wo(Dictionary<string, object?> r) => r.GetValueOrDefault("WorkOrderId") is int w ? $"/ppc/work-orders/{w}" : null;
    private static string? WoNum(Dictionary<string, object?> r) => r.GetValueOrDefault("WorkOrderId") is int w ? N("WO", w) : null;

    private async Task<PpcDocument?> MaterialRequestAsync(IDbConnection db, string company, int id)
    {
        var raw = await db.QuerySingleOrDefaultAsync("SELECT * FROM dbo.PpcJobCardMaterialRequests WHERE Id = @id AND CompanyCode = @company", new { id, company });
        if (raw is null) return null;
        var r = Row((object)raw);
        var d = new PpcDocument { Kind = "Material request", Number = N("MR", id), Status = (string)r["Status"]!, WorkOrderId = r["WorkOrderId"] as int? };
        Created(d, r["RequestedBy"] as string, r["CreatedAt"] as DateTime?);
        var card = (int)r["JobCardId"]!;
        d.Fields.AddRange(new[]
        {
            new DocField("Work order", WoNum(r), "doc", Wo(r)), new DocField("Job card", N("JC", card), "doc", $"/ppc/job-cards/{card}"),
            new DocField("Required by", r["RequiredBy"], "date"), new DocField("Requested by", r["RequestedBy"]), new DocField("Submitted at", r["SubmittedAt"], "datetime"),
            new DocField("Decided by", r["DecidedBy"], "text", null, "Decision"), new DocField("Decided at", r["DecidedAt"], "datetime", null, "Decision"),
            new DocField("Decision reason", r["DecisionReason"], "text", null, "Decision"), new DocField("Remarks", r["Remarks"], "text", null, "Remarks")
        });
        d.Related.Add(new DocRelated(N("JC", card), "Job card", $"/ppc/job-cards/{card}"));
        d.LineColumns = new() { new("ItemCode", "Material"), new("ItemName", "Name"), new("Uom", "UOM"), new("FromWarehouse", "Source warehouse"), new("RequestedQty", "Requested", "number"), new("ApprovedQty", "Approved", "number"), new("TransferredQty", "Transferred", "number") };
        d.Lines = (await db.QueryAsync(@"SELECT l.ItemCode, l.ItemName, l.Uom, l.FromWarehouse, l.RequestedQty, l.ApprovedQty,
                ISNULL((SELECT SUM(m.Quantity) FROM dbo.PpcMaterialMovements m JOIN dbo.PpcMaterialTransfers t ON t.Id = m.TransferId
                        WHERE t.MaterialRequestId = l.RequestId AND t.Status <> 'Reversed' AND m.Status <> 'Reversed' AND m.ItemCode = l.ItemCode), 0) AS TransferredQty
              FROM dbo.PpcJobCardMaterialRequestLines l WHERE l.RequestId = @id ORDER BY l.Id", new { id })).Select(x => Row((object)x)).ToList();
        foreach (var t in await db.QueryAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcMaterialTransfers WHERE CompanyCode = @company AND MaterialRequestId = @id ORDER BY Id", new { company, id }))
            d.Related.Add(new DocRelated(N("MT", t.Id), "Material transfer", $"/ppc/material-transfers/{t.Id}", t.Status));
        d.Summary = new()
        {
            new DocField("Lines", d.Lines.Count, "number"), new DocField("Requested", d.Lines.Sum(l => Convert.ToDecimal(l["RequestedQty"] ?? 0m)), "number"),
            new DocField("Approved", d.Lines.Sum(l => Convert.ToDecimal(l["ApprovedQty"] ?? 0m)), "number"), new DocField("Transferred", d.Lines.Sum(l => Convert.ToDecimal(l["TransferredQty"] ?? 0m)), "number")
        };
        return d;
    }

    private async Task<PpcDocument?> TransferAsync(IDbConnection db, string company, int id)
    {
        var raw = await db.QuerySingleOrDefaultAsync("SELECT * FROM dbo.PpcMaterialTransfers WHERE Id = @id AND CompanyCode = @company", new { id, company });
        if (raw is null) return null;
        var r = Row((object)raw);
        var d = new PpcDocument { Kind = "Material transfer", Number = N("MT", id), Status = (string)r["Status"]!, WorkOrderId = r["WorkOrderId"] as int? };
        Created(d, r["CreatedBy"] as string, r["CreatedAt"] as DateTime?);
        d.Fields.AddRange(new[]
        {
            new DocField("Work order", WoNum(r), "doc", Wo(r)), new DocField("Transfer date", r["TransferDate"], "date"), new DocField("To warehouse (WIP)", r["ToWarehouse"]),
            new DocField("Reference", r["ReferenceNo"]), new DocField("Excess reason", r["ExcessReason"]), new DocField("Remarks", r["Remarks"], "text", null, "Remarks"),
            new DocField("SAP status", r.GetValueOrDefault("SapStatus") ?? "NotPosted", "status", null, "SAP"), new DocField("SAP document", r.GetValueOrDefault("SapDocNum"), "text", null, "SAP"),
            new DocField("SAP message", r.GetValueOrDefault("SapError"), "text", null, "SAP")
        });
        if (r.GetValueOrDefault("JobCardId") is int jc)
        {
            d.Fields.Insert(1, new DocField("Job card", N("JC", jc), "doc", $"/ppc/job-cards/{jc}"));
            d.Related.Add(new DocRelated(N("JC", jc), "Job card", $"/ppc/job-cards/{jc}"));
        }
        if (r.GetValueOrDefault("MaterialRequestId") is int mr)
        {
            d.Fields.Insert(1, new DocField("Material request", N("MR", mr), "doc", $"/ppc/material-requests/{mr}"));
            d.Related.Add(new DocRelated(N("MR", mr), "Material request", $"/ppc/material-requests/{mr}"));
        }
        Reversed(d, r);
        d.LineColumns = new() { new("ItemCode", "Material"), new("ItemName", "Name"), new("Uom", "UOM"), new("FromWarehouse", "From"), new("ToWarehouse", "To"), new("BatchNo", "Batch"), new("Quantity", "Quantity", "number"), new("Status", "Status", "status") };
        d.Lines = (await db.QueryAsync("SELECT ItemCode, ItemName, Uom, FromWarehouse, ToWarehouse, BatchNo, Quantity, Status FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND TransferId = @id ORDER BY Id", new { company, id }))
            .Select(x => Row((object)x)).ToList();
        d.Summary = new() { new DocField("Lines", d.Lines.Count, "number"), new DocField("Quantity", d.Lines.Sum(l => Convert.ToDecimal(l["Quantity"] ?? 0m)), "number"), new DocField("To", r["ToWarehouse"]) };
        d.SapNote = (r.GetValueOrDefault("SapStatus") as string) == "Posted" ? null : "Portal only – not posted to SAP.";
        return d;
    }

    private async Task<PpcDocument?> ScrapAsync(IDbConnection db, string company, int id)
    {
        var raw = await db.QuerySingleOrDefaultAsync("SELECT * FROM dbo.PpcScrapEntries WHERE Id = @id AND CompanyCode = @company", new { id, company });
        if (raw is null) return null;
        var r = Row((object)raw);
        var d = new PpcDocument { Kind = "Scrap entry", Number = N("SE", id), Status = (string)r["Status"]!, WorkOrderId = r["WorkOrderId"] as int?, ItemCode = r["ItemCode"] as string };
        Created(d, r["CreatedBy"] as string, r["CreatedAt"] as DateTime?);
        d.Fields.AddRange(new[]
        {
            new DocField("Work order", WoNum(r), "doc", Wo(r)), new DocField("Kind", r["Kind"]), new DocField("Item", r["ItemCode"]), new DocField("Scrap date", r["ScrapDate"], "date"),
            new DocField("Warehouse", r["Warehouse"]), new DocField("Reason", r["Reason"]), new DocField("SAP status", r["SapStatus"], "status", null, "SAP")
        });
        Reversed(d, r);
        d.Summary = new() { new DocField("Quantity", r["Quantity"], "number"), new DocField("Value", r["Amount"], "money") };
        d.SapNote = "Portal only – not posted to SAP.";
        return d;
    }

    private async Task<PpcDocument?> ReworkAsync(IDbConnection db, string company, int id)
    {
        var raw = await db.QuerySingleOrDefaultAsync("SELECT * FROM dbo.PpcReworkOrders WHERE Id = @id AND CompanyCode = @company", new { id, company });
        if (raw is null) return null;
        var r = Row((object)raw);
        var d = new PpcDocument { Kind = "Rework order", Number = N("RW", id), Status = (string)r["Status"]!, WorkOrderId = r["WorkOrderId"] as int?, ItemCode = r["ItemCode"] as string };
        Created(d, r["CreatedBy"] as string, r["CreatedAt"] as DateTime?);
        d.Fields.AddRange(new[]
        {
            new DocField("Work order", WoNum(r), "doc", Wo(r)), new DocField("Item", r["ItemCode"]), new DocField("Reason", r["Reason"]), new DocField("Instructions", r["Instructions"], "text", null, "Remarks"),
            new DocField("Completed at", r["CompletedAt"], "datetime"), new DocField("Last changed by", r["UpdatedBy"])
        });
        if (r["CompletedAt"] is DateTime done) d.Activity.Add(new DocEvent(done, r["UpdatedBy"] as string ?? "", "Completed", null));
        var units = Convert.ToDecimal(r["Quantity"]);
        var good = Convert.ToDecimal(r["GoodQty"]);
        var scrap = Convert.ToDecimal(r["ScrapQty"]);
        d.Summary = new() { new DocField("Units", units, "number"), new DocField("Recovered", good, "number"), new DocField("Scrapped", scrap, "number"), new DocField("Open", Math.Max(0, units - good - scrap), "number") };
        foreach (var fg in await db.QueryAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND ReworkId = @id", new { company, id }))
            d.Related.Add(new DocRelated(N("FG", fg.Id), "Finished goods receipt", $"/ppc/finished-goods/{fg.Id}", fg.Status));
        return d;
    }

    private async Task<PpcDocument?> ProductionEntryAsync(IDbConnection db, string company, int id)
    {
        var raw = await db.QuerySingleOrDefaultAsync(@"SELECT r.*, o.Sequence, o.OperationName, o.SetupMinutes, o.RunMinutes, o.BatchSize, o.HourRate, w.ItemCode, w.ItemName, w.Quantity AS PlannedQty
            FROM dbo.PpcProductionReports r JOIN dbo.PpcWorkOrders w ON w.Id = r.WorkOrderId LEFT JOIN dbo.PpcWorkOrderOperations o ON o.Id = r.OperationRowId
            WHERE r.Id = @id AND r.CompanyCode = @company", new { id, company });
        if (raw is null) return null;
        var r = Row((object)raw);
        var d = new PpcDocument { Kind = "Production entry", Number = N("PE", id), Status = r["ReversedAt"] is null ? "Posted" : "Reversed", WorkOrderId = r["WorkOrderId"] as int?, ItemCode = r["ItemCode"] as string, ItemName = r["ItemName"] as string };
        Created(d, r["ReportedBy"] as string, r["ReportedAt"] as DateTime?);
        d.Fields.AddRange(new[]
        {
            new DocField("Work order", WoNum(r), "doc", Wo(r)), new DocField("Production date", r["ProductionDate"], "date"),
            new DocField("Operation", r["Sequence"] is int s ? $"{s} {r["OperationName"]}" : "Final (work order)"), new DocField("Operator", r["OperatorName"]), new DocField("Shift", r.GetValueOrDefault("Shift")),
            new DocField("Rejection reason", r.GetValueOrDefault("RejectionReason")), new DocField("Remarks", r["Remarks"], "text", null, "Remarks")
        });
        if (r["JobCardId"] is int jc)
        {
            d.Fields.Insert(1, new DocField("Job card", N("JC", jc), "doc", $"/ppc/job-cards/{jc}"));
            d.Related.Add(new DocRelated(N("JC", jc), "Job card", $"/ppc/job-cards/{jc}"));
        }
        Reversed(d, r);
        var good = Convert.ToDecimal(r["GoodQty"]);
        var rejected = Convert.ToDecimal(r["RejectedQty"]);
        var produced = good + rejected;
        // cost of this entry from the work order's saved BOM copy: material per unit times produced units; operation time of this step for the produced units
        var materialPerUnit = await db.ExecuteScalarAsync<decimal?>("SELECT SUM(PerUnit * Rate * (1 + ScrapPercent / 100.0)) FROM dbo.PpcWorkOrderMaterials WHERE WorkOrderId = @wo", new { wo = r["WorkOrderId"] }) ?? 0m;
        decimal? operationCost = null;
        if (r["HourRate"] is decimal rate && rate > 0)
        {
            var batch = Convert.ToDecimal(r["BatchSize"] ?? 1m);
            var minutes = Convert.ToDecimal(r["RunMinutes"] ?? 0m) * (batch <= 1 ? produced : Math.Ceiling(produced / batch));
            operationCost = decimal.Round(minutes / 60m * rate, 2);
        }
        var material = r["Sequence"] is null || r["OperationRowId"] is null ? decimal.Round(materialPerUnit * produced, 2) : 0m;
        d.Summary = new()
        {
            new DocField("Produced", produced, "number"), new DocField("Accepted", good, "number"), new DocField("Rejected", rejected, "number"), new DocField("Scrap", r.GetValueOrDefault("ScrapQty") ?? 0m, "number"),
            new DocField("Material cost", material, "money"), new DocField("Operation cost", operationCost, "money"),
            new DocField("Total cost", material + (operationCost ?? 0m), "money"), new DocField("Cost per good unit", good == 0 ? null : decimal.Round((material + (operationCost ?? 0m)) / good, 4), "money")
        };
        d.SapNote = "Portal estimate from the work order's BOM copy and workstation rates – not a SAP valuation.";
        foreach (var fg in await db.QueryAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND ReportId = @id", new { company, id }))
            d.Related.Add(new DocRelated(N("FG", fg.Id), "Finished goods receipt", $"/ppc/finished-goods/{fg.Id}", fg.Status));
        return d;
    }

    private async Task<PpcDocument?> ReceiptAsync(IDbConnection db, string company, int id)
    {
        var raw = await db.QuerySingleOrDefaultAsync("SELECT * FROM dbo.PpcFinishedGoodsReceipts WHERE Id = @id AND CompanyCode = @company", new { id, company });
        if (raw is null) return null;
        var r = Row((object)raw);
        var d = new PpcDocument { Kind = "Finished goods receipt", Number = N("FG", id), Status = (string)r["Status"]!, WorkOrderId = r["WorkOrderId"] as int?, ItemCode = r["ItemCode"] as string };
        Created(d, r["CreatedBy"] as string, r["CreatedAt"] as DateTime?);
        d.Fields.AddRange(new[]
        {
            new DocField("Work order", WoNum(r), "doc", Wo(r)), new DocField("Receipt date", r["ReceiptDate"], "date"), new DocField("Warehouse", r["Warehouse"]), new DocField("Batch", r["BatchNo"]),
            new DocField("Quality status", r["QualityStatus"], "status"), new DocField("SAP status", r["SapStatus"], "status", null, "SAP")
        });
        if (r["ReportId"] is int pe) { d.Fields.Insert(1, new DocField("Production entry", N("PE", pe), "doc", $"/ppc/production-entries/{pe}")); d.Related.Add(new DocRelated(N("PE", pe), "Production entry", $"/ppc/production-entries/{pe}")); }
        if (r["ReworkId"] is int rw) { d.Fields.Insert(1, new DocField("Rework order", N("RW", rw), "doc", $"/ppc/quality/rework/{rw}")); d.Related.Add(new DocRelated(N("RW", rw), "Rework order", $"/ppc/quality/rework/{rw}")); }
        Reversed(d, r);
        d.Summary = new() { new DocField("Quantity", r["Quantity"], "number"), new DocField("Unit cost", r["UnitCost"], "money"), new DocField("Total cost", r["TotalCost"], "money") };
        d.SapNote = "Portal only – not posted to SAP. The cost is a portal estimate, not a SAP valuation.";
        return d;
    }

    private async Task<PpcDocument?> InspectionAsync(IDbConnection db, string company, int id)
    {
        var raw = await db.QuerySingleOrDefaultAsync("SELECT * FROM dbo.PpcQualityInspections WHERE Id = @id AND CompanyCode = @company", new { id, company });
        if (raw is null) return null;
        var r = Row((object)raw);
        var d = new PpcDocument { Kind = "Quality inspection", Number = N("QI", id), Status = (string)r["Status"]!, WorkOrderId = r["WorkOrderId"] as int?, ItemCode = r["ItemCode"] as string };
        Created(d, r["InspectorName"] as string, r["InspectedAt"] as DateTime?);
        d.Fields.AddRange(new[]
        {
            new DocField("Work order", WoNum(r), "doc", Wo(r)), new DocField("Template", r["TemplateName"]), new DocField("Inspection type", r["InspectionType"]), new DocField("Item", r["ItemCode"]),
            new DocField("Inspector", r["InspectorName"]), new DocField("Inspected at", r["InspectedAt"], "datetime"), new DocField("Remarks", r["Remarks"], "text", null, "Remarks")
        });
        if (r["JobCardId"] is int jc) { d.Fields.Insert(1, new DocField("Job card", N("JC", jc), "doc", $"/ppc/job-cards/{jc}")); d.Related.Add(new DocRelated(N("JC", jc), "Job card", $"/ppc/job-cards/{jc}")); }
        d.LineColumns = new() { new("ParamName", "Parameter"), new("Target", "Target", "number"), new("MinValue", "Min", "number"), new("MaxValue", "Max", "number"), new("ActualValue", "Actual", "number"), new("Unit", "Unit"), new("Result", "Result", "status") };
        d.Lines = (await db.QueryAsync(@"SELECT r.ParamName, r.TargetValue AS Target, r.MinValue, r.MaxValue, r.ActualValue, r.Unit, CASE WHEN r.Passed = 1 THEN 'Passed' ELSE 'Failed' END AS Result
              FROM dbo.PpcQualityResults r WHERE r.InspectionId = @id ORDER BY r.Id", new { id })).Select(x => Row((object)x)).ToList();
        d.Summary = new() { new DocField("Sample", r["SampleQty"], "number"), new DocField("Parameters", d.Lines.Count, "number"), new DocField("Failed", d.Lines.Count(l => (string?)l["Result"] == "Failed"), "number") };
        return d;
    }
}
