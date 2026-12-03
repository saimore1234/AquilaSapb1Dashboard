namespace SAPB1.Api.Services.Ppc;

// ------------------------------------------------------------------ master data and positions the calculation reads

/// <param name="Method">OITM.PrcrmntMtd: "M" make, "B" buy, anything else = not set.</param>
public record PpcItem(string Code, string Name, string? Uom, string? Method, bool Purchasable, bool Stocked, bool Phantom, int LeadTimeDays, string? VendorCode, string? VendorName);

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
public record PpcStock(decimal OnHand, decimal Committed, decimal SafetyStock, IReadOnlyList<PpcSupply> Supply, decimal IgnoredSupply = 0, decimal StaleCommitted = 0)
{
    public static readonly PpcStock Empty = new(0, 0, 0, Array.Empty<PpcSupply>());
}

/// <param name="AlreadyCommitted">The part of <see cref="Quantity"/> that SAP already counts in committed stock (open sales order quantity).</param>
public record PpcDemand(string ItemCode, string Warehouse, decimal Quantity, DateTime RequiredDate, string Source, decimal AlreadyCommitted = 0);

public sealed class PpcContext
{
    public required DateTime Today { get; init; }
    public required IReadOnlyDictionary<string, PpcItem> Items { get; init; }
    public required IReadOnlyDictionary<string, PpcBom> Boms { get; init; }
    public required IReadOnlyDictionary<(string Item, string Warehouse), PpcStock> Stock { get; init; }
    /// <summary>When set, the chosen warehouses are planned as one: every requirement goes to this name, and Stock is already summed under it.</summary>
    public string? Pool { get; init; }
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
}
