namespace SAPB1.Api.Services.Ppc;

// ------------------------------------------------------------------ master data and positions the calculation reads

/// <param name="Method">OITM.PrcrmntMtd: "M" make, "B" buy, anything else = not set.</param>
/// <param name="ManageByWarehouse">OITM.ByWh = 'Y' ("Manage Inventory by Warehouse"). Null = not known (a hand-built item): the old behaviour, no level-based replenishment.</param>
/// <param name="SapMinOrderQty">OITM.MinOrdrQty: the minimum order quantity SAP holds for the item.</param>
/// <param name="SapOrderMultiple">OITM.OrdrMulti: the order multiple SAP holds for the item.</param>
/// <param name="ItemMinInventory">OITM.MinLevel: the item-level minimum inventory (used only when the item is not managed by warehouse).</param>
/// <param name="ItemMaxInventory">OITM.MaxLevel: the item-level maximum inventory (used only when the item is not managed by warehouse).</param>
/// <param name="ItemRequiredLevel">OITM.ReorderQty: the item-level required inventory level.</param>
public record PpcItem(string Code, string Name, string? Uom, string? Method, bool Purchasable, bool Stocked, bool Phantom, int LeadTimeDays, string? VendorCode, string? VendorName,
    bool? ManageByWarehouse = null, decimal? SapMinOrderQty = null, decimal? SapOrderMultiple = null, decimal? ItemMinInventory = null, decimal? ItemMaxInventory = null, decimal? ItemRequiredLevel = null, string? ItemGroup = null);

/// <param name="IsResource">ITT1.Type other than an item (a resource or text line): not material, never planned.</param>
/// <param name="ScrapPercent">Extra input planned for scrap of this component: required = quantity x (1 + scrap / 100).</param>
public record PpcBomLine(string ItemCode, decimal Quantity, string? Warehouse, bool IsResource = false, decimal ScrapPercent = 0);

/// <summary>A SAP production BOM (OITT.TreeType = 'P'): <see cref="Quantity"/> of the parent needs the line quantities.</summary>
/// <param name="ProcessLossPercent">Share of the input lost in production (ERPNext BOM process_loss_percentage). Only (100 - loss)% of the input becomes good
/// output, so the components of N good units are planned for N / (1 - loss / 100).</param>
public record PpcBom(string ItemCode, decimal Quantity, string? Warehouse, IReadOnlyList<PpcBomLine> Lines, decimal ProcessLossPercent = 0);

/// <summary>One step of a calculation as it was made: what it is, the formula with the real figures, and the result. Never typed by hand.</summary>
public record PpcCalcStep(string Label, string Formula, decimal Result);

/// <param name="Date">When the open purchase or production quantity is expected.</param>
public record PpcSupply(DateTime Date, decimal Quantity, bool IsProduction);

/// <param name="Committed">OITW.IsCommited: everything SAP has promised, including the sales order lines being planned.</param>
/// <param name="IgnoredSupply">Open supply left out by the supply rules (too old, or planned orders switched off). Shown, never counted.</param>
/// <param name="StaleCommitted">The part of <paramref name="Committed"/> that comes from production orders long past due. Shown; left out only if asked.</param>
/// <param name="SafetyStock">OITW.MinStock: the warehouse's minimum inventory (0 for an item that is not managed by warehouse).</param>
/// <param name="MaxStock">OITW.MaxStock: the warehouse's maximum inventory.</param>
/// <param name="RequiredLevel">OITW.MinOrder: the warehouse's required inventory level.</param>
public record PpcStock(decimal OnHand, decimal Committed, decimal SafetyStock, IReadOnlyList<PpcSupply> Supply, decimal IgnoredSupply = 0, decimal StaleCommitted = 0,
    decimal MaxStock = 0, decimal RequiredLevel = 0)
{
    public static readonly PpcStock Empty = new(0, 0, 0, Array.Empty<PpcSupply>());
}

/// <param name="AlreadyCommitted">The part of <see cref="Quantity"/> that SAP already counts in committed stock (open sales order quantity).</param>
public record PpcDemand(string ItemCode, string Warehouse, decimal Quantity, DateTime RequiredDate, string Source, decimal AlreadyCommitted = 0);

/// <summary>
/// How MRP treats safety and minimum stock. SafetyStock: stock is planned up to the safety / minimum level (the original behaviour). SalesOrderOnly: only the sales order demand is
/// planned (stock, commitments and open supply still count; nothing is raised merely to restore a level). None / null: the original behaviour, so existing runs read the same.
/// </summary>
public static class CalculationBasis
{
    public const string SafetyStock = "SafetyStock";
    public const string SalesOrderOnly = "SalesOrderOnly";

    /// <summary>The basis as stored: null for no choice. Anything else than the two known values is refused.</summary>
    public static string? Validate(string? basis)
    {
        if (string.IsNullOrWhiteSpace(basis)) return null;
        var b = basis.Trim();
        if (b.Equals(SafetyStock, StringComparison.OrdinalIgnoreCase)) return SafetyStock;
        if (b.Equals(SalesOrderOnly, StringComparison.OrdinalIgnoreCase)) return SalesOrderOnly;
        throw new ArgumentException("MRP calculation basis must be Safety Stock / Minimum Stock or Sales Order Demand Only.");
    }

    public static string Label(string? basis) => basis switch
    {
        SalesOrderOnly => "Sales Order Demand Only",
        SafetyStock => "Safety Stock / Minimum Stock",
        _ => "Safety Stock / Minimum Stock (default)"
    };
}

