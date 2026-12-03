using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Mrp;

public class PortalPurchaseRequest
{
    public int Id { get; set; }
    public string Number => $"PRQ-{Id:D6}";
    public string Status { get; set; } = "";
    public string Source { get; set; } = "";
    public string? SupplierCode { get; set; }
    public string? SupplierName { get; set; }
    public string? Currency { get; set; }
    public string? Warehouse { get; set; }
    public DateTime RequiredDate { get; set; }
    public int? MrpId { get; set; }
    public int? MrpVersionNo { get; set; }
    public int? SoDocEntry { get; set; }
    public int? SoDocNum { get; set; }
    public string? CustomerName { get; set; }
    public string? Remarks { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? DecisionComment { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
    public int Version { get; set; }
    public int LineCount { get; set; }
    public decimal TotalQty { get; set; }
    public decimal? TotalValue { get; set; }
    public int MissingSuppliers { get; set; }
    public List<PortalPurchaseLine> Lines { get; set; } = new();
    public List<PortalPurchaseOrder> Orders { get; set; } = new();
    public List<MasterAuditEntry> History { get; set; } = new();
}

public class PortalPurchaseLine
{
    public int Id { get; set; }
    public int LineNumber { get; set; }
    public string? SourceRef { get; set; }
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public decimal Quantity { get; set; }
    public string? SupplierCode { get; set; }
    public string? SupplierName { get; set; }
    public string? SupplierItemCode { get; set; }
    public string? PurchaseUom { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    public string Warehouse { get; set; } = "";
    public DateTime RequiredDate { get; set; }
    public int? MrpId { get; set; }
    public int? MrpVersionNo { get; set; }
    public int? RequirementId { get; set; }
    public int? SoDocEntry { get; set; }
    public int? SoDocNum { get; set; }
    public int? SoLineNum { get; set; }
    public int? RequestId { get; set; }
    public int? RequestLineId { get; set; }
    public int? OrderId { get; set; }
    public decimal? Amount => Price is decimal p ? Math.Round(p * Quantity, 2) : null;
}

public class PortalPurchaseOrder
{
    public int Id { get; set; }
    public string Number => $"PPO-{Id:D6}";
    public string Status { get; set; } = "";
    public int RequestId { get; set; }
    public string RequestNumber => $"PRQ-{RequestId:D6}";
    public string SupplierCode { get; set; } = "";
    public string? SupplierName { get; set; }
    public string? Currency { get; set; }
    public string? Warehouse { get; set; }
    public DateTime RequiredDate { get; set; }
    public int? MrpId { get; set; }
    public int? MrpVersionNo { get; set; }
    public int? SoDocEntry { get; set; }
    public int? SoDocNum { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public int Version { get; set; }
    public int LineCount { get; set; }
    public decimal TotalQty { get; set; }
    public decimal? TotalValue { get; set; }
    public List<PortalPurchaseLine> Lines { get; set; } = new();
    public List<MasterAuditEntry> History { get; set; } = new();
}

public record PurchaseRequestDecision(int Version, string? Comment);
public record PurchaseLineSupplier(string? SupplierCode, decimal? Price, string? Currency, int Version);
public record PurchaseGrouping(bool GroupByRequiredDate, bool GroupByWarehouse);

/// <summary>
/// The portal's purchase requests and purchase orders. Requests come from approved MRP buy quantities; a purchase manager reviews and approves
/// them; only an approved request is converted into draft purchase orders, one per supplier and currency. Everything stays in the portal
/// database: no SAP document is created and no SAP table is written.
/// </summary>
public class PurchaseRequestService
{
    private readonly IPortalConnectionFactory _portal;
    private readonly ICompanyConnectionFactory _sap;

    public PurchaseRequestService(IPortalConnectionFactory portal, ICompanyConnectionFactory sap)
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
        catch (SqlException ex) when (ex.Number is 208 or 207)
        {
            throw new PpcNotSetUpException("Portal purchase requests", "db/028_PpcMrpItemDecisions.sql");
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            throw new PpcConflictException("This was already done.");
        }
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

    private static Task LogAsync(IDbConnection db, IDbTransaction tx, string company, string entity, int id, string action, string? detail, string user) =>
        db.ExecuteAsync("INSERT INTO dbo.PpcPurchaseHistory (CompanyCode, Entity, RecordId, Action, Detail, ChangedBy) VALUES (@company, @entity, @id, @action, @detail, @user)",
            new { company, entity, id, action, detail = detail is { Length: > 500 } ? detail[..500] : detail, user }, tx);

    private const string RequestSummary = @"SELECT r.*, (SELECT COUNT(*) FROM dbo.PpcPurchaseRequestLines l WHERE l.RequestId = r.Id) AS LineCount,
        (SELECT ISNULL(SUM(l.Quantity), 0) FROM dbo.PpcPurchaseRequestLines l WHERE l.RequestId = r.Id) AS TotalQty,
        (SELECT CASE WHEN COUNT(*) = COUNT(l.Price) THEN SUM(ROUND(l.Price * l.Quantity, 2)) END FROM dbo.PpcPurchaseRequestLines l WHERE l.RequestId = r.Id) AS TotalValue,
        (SELECT COUNT(*) FROM dbo.PpcPurchaseRequestLines l WHERE l.RequestId = r.Id AND l.SupplierCode IS NULL) AS MissingSuppliers
        FROM dbo.PpcPurchaseRequests r";

    private const string OrderSummary = @"SELECT o.*, (SELECT COUNT(*) FROM dbo.PpcPurchaseOrderLines l WHERE l.OrderId = o.Id) AS LineCount,
        (SELECT ISNULL(SUM(l.Quantity), 0) FROM dbo.PpcPurchaseOrderLines l WHERE l.OrderId = o.Id) AS TotalQty,
        (SELECT CASE WHEN COUNT(*) = COUNT(l.Price) THEN SUM(ROUND(l.Price * l.Quantity, 2)) END FROM dbo.PpcPurchaseOrderLines l WHERE l.OrderId = o.Id) AS TotalValue
        FROM dbo.PpcPurchaseOrders o";

    public Task<PagedResult<PortalPurchaseRequest>> ListRequestsAsync(string company, string? status, string? search, int? mrpId, int page, int pageSize) => Run(async db =>
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var like = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%";
        var where = @" WHERE r.CompanyCode = @company AND (@status IS NULL OR r.Status = @status) AND (@mrpId IS NULL OR r.MrpId = @mrpId)
            AND (@like IS NULL OR r.SupplierCode LIKE @like OR r.SupplierName LIKE @like OR CAST(r.SoDocNum AS NVARCHAR(20)) LIKE @like OR r.CustomerName LIKE @like
                 OR EXISTS (SELECT 1 FROM dbo.PpcPurchaseRequestLines l WHERE l.RequestId = r.Id AND l.ItemCode LIKE @like)
                 OR 'PRQ-' + RIGHT('000000' + CAST(r.Id AS NVARCHAR(10)), 6) LIKE @like)";
        var args = new { company, status = string.IsNullOrWhiteSpace(status) ? null : status, mrpId, like, skip = (page - 1) * pageSize, pageSize };
        var total = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcPurchaseRequests r" + where, args);
        var items = (await db.QueryAsync<PortalPurchaseRequest>(RequestSummary + where + " ORDER BY r.Id DESC OFFSET @skip ROWS FETCH NEXT @pageSize ROWS ONLY", args)).ToList();
        return new PagedResult<PortalPurchaseRequest> { Items = items, TotalCount = total, Page = page, PageSize = pageSize };
    });

    public Task<PortalPurchaseRequest> GetRequestAsync(string company, int id) => Run(db => RequestAsync(db, null, company, id));

    private static async Task<PortalPurchaseRequest> RequestAsync(IDbConnection db, IDbTransaction? tx, string company, int id)
    {
        var r = await db.QuerySingleOrDefaultAsync<PortalPurchaseRequest>(RequestSummary + " WHERE r.CompanyCode = @company AND r.Id = @id", new { company, id }, tx)
                ?? throw new KeyNotFoundException("Purchase request not found.");
        r.Lines = (await db.QueryAsync<PortalPurchaseLine>(@"SELECT l.*, l.RequestId, (SELECT TOP 1 ol.OrderId FROM dbo.PpcPurchaseOrderLines ol WHERE ol.RequestLineId = l.Id) AS OrderId
            FROM dbo.PpcPurchaseRequestLines l WHERE l.RequestId = @id ORDER BY l.LineNumber", new { id }, tx)).ToList();
        r.Orders = (await db.QueryAsync<PortalPurchaseOrder>(OrderSummary + " WHERE o.CompanyCode = @company AND o.RequestId = @id ORDER BY o.Id", new { company, id }, tx)).ToList();
        r.History = (await db.QueryAsync<MasterAuditEntry>("SELECT Action, Detail, ChangedBy, ChangedAt FROM dbo.PpcPurchaseHistory WHERE CompanyCode = @company AND Entity = 'request' AND RecordId = @id ORDER BY Id DESC",
            new { company, id }, tx)).ToList();
        return r;
    }

    /// <summary>The purchase manager sets or changes the supplier of a line while the request is a draft. Lines of different suppliers are split into separate orders on conversion.</summary>
    public async Task<PortalPurchaseRequest> SetLineSupplierAsync(string company, int id, int lineId, PurchaseLineSupplier input, string user)
    {
        var supplier = string.IsNullOrWhiteSpace(input.SupplierCode) ? throw new ArgumentException("Choose the supplier.") : input.SupplierCode.Trim();
        if (input.Price is < 0) throw new ArgumentException("The price cannot be negative.");
        var currency = string.IsNullOrWhiteSpace(input.Currency) ? null : input.Currency.Trim().ToUpperInvariant();
        if (currency is { Length: > 3 }) throw new ArgumentException("The currency is a three-letter code.");
        if (input.Price is not null && currency is null) throw new ArgumentException("Give the currency of the price.");
        (string Code, string? Name) found;
        using (var sap = _sap.CreateConnection())
            found = await sap.QuerySingleOrDefaultAsync<(string, string?)?>("SELECT CardCode, CardName FROM OCRD WHERE CardCode = @supplier", new { supplier })
                    ?? throw new ArgumentException($"Supplier {supplier} does not exist in SAP.");
        return await Write(company, async (db, tx) =>
        {
            var r = await RequestAsync(db, tx, company, id);
            if (r.Version != input.Version) throw new PpcConflictException($"{r.Number} was changed by someone else. Reload it.");
            if (r.Status != "Draft") throw new PpcConflictException($"{r.Number} is {r.Status}; only a draft request can be changed.");
            var line = r.Lines.FirstOrDefault(l => l.Id == lineId) ?? throw new KeyNotFoundException("That line is not on the request.");
            var known = await db.QueryFirstOrDefaultAsync<ItemSupplier>("SELECT * FROM dbo.PpcItemSuppliers WHERE CompanyCode = @company AND ItemCode = @ItemCode AND SupplierCode = @supplier",
                new { company, line.ItemCode, supplier = found.Code }, tx);
            await db.ExecuteAsync(@"UPDATE dbo.PpcPurchaseRequestLines SET SupplierCode = @code, SupplierName = @name, SupplierItemCode = @sic, PurchaseUom = @uom, Price = @price, Currency = @currency WHERE Id = @lineId",
                new { code = found.Code, name = known?.SupplierName ?? found.Name, sic = known?.SupplierItemCode, uom = known?.PurchaseUom, price = input.Price ?? known?.Price, currency = currency ?? known?.Currency, lineId }, tx);
            await db.ExecuteAsync("UPDATE dbo.PpcPurchaseRequests SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { user, id }, tx);
            await LogAsync(db, tx, company, "request", id, "Supplier set", $"Line {line.LineNumber} {line.ItemCode}: {line.SupplierCode ?? "none"} -> {found.Code}", user);
            return await RequestAsync(db, tx, company, id);
        });
    }

    /// <summary>The purchase manager's decision: Draft -> Approved or Rejected (with a reason).</summary>
    public async Task<PortalPurchaseRequest> DecideAsync(string company, int id, string to, PurchaseRequestDecision input, string user)
    {
        if (to is not ("Approved" or "Rejected")) throw new ArgumentException("Approve or reject the request.");
        var comment = string.IsNullOrWhiteSpace(input.Comment) ? null : input.Comment.Trim();
        if (comment is { Length: > 500 }) throw new ArgumentException("The comment can be at most 500 characters.");
        if (to == "Rejected" && comment is null) throw new ArgumentException("Give the reason for rejecting.");
        return await Write(company, async (db, tx) =>
        {
            var r = await RequestAsync(db, tx, company, id);
            if (r.Version != input.Version) throw new PpcConflictException($"{r.Number} was changed by someone else. Reload it.");
            if (r.Status != "Draft") throw new PpcConflictException($"{r.Number} is {r.Status}; only a draft request can be approved or rejected.");
            await db.ExecuteAsync(@"UPDATE dbo.PpcPurchaseRequests SET Status = @to, DecidedBy = @user, DecidedAt = SYSUTCDATETIME(), DecisionComment = @comment, Version = Version + 1,
                UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { to, user, comment, id }, tx);
            await LogAsync(db, tx, company, "request", id, to, comment, user);
            if (r.MrpId is int mrp) await MasterDb.LogAsync(db, tx, company, "mrp", mrp, $"Purchase request {to.ToLowerInvariant()}", $"{r.Number} by {user}{(comment is null ? "" : ": " + comment)}", user);
            return await RequestAsync(db, tx, company, id);
        });
    }

    /// <summary>
    /// An approved request becomes draft portal purchase orders: one per supplier and currency, every line keeping its MRP, version and sales order
    /// references. Converting again creates nothing new. Every line needs a supplier. Nothing is sent to SAP.
    /// </summary>
    public Task<PortalPurchaseRequest> ConvertAsync(string company, int id, PurchaseRequestDecision input, string user) => Write(company, async (db, tx) =>
    {
        var r = await RequestAsync(db, tx, company, id);
        if (r.Status == "Converted") return r;   // a retry: the orders exist
        if (r.Version != input.Version) throw new PpcConflictException($"{r.Number} was changed by someone else. Reload it.");
        if (r.Status != "Approved") throw new PpcConflictException($"{r.Number} is {r.Status}; only an approved request becomes a purchase order.");
        if (r.Lines.Where(l => l.SupplierCode is null).Select(l => l.ItemCode).ToList() is { Count: > 0 } missing)
            throw new PpcConflictException($"Choose a supplier for {string.Join(", ", missing)} before converting {r.Number}.");
        var made = new List<string>();
        foreach (var g in r.Lines.GroupBy(l => (l.SupplierCode!, l.Currency)))
        {
            var orderId = await db.ExecuteScalarAsync<int?>("SELECT Id FROM dbo.PpcPurchaseOrders WHERE RequestId = @id AND SupplierCode = @s", new { id, s = g.Key.Item1 }, tx);
            if (orderId is null)
            {
                orderId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcPurchaseOrders (CompanyCode, Status, RequestId, SupplierCode, SupplierName, Currency, Warehouse, RequiredDate, MrpId, MrpVersionNo, SoDocEntry, SoDocNum, CreatedBy)
                    VALUES (@company, 'Draft', @id, @s, @name, @c, @wh, @date, @MrpId, @MrpVersionNo, @SoDocEntry, @SoDocNum, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                    new { company, id, s = g.Key.Item1, name = g.First().SupplierName, c = g.Key.Currency, wh = g.Select(l => l.Warehouse).Distinct().Count() == 1 ? g.First().Warehouse : null,
                        date = g.Min(l => l.RequiredDate), r.MrpId, r.MrpVersionNo, r.SoDocEntry, r.SoDocNum, user }, tx);
                await LogAsync(db, tx, company, "order", orderId.Value, "Created", $"From approved {r.Number}", user);
                made.Add($"PPO-{orderId:D6}");
            }
            var n = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcPurchaseOrderLines WHERE OrderId = @orderId", new { orderId }, tx);
            foreach (var l in g.OrderBy(l => l.LineNumber))
                await db.ExecuteAsync(@"IF NOT EXISTS (SELECT 1 FROM dbo.PpcPurchaseOrderLines WHERE RequestLineId = @Id)
                    INSERT INTO dbo.PpcPurchaseOrderLines (OrderId, LineNumber, RequestLineId, ItemCode, ItemName, Uom, Quantity, SupplierItemCode, PurchaseUom, Price, Currency, Warehouse, RequiredDate,
                        MrpId, MrpVersionNo, RequirementId, SoDocEntry, SoDocNum, SoLineNum)
                    VALUES (@orderId, @no, @Id, @ItemCode, @ItemName, @Uom, @Quantity, @SupplierItemCode, @PurchaseUom, @Price, @Currency, @Warehouse, @RequiredDate, @MrpId, @MrpVersionNo, @RequirementId,
                        @SoDocEntry, @SoDocNum, @SoLineNum)",
                    new { orderId, no = ++n, l.Id, l.ItemCode, l.ItemName, l.Uom, l.Quantity, l.SupplierItemCode, l.PurchaseUom, l.Price, l.Currency, l.Warehouse, l.RequiredDate, l.MrpId, l.MrpVersionNo,
                        l.RequirementId, l.SoDocEntry, l.SoDocNum, l.SoLineNum }, tx);
        }
        await db.ExecuteAsync("UPDATE dbo.PpcPurchaseRequests SET Status = 'Converted', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { user, id }, tx);
        await LogAsync(db, tx, company, "request", id, "Converted", $"Draft purchase order(s) {string.Join(", ", made)}; nothing is sent to SAP", user);
        if (r.MrpId is int mrp) await MasterDb.LogAsync(db, tx, company, "mrp", mrp, "Purchase order drafted", $"{r.Number} -> {string.Join(", ", made)}", user);
        return await RequestAsync(db, tx, company, id);
    });

    public Task<PagedResult<PortalPurchaseOrder>> ListOrdersAsync(string company, string? search, int? mrpId, int page, int pageSize) => Run(async db =>
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var like = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%";
        var where = @" WHERE o.CompanyCode = @company AND (@mrpId IS NULL OR o.MrpId = @mrpId)
            AND (@like IS NULL OR o.SupplierCode LIKE @like OR o.SupplierName LIKE @like OR CAST(o.SoDocNum AS NVARCHAR(20)) LIKE @like
                 OR EXISTS (SELECT 1 FROM dbo.PpcPurchaseOrderLines l WHERE l.OrderId = o.Id AND l.ItemCode LIKE @like))";
        var args = new { company, mrpId, like, skip = (page - 1) * pageSize, pageSize };
        var total = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcPurchaseOrders o" + where, args);
        var items = (await db.QueryAsync<PortalPurchaseOrder>(OrderSummary + where + " ORDER BY o.Id DESC OFFSET @skip ROWS FETCH NEXT @pageSize ROWS ONLY", args)).ToList();
        return new PagedResult<PortalPurchaseOrder> { Items = items, TotalCount = total, Page = page, PageSize = pageSize };
    });

    public Task<PortalPurchaseOrder> GetOrderAsync(string company, int id) => Run(async db =>
    {
        var o = await db.QuerySingleOrDefaultAsync<PortalPurchaseOrder>(OrderSummary + " WHERE o.CompanyCode = @company AND o.Id = @id", new { company, id }) ?? throw new KeyNotFoundException("Purchase order not found.");
        o.Lines = (await db.QueryAsync<PortalPurchaseLine>(@"SELECT l.*, l.OrderId, r.RequestId FROM dbo.PpcPurchaseOrderLines l JOIN dbo.PpcPurchaseRequestLines r ON r.Id = l.RequestLineId
            WHERE l.OrderId = @id ORDER BY l.LineNumber", new { id })).ToList();
        o.History = (await db.QueryAsync<MasterAuditEntry>("SELECT Action, Detail, ChangedBy, ChangedAt FROM dbo.PpcPurchaseHistory WHERE CompanyCode = @company AND Entity = 'order' AND RecordId = @id ORDER BY Id DESC", new { company, id })).ToList();
        return o;
    });

    public Task<PurchaseGrouping> GroupingAsync(string company) => Run(async db =>
        await db.QuerySingleOrDefaultAsync<PurchaseGrouping>("SELECT GroupByRequiredDate, GroupByWarehouse FROM dbo.PpcPurchaseSettings WHERE CompanyCode = @company", new { company }) ?? new PurchaseGrouping(true, true));

    public Task<PurchaseGrouping> SaveGroupingAsync(string company, PurchaseGrouping input, string user) => Write(company, async (db, tx) =>
    {
        await db.ExecuteAsync(@"IF EXISTS (SELECT 1 FROM dbo.PpcPurchaseSettings WHERE CompanyCode = @company)
                UPDATE dbo.PpcPurchaseSettings SET GroupByRequiredDate = @GroupByRequiredDate, GroupByWarehouse = @GroupByWarehouse, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company
            ELSE INSERT INTO dbo.PpcPurchaseSettings (CompanyCode, GroupByRequiredDate, GroupByWarehouse, UpdatedBy) VALUES (@company, @GroupByRequiredDate, @GroupByWarehouse, @user)",
            new { company, input.GroupByRequiredDate, input.GroupByWarehouse, user }, tx);
        return input;
    });
}
