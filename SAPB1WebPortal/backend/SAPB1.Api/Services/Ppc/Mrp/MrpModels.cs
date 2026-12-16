namespace SAPB1.Api.Services.Ppc.Mrp;

/// <summary>
/// The MRP lifecycle. MRP decides WHAT must be made or bought, HOW MUCH and WHEN; approving it authorises that and nothing else.
/// Production (work orders, job cards, material, machines) is PPC and has its own statuses.
/// </summary>
public static class MrpStatus
{
    public const string Calculating = "Calculating";
    public const string Draft = "Draft";
    public const string PendingReview = "PendingReview";
    public const string NeedsCorrection = "NeedsCorrection";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
    public const string Superseded = "Superseded";
    public const string Cancelled = "Cancelled";
    public const string Failed = "Failed";
    /// <summary>A version that can still be edited, recalculated or decided.</summary>
    public static bool Open(string s) => s is Draft or PendingReview or NeedsCorrection;
}

public static class PlanningMethod
{
    public const string Manufacture = "Manufacture";
    public const string Purchase = "Purchase";
    public const string Subcontract = "Subcontract";
    public const string NonPlanning = "NonPlanning";
    public static readonly string[] All = { Manufacture, Purchase, Subcontract, NonPlanning };
}

/// <summary>What a requirement line asks for. Only Manufacture, Purchase and Subcontract carry a proposed quantity.</summary>
public static class MrpAction
{
    public const string Manufacture = "Manufacture";
    public const string Purchase = "Purchase";
    public const string Subcontract = "Subcontract";
    public const string Sufficient = "Sufficient";
    public const string NonPlanning = "NonPlanning";
    public const string Review = "Review";
    public static bool Proposes(string a) => a is Manufacture or Purchase or Subcontract;
}

