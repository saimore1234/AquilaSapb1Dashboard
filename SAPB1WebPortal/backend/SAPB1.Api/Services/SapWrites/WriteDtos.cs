namespace SAPB1.Api.Services.SapWrites;

public class CreateItemDto
{
    public string ItemCode { get; set; } = "";
    public string ItemName { get; set; } = "";
    public string? ForeignName { get; set; }
    public int? ItemGroupCode { get; set; }
    public bool InventoryItem { get; set; } = true;
    public bool SalesItem { get; set; } = true;
    public bool PurchaseItem { get; set; } = true;
    public string? InventoryUom { get; set; }
    public string? SalesUom { get; set; }
    public string? PurchaseUom { get; set; }
    public int? UomGroupEntry { get; set; }
    public string? Hsn { get; set; }          // India localisation: ChapterID (HSN) / SACEntry for services
    public string? GstTaxCategory { get; set; } // SL enum e.g. gstc_Regular
    public bool ManageBatches { get; set; }
    public bool ManageSerials { get; set; }
    public string? Barcode { get; set; }
    public string? DefaultWarehouse { get; set; }
    public int? ManufacturerCode { get; set; }
}

public class CreateBusinessPartnerDto
{
    public string CardCode { get; set; } = "";
    public string CardName { get; set; } = "";
    public int? GroupCode { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? ContactPerson { get; set; }
    public string? Gstin { get; set; }
    public string? Pan { get; set; }
    public int? PaymentTermsCode { get; set; }
    public decimal? CreditLimit { get; set; }
    public BpAddressDto? BillTo { get; set; }
    public BpAddressDto? ShipTo { get; set; }
}

public class BpAddressDto
{
    public string? Name { get; set; }
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? ZipCode { get; set; }
    public string? Country { get; set; }
    public string? Gstin { get; set; }
}

public class CreateWarehouseDto
{
    public string WarehouseCode { get; set; } = "";
    public string WarehouseName { get; set; } = "";
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? ZipCode { get; set; }
    public string? Country { get; set; }
}

public class SetActiveDto { public bool Active { get; set; } }

public class CreateDocumentDto
{
    public string CardCode { get; set; } = "";
    /// <summary>The SAP numbering series to use (NNM1.Series). Empty = SAP's own default series. SAP assigns the DocNum; it is returned after the document is saved.</summary>
    public int? Series { get; set; }
    public DateTime DocDate { get; set; }
    public DateTime? DueDate { get; set; }
    public DateTime? TaxDate { get; set; }
    public string? PartnerReference { get; set; }
    public string? Remarks { get; set; }
    /// <summary>Optional freight: SAP additional-expense code (OEXD) + amount.</summary>
    public int? FreightExpenseCode { get; set; }
    public decimal? FreightAmount { get; set; }
    public List<CreateDocumentLineDto> Lines { get; set; } = new();
}

public class CreateDocumentLineDto
{
    public string? ItemCode { get; set; }
    public string? Description { get; set; }
    public decimal Quantity { get; set; }
    public string? WarehouseCode { get; set; }
    public decimal? UnitPrice { get; set; }
    public decimal? DiscountPercent { get; set; }
    public string? TaxCode { get; set; }
    /// <summary>Copy-from: the base document kind (route name, e.g. "orders"), its DocEntry and line. All three or none.</summary>
    public string? BaseKind { get; set; }
    public int? BaseEntry { get; set; }
    public int? BaseLine { get; set; }
}

public class WriteResultDto
{
    public string Kind { get; set; } = "";
    public string Key { get; set; } = "";
    public int DocEntry { get; set; }
    public int DocNum { get; set; }
    public string Status { get; set; } = "Created";
    public string Company { get; set; } = "";
}

public class CopyLineDto
{
    public int BaseLine { get; set; }
    public string ItemCode { get; set; } = "";
    public string? Description { get; set; }
    public string? WarehouseCode { get; set; }
    public decimal OpenQuantity { get; set; }
    public decimal Price { get; set; }
    public decimal DiscountPercent { get; set; }
    public string? TaxCode { get; set; }
}

public class CopyFromDto
{
    public string BaseKind { get; set; } = "";
    public int BaseEntry { get; set; }
    public int BaseDocNum { get; set; }
    public string CardCode { get; set; } = "";
    public string? CardName { get; set; }
    public List<CopyLineDto> Lines { get; set; } = new();
}

public class LookupOption
{
    public string Value { get; set; } = "";
    public string Label { get; set; } = "";
    public decimal? Rate { get; set; }
}