public sealed class PpcContext
{
    public required DateTime Today { get; init; }
    public required IReadOnlyDictionary<string, PpcItem> Items { get; init; }
    public required IReadOnlyDictionary<string, PpcBom> Boms { get; init; }
    public required IReadOnlyDictionary<(string Item, string Warehouse), PpcStock> Stock { get; init; }
    /// <summary>When set, the chosen warehouses are planned as one: every requirement goes to this name, and Stock is already summed under it.</summary>
    public string? Pool { get; init; }
    /// <summary>What a stock level below the minimum is replenished to: "Minimum" (default), "Maximum" or "Required" (the required inventory level).</summary>
    public string ReplenishTarget { get; init; } = "Minimum";
    /// <summary>One of <see cref="CalculationBasis"/>; null = the original behaviour.</summary>
    public string? CalculationBasis { get; init; }
    /// <summary>
    /// Optional: the most of a requirement (item, warehouse, required date) whose components are exploded. Used by an MRP whose planner splits a
    /// requirement between making and buying: only the make quantity needs components. Requirements not listed explode their whole net quantity.
    /// </summary>
    public IReadOnlyDictionary<(string Item, string Warehouse, DateTime Date), decimal>? ExplodeLimit { get; init; }
}

// ------------------------------------------------------------------ results

public static class PpcRecommendation
{
    public const string Sufficient = "Sufficient";
    public const string Make = "Make";
    public const string Buy = "Buy";
    public const string Review = "Review";
}

public class PpcMrpLine
{
    public string ItemCode { get; set; } = "";
    public string ItemName { get; set; } = "";
    public string? Uom { get; set; }
    public string Warehouse { get; set; } = "";
    public int Level { get; set; }
    public string ItemType { get; set; } = "";
    /// <summary>OITB.ItmsGrpNam: the item group's name.</summary>
    public string? ItemGroup { get; set; }
    public DateTime RequiredDate { get; set; }
    public decimal GrossDemand { get; set; }
    public decimal OnHand { get; set; }
    /// <summary>Committed to demand outside this run (SAP committed less what this run itself plans).</summary>
    public decimal OtherCommitted { get; set; }
    public decimal SafetyStock { get; set; }
    public decimal OpenPurchase { get; set; }
    public decimal OpenProduction { get; set; }
    public decimal IgnoredSupply { get; set; }
    public decimal StaleCommitted { get; set; }
    public decimal FromStock { get; set; }
    public decimal FromSupply { get; set; }
    public decimal NetRequirement { get; set; }
    public string Recommendation { get; set; } = PpcRecommendation.Sufficient;
    public int LeadTimeDays { get; set; }
    public DateTime? OrderDate { get; set; }
    public bool IsLate { get; set; }
    /// <summary>Open supply exists but is due after the date the material is needed, so it was not counted (see <see cref="LateSupply"/>).</summary>
    public bool SupplyIsLate { get; set; }
    /// <summary>Open supply due after <see cref="RequiredDate"/>: shown, not counted for this requirement.</summary>
    public decimal LateSupply { get; set; }
    /// <summary>How the net requirement was reached, step by step, with the figures of this calculation.</summary>
    public List<PpcCalcStep> Calculation { get; set; } = new();
    public string? VendorCode { get; set; }
    public string? VendorName { get; set; }
    public List<string> Sources { get; set; } = new();
    public List<string> UsedIn { get; set; } = new();
    public string? Note { get; set; }

    // ---- inventory levels, MOQ and the suggested quantity (Phase: MOQ, warehouse min/max)
    /// <summary>True: the levels below are this warehouse's (OITW). False: they are the item's own (OITM). Null: not known, levels not applied.</summary>
    public bool? ManageByWarehouse { get; set; }
    public decimal MinInventory { get; set; }
    public decimal MaxInventory { get; set; }
    public decimal RequiredLevel { get; set; }
    /// <summary>The net requirement of the demand alone, before any replenishment to the minimum or maximum. <see cref="NetRequirement"/> includes the replenishment.</summary>
    public decimal DemandNet { get; set; }
    /// <summary>What is added to restore the stock level: target less the projected available quantity. 0 when the level is not in danger.</summary>
    public decimal ReplenishQty { get; set; }
    /// <summary>Which target the replenishment aimed at, e.g. "Minimum 100". Null when no level applied.</summary>
    public string? PlanningTarget { get; set; }
    /// <summary>OITM.MinOrdrQty and OITM.OrdrMulti, as SAP has them.</summary>
    public decimal SapMinOrderQty { get; set; }
    public decimal SapOrderMultiple { get; set; }
    /// <summary>The quantity to order after the minimum order quantity and the order multiple (a Make line gets no purchase rule).</summary>
    public decimal SuggestedQty { get; set; }
    public string? AdjustmentReason { get; set; }
    /// <summary>Why the levels were or were not applied, in words.</summary>
    public string? LevelsNote { get; set; }
}

public class PpcBomNode
{
    public string ItemCode { get; set; } = "";
    public string ItemName { get; set; } = "";
    public string? Uom { get; set; }
    public string Warehouse { get; set; } = "";
    public int Level { get; set; }
    public string SupplyType { get; set; } = "";
    /// <summary>Quantity this branch needs before any stock is considered.</summary>
    public decimal Required { get; set; }
    public decimal QuantityPerParent { get; set; }
    /// <summary>How <see cref="Required"/> was calculated from the parent, with the figures (scrap and process loss included).</summary>
    public string? Formula { get; set; }
    /// <summary>Set when the BOM needs this item again further down: the branch stops here.</summary>
    public bool Circular { get; set; }
    public List<PpcBomNode> Children { get; set; } = new();
}

public class PpcMrpResult
{
    public List<PpcMrpLine> Lines { get; set; } = new();
    public List<PpcBomNode> Trees { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    /// <summary>Set when the run was asked to include forecast demand: what was added and what the sales orders had already used.</summary>
    public PpcForecastSummary? Forecast { get; set; }
}