/// <summary>An item as SAP has it, with the portal's planning settings on top (null when the item has none).</summary>
public class ItemPlanning
{
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    /// <summary>OITM.PrcrmntMtd as SAP has it: M, B or empty.</summary>
    public string? SapMethod { get; set; }
    /// <summary>OITM.MinOrdrQty / OITM.OrdrMulti as SAP has them (null when 0). The planner's own value, when set, is used instead.</summary>
    public decimal? SapMinOrderQty { get; set; }
    public decimal? SapOrderMultiple { get; set; }
    public bool Configured { get; set; }
    public string? Method { get; set; }
    public bool PlanningEnabled { get; set; } = true;
    public string? DefaultBomRef { get; set; }
    public string? DefaultWarehouse { get; set; }
    public int? LeadTimeDays { get; set; }
    public decimal? SafetyStock { get; set; }
    public decimal? MinOrderQty { get; set; }
    public decimal? OrderMultiple { get; set; }
    /// <summary>The largest quantity of one order; a larger proposal is split into lots of at most this quantity. Empty = no limit.</summary>
    public decimal? MaxOrderQty { get; set; }
    /// <summary>Share of the input lost when the item is made (ERPNext BOM process loss %). Its components are planned for net / (1 - loss).</summary>
    public decimal? ProcessLossPercent { get; set; }
    public string? PreferredSupplier { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public int Version { get; set; }
    /// <summary>How the MRP will treat the item, and why: from the portal setting, else from SAP's procurement method, else not plannable.</summary>
    public string EffectiveMethod => Configured && !PlanningEnabled ? PlanningMethod.NonPlanning
        : Configured ? Method! : SapMethod == "M" ? PlanningMethod.Manufacture : SapMethod == "B" ? PlanningMethod.Purchase : "Unclassified";
}

public record ItemPlanningInput(string? Method, bool PlanningEnabled, string? DefaultBomRef, string? DefaultWarehouse, int? LeadTimeDays, decimal? SafetyStock,
    decimal? MinOrderQty, decimal? OrderMultiple, string? PreferredSupplier, int Version, decimal? MaxOrderQty = null, decimal? ProcessLossPercent = null);

public class MrpDoc
{
    public int Id { get; set; }
    public string Number => $"MRP-{Id:D6}";
    public int SalesOrderEntry { get; set; }
    public int SalesOrderNum { get; set; }
    public string? CustomerCode { get; set; }
    public string? CustomerName { get; set; }
    public DateTime? OrderDate { get; set; }
    public DateTime? DeliveryDate { get; set; }
    public string Status { get; set; } = MrpStatus.Draft;
    public int CurrentVersionNo { get; set; }
    public int? ApprovedVersionNo { get; set; }
    public string? Planner { get; set; }
    public string? Fingerprint { get; set; }
    public DateTime CreatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
    /// <summary>Row version: a decision or an edit made from an older copy is refused.</summary>
    public int Version { get; set; }
    // list summary of the current version
    public int Blocking { get; set; }
    public int ToManufacture { get; set; }
    public int ToPurchase { get; set; }
}

public class MrpDemandLine
{
    public int LineNum { get; set; }
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public string Warehouse { get; set; } = "";
    public decimal Ordered { get; set; }
    public decimal OpenQty { get; set; }
    public DateTime RequiredDate { get; set; }
    public string LineStatus { get; set; } = "O";
    public string? SapMethod { get; set; }
    /// <summary>How this line was planned: the item's effective planning method, or why it was not planned.</summary>
    public string Planning { get; set; } = "";
}

public class MrpRequirement
{
    public int Id { get; set; }
    public int LineNumber { get; set; }
    public string Action { get; set; } = "";
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public string ItemType { get; set; } = "";
    public int Level { get; set; }
    public string Warehouse { get; set; } = "";
    public DateTime RequiredDate { get; set; }
    public DateTime? OrderDate { get; set; }
    public int LeadTimeDays { get; set; }
    public decimal Gross { get; set; }
    public decimal OnHand { get; set; }
    public decimal OtherCommitted { get; set; }
    public decimal SafetyStock { get; set; }
    public decimal OpenPurchase { get; set; }
    public decimal OpenProduction { get; set; }
    public decimal FromStock { get; set; }
    public decimal FromSupply { get; set; }
    public decimal Net { get; set; }
    public decimal Proposed { get; set; }
    public string? BomSource { get; set; }
    public string? BomRef { get; set; }
    public int? BomVersion { get; set; }
    public string? VendorCode { get; set; }
    public string? VendorName { get; set; }
    public string? Sources { get; set; }
    public string? UsedIn { get; set; }
    public bool IsLate { get; set; }
    /// <summary>Open supply due after the required date: shown, not counted.</summary>
    public decimal? LateSupply { get; set; }
    /// <summary>The calculation of this requirement as it was made (JSON of <see cref="PpcCalcStep"/>).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? CalculationJson { get; set; }
    public List<PpcCalcStep> Calculation
    {
        get => string.IsNullOrEmpty(CalculationJson) ? new() : System.Text.Json.JsonSerializer.Deserialize<List<PpcCalcStep>>(CalculationJson) ?? new();
        set => CalculationJson = value.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(value);
    }
    // ---- inventory levels and order quantity as they were when this version was calculated (null = not applied or calculated before they existed)
    public bool? ManageByWarehouse { get; set; }
    public decimal? MinInventory { get; set; }
    public decimal? MaxInventory { get; set; }
    public decimal? RequiredLevel { get; set; }
    /// <summary>The net requirement of the demand alone; <see cref="Net"/> also holds any replenishment to the minimum or maximum.</summary>
    public decimal? DemandNet { get; set; }
    public decimal? ReplenishQty { get; set; }
    public string? PlanningTarget { get; set; }
    public decimal? SapMoq { get; set; }
    public decimal? SapMultiple { get; set; }
    public string? AdjustmentReason { get; set; }
    public string? LevelsNote { get; set; }
    public bool Excluded { get; set; }
    public string? ExcludeReason { get; set; }
    public string? EditedBy { get; set; }
    public DateTime? EditedAt { get; set; }
    public decimal Available => Math.Max(0, OnHand - OtherCommitted - SafetyStock);
    /// <summary>FG, SFG or RM from the BOM explosion (see <see cref="ItemCategory"/>).</summary>
    public string Category => ItemCategory.Of(Level, Action, ItemType);
}

/// <summary>
/// Finished good, sub-assembly or raw material, from the item's place in the BOM explosion: never from its code or description.
/// FG: demanded directly by the sales order (level 0). SFG: below level 0 and made (in house or subcontracted) through its own BOM. RM: everything
/// else consumed by a finished good or a sub-assembly (bought, or taken from stock).
/// </summary>
public static class ItemCategory
{
    public const string FinishedGood = "FG";
    public const string SubAssembly = "SFG";
    public const string RawMaterial = "RM";

    public static string Of(int level, string? action, string? itemType) =>
        level == 0 ? FinishedGood
        : action is MrpAction.Manufacture or MrpAction.Subcontract || itemType == "Manufactured" ? SubAssembly
        : RawMaterial;
}

public class MrpException
{
    public int Id { get; set; }
    public string Severity { get; set; } = "Warning";
    public string Code { get; set; } = "";
    public string? ItemCode { get; set; }
    public string Message { get; set; } = "";
    public static MrpException Blocking(string code, string? item, string message) => new() { Severity = "Blocking", Code = code, ItemCode = item, Message = message };
    public static MrpException Warning(string code, string? item, string message) => new() { Severity = "Warning", Code = code, ItemCode = item, Message = message };
}

public class MrpVersionSummary
{
    /// <summary>SafetyStock, SalesOrderOnly, or null for a version calculated before the choice existed (the original behaviour).</summary>
    public string? CalculationBasis { get; set; }
    public int Id { get; set; }
    public int VersionNo { get; set; }
    public string Status { get; set; } = "";
    public string Reason { get; set; } = "";
    public string CalculatedBy { get; set; } = "";
    public DateTime CalculatedAt { get; set; }
    public DateTime? SapReadAt { get; set; }
    public string? DecidedBy { get; set; }
    public string? DecidedRole { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? DecisionComment { get; set; }
    public bool WasApproved { get; set; }
}

public class MrpSummary
{
    public decimal TotalDemand { get; set; }
    public int ManufacturedItems { get; set; }
    public int PurchaseItems { get; set; }
    public int Subassemblies { get; set; }
    public decimal AvailableStock { get; set; }
    public decimal ProductionShortage { get; set; }
    public decimal PurchaseShortage { get; set; }
    public int MaterialShortages { get; set; }
    public int DeliveryRisks { get; set; }
    public int BlockingExceptions { get; set; }
    public int Warnings { get; set; }
}

public record MrpHandoffOrder(int Id, string Number, string ItemCode, decimal Quantity, string Status, int? MrpVersionNo);
public record MrpHandoff(List<int> PlanIds, List<MrpHandoffOrder> WorkOrders, int PurchaseProposals)
{
    /// <summary>Portal purchase requests made from approved buy quantities (PRQ-...); purchase orders come only from approved requests.</summary>
    public List<MrpHandoffDoc> PurchaseRequests { get; init; } = new();
    public List<MrpHandoffDoc> PurchaseOrders { get; init; } = new();
}
public record MrpHandoffDoc(int Id, string Number, string Status, string? SupplierCode, string? SupplierName, decimal Quantity);

public class MrpRevisionRequest
{
    public int Id { get; set; }
    public int? WorkOrderId { get; set; }
    public string ItemCode { get; set; } = "";
    public decimal CurrentQty { get; set; }
    public decimal RequestedQty { get; set; }
    public string Reason { get; set; } = "";
    public string Status { get; set; } = "Open";
    public int? AppliedInVersion { get; set; }
    public string RequestedBy { get; set; } = "";
    public DateTime RequestedAt { get; set; }
}

public class MrpPreview
{
    public MrpDoc Doc { get; set; } = new();
    public MrpVersionSummary Version { get; set; } = new();
    public List<MrpVersionSummary> Versions { get; set; } = new();
    public List<MrpDemandLine> Demand { get; set; } = new();
    public List<MrpRequirement> Requirements { get; set; } = new();
    public List<MrpException> Exceptions { get; set; } = new();
    public List<PpcBomNode> Tree { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public MrpSummary Summary { get; set; } = new();
    public MrpHandoff Handoff { get; set; } = new(new(), new(), 0);
    public List<MrpRevisionRequest> RevisionRequests { get; set; } = new();
    /// <summary>True when this version is the current one and can still be edited or decided.</summary>
    public bool Editable { get; set; }
    /// <summary>Blocking exceptions not resolved by excluding their item.</summary>
    public List<string> ApprovalBlockers { get; set; } = new();
    /// <summary>Sales order lines of this MRP already on a production plan made outside it (each stops the approval).</summary>
    public List<string> PlanOverlaps { get; set; } = new();
    /// <summary>The planner's Make / Buy / Both decision per requirement line of this version.</summary>
    public List<MrpItemDecision> Decisions { get; set; } = new();
    public MrpDecisionTotals DecisionTotals { get; set; } = new();
}

public static class MakeBuy
{
    public const string Make = "Make";
    public const string Buy = "Buy";
    public const string Both = "Both";
    public static bool Valid(string? d) => d is Make or Buy or Both;
}

/// <summary>
/// How one requirement line of one MRP version is covered: made, bought, or split. Make + Buy always equals the quantity to cover (NetQty), so
/// demand is never counted twice. The item master is only the suggestion; it is never changed here.
/// </summary>
public class MrpItemDecision
{
    public int Id { get; set; }
    public int MrpId { get; set; }
    public int VersionId { get; set; }
    public int VersionNo { get; set; }
    public int RequirementId { get; set; }
    public string ItemCode { get; set; } = "";
    public string Warehouse { get; set; } = "";
    public DateTime RequiredDate { get; set; }
    public int? SoDocEntry { get; set; }
    public int? SoLineNum { get; set; }
    public string? Decision { get; set; }
    public string? Suggested { get; set; }
    public decimal NetQty { get; set; }
    public decimal MakeQty { get; set; }
    public decimal BuyQty { get; set; }
    public string? CalcDecision { get; set; }
    public decimal CalcMakeQty { get; set; }
    public string? SupplierCode { get; set; }
    public string? SupplierName { get; set; }
    public string? SupplierItemCode { get; set; }
    public string? PurchaseUom { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    public decimal? SupplierMoq { get; set; }
    public decimal? SupplierMultiple { get; set; }
    public int? SupplierLeadDays { get; set; }
    public decimal? EstMakeCost { get; set; }
    public string? EstMakeCostNote { get; set; }
    public string Status { get; set; } = "Suggested";
    public string? Reason { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
    public int Version { get; set; }

    // ---- filled when read, not stored
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public int Level { get; set; }
    public decimal Gross { get; set; }
    public decimal Available { get; set; }
    public decimal Committed { get; set; }
    public decimal Incoming { get; set; }
    public decimal EngineNet { get; set; }
    public string? BomSource { get; set; }
    public string? BomRef { get; set; }
    public int? BomVersion { get; set; }
    public string Action { get; set; } = "";
    /// <summary>FG, SFG or RM (see <see cref="ItemCategory"/>).</summary>
    public string Category { get; set; } = ItemCategory.RawMaterial;
    /// <summary>Where the supplier came from: Item Planning, Item supplier, SAP preferred vendor or Chosen by planner; null when it is missing.</summary>
    public string? SupplierSource { get; set; }
    public bool Excluded { get; set; }
    public decimal? EstBuyCost { get; set; }
    /// <summary>The components were exploded for a different make quantity: recalculate before approval.</summary>
    public bool NeedsRecalculation { get; set; }
    public List<string> Problems { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    /// <summary>NotRequired | Pending | Planned | Done | Failed</summary>
    public string MakeHandoff { get; set; } = "NotRequired";
    /// <summary>NotRequired | Pending | Requested | Approved | Ordered | Rejected</summary>
    public string BuyHandoff { get; set; } = "NotRequired";
    public List<MrpHandoffDoc> WorkOrders { get; set; } = new();
    public List<MrpHandoffDoc> PurchaseRequests { get; set; } = new();
    public List<MrpHandoffDoc> PurchaseOrders { get; set; } = new();
}

public class MrpDecisionTotals
{
    public decimal Net { get; set; }
    public decimal Make { get; set; }
    public decimal Buy { get; set; }
    public int MakeItems { get; set; }
    public int BuyItems { get; set; }
    public int SplitItems { get; set; }
    public int Undecided { get; set; }
    public int NeedRecalculation { get; set; }
    public int MissingSuppliers { get; set; }
    public int Suppliers { get; set; }
    public decimal? EstMakeCost { get; set; }
    public decimal? EstBuyCost { get; set; }
    /// <summary>Lines whose cost cannot be estimated (a missing rate or price is never taken as zero).</summary>
    public int UnknownCosts { get; set; }
    public int DraftRows { get; set; }
    public string? BuyCurrency { get; set; }
}

public record MrpDecisionRow(int RequirementId, string? Decision, decimal? MakeQty, string? SupplierCode, string? Reason);
public record MrpDecisionSave(int Version, List<MrpDecisionRow>? Rows);
public record MrpDecisionSubmit(int Version);

public record MrpSupplierOption(string SupplierCode, string? SupplierName, string? SupplierItemCode, string? PurchaseUom, decimal? Price, string? Currency, decimal? MinOrderQty,
    decimal? OrderMultiple, int? LeadTimeDays, bool IsDefault, string Source);

public class ItemSupplier
{
    public int Id { get; set; }
    public string ItemCode { get; set; } = "";
    public string SupplierCode { get; set; } = "";
    public string? SupplierName { get; set; }
    public string? SupplierItemCode { get; set; }
    public string? PurchaseUom { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    public decimal? MinOrderQty { get; set; }
    public decimal? OrderMultiple { get; set; }
    public int? LeadTimeDays { get; set; }
    public bool IsDefault { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}
public record ItemSupplierInput(string? SupplierItemCode, string? PurchaseUom, decimal? Price, string? Currency, decimal? MinOrderQty, decimal? OrderMultiple, int? LeadTimeDays, bool IsDefault);

public class MrpDecisionAuditEntry
{
    public int MrpId { get; set; }
    public string? MrpNumber { get; set; }
    public int VersionNo { get; set; }
    public string ItemCode { get; set; } = "";
    public string Action { get; set; } = "";
    public string? OldDecision { get; set; }
    public string? NewDecision { get; set; }
    public decimal? OldMakeQty { get; set; }
    public decimal? NewMakeQty { get; set; }
    public decimal? OldBuyQty { get; set; }
    public decimal? NewBuyQty { get; set; }
    public string? OldSupplier { get; set; }
    public string? NewSupplier { get; set; }
    public string? Reason { get; set; }
    public string ChangedBy { get; set; } = "";
    public DateTime ChangedAt { get; set; }
}

public class ItemDecisionHistoryRow
{
    public int MrpId { get; set; }
    public string? MrpNumber { get; set; }
    public int VersionNo { get; set; }
    public string VersionStatus { get; set; } = "";
    public int? SalesOrderNum { get; set; }
    public string? Decision { get; set; }
    public decimal NetQty { get; set; }
    public decimal MakeQty { get; set; }
    public decimal BuyQty { get; set; }
    public string? SupplierCode { get; set; }
    public string Status { get; set; } = "";
    public string Warehouse { get; set; } = "";
    public DateTime RequiredDate { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

/// <summary>What Item Planning shows about one item's make / buy history. The setting stays a default suggestion.</summary>
public class ItemDecisionInsight
{
    public string ItemCode { get; set; } = "";
    public string? DefaultRecommendation { get; set; }
    public ItemDecisionHistoryRow? Latest { get; set; }
    public List<ItemDecisionHistoryRow> History { get; set; } = new();
    public List<MrpDecisionAuditEntry> Audit { get; set; } = new();
    public List<ItemSupplier> Suppliers { get; set; } = new();
    public string? SapPreferredSupplier { get; set; }
    public int UsableBoms { get; set; }
    public string? BomMessage { get; set; }
    public int? LeadTimeDays { get; set; }
    public string? DefaultWarehouse { get; set; }
}

public record MrpCompareLine(string ItemCode, string Action, decimal FromQty, decimal ToQty)
{
    public decimal Change => ToQty - FromQty;
}

public class MrpNotification
{
    public int Id { get; set; }
    public int MrpId { get; set; }
    public int VersionNo { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string Link { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? ReadAt { get; set; }
}

public record MrpNotifications(int Unread, List<MrpNotification> Items);

public class MrpDashboard
{
    public Dictionary<string, int> ByStatus { get; set; } = new();
    public int PendingApproval { get; set; }
    public int WithBlockers { get; set; }
    public int OpenRevisionRequests { get; set; }
    public int FailedEvents { get; set; }
    public DateTime? LastSync { get; set; }
    public List<MrpDoc> Pending { get; set; } = new();
}

public record MrpDecision(int Version, string? Comment);
public record MrpRequirementEdit(decimal? Proposed, string? Warehouse, bool? Excluded, string? Reason, int Version);
/// <param name="CalculationBasis">SafetyStock or SalesOrderOnly to change the basis of the new version; null keeps the basis the MRP already has.</param>
public record MrpRecalculate(int Version, string? Reason, string? CalculationBasis = null);
public record MrpRevisionInput(int? WorkOrderId, string? ItemCode, decimal RequestedQty, string? Reason);
public record MrpSyncResult(int Seen, int Created, int Amended, int Cancelled, int Unchanged, int Failed, List<string> Messages);

/// <summary>The users of the company with their role, to find who may approve MRP. The real one reads the portal's users and roles.</summary>
public interface IMrpApproverDirectory
{
    Task<List<(string Username, string Role)>> ActiveUsersAsync();
}

/// <summary>Extra filters of the MRP list, used by the MRP dashboard's links (a chart bar opens the documents behind it).</summary>
public class MrpListFilter
{
    public string? Item { get; set; }
    public string? Action { get; set; }
    public string? Warehouse { get; set; }
    public string? Planner { get; set; }
    public DateTime? DeliveryFrom { get; set; }
    public DateTime? DeliveryTo { get; set; }
    public DateTime? RequiredFrom { get; set; }
    public DateTime? RequiredTo { get; set; }
    public bool Blocked { get; set; }
    public bool Delayed { get; set; }
}
