# Creating masters, purchase and sales documents from the portal

Applies to: Items, Customers, Suppliers, Warehouses, Purchase Quotation / Order / Goods Receipt PO / A/P Invoice / A/P Credit Memo,
Sales Quotation / Order / Delivery / A/R Invoice / A/R Credit Memo. (Purchase Request creation already existed and is unchanged.)

Screenshots below are from the made-up demo company (no SAP connection).

## 1. How it works

* Every record is created **in SAP Business One through the Service Layer**. The portal never writes SAP tables with SQL and never keeps a portal-only copy of a master or document.
* A success message appears only when SAP answered "created", with the real DocNum. If SAP rejects the request, SAP's own message is shown and nothing is claimed.
* **Creation is switched off by default** (`SapWrites:Enabled=false` in `appsettings`). While it is off every create form shows a yellow notice and its Save button is disabled. Turn it on per environment only after the Service Layer has been checked against a *test* company.
* Double-click and retry protection: each form instance sends an `Idempotency-Key`; the server returns the first result for the same key instead of creating a second record.
* Lookups (item groups, tax codes, price lists, …) are read from the company's SAP data.

## 2. Permissions

| Action | Permission needed |
|---|---|
| New Item / Activate-Deactivate Item | `Items.Create` / `Items.Edit` |
| New Customer | `Customers.Create` |
| New Supplier | `Suppliers.Create` |
| New Warehouse | `Warehouses.Create` |
| Any purchase document, Copy to | `Purchase.Create` (+ `Purchase.View`) |
| Any sales document, Copy to | `Sales.Create` (+ `Sales.View`) |

The permissions already existed in the role screen (Administration → Roles); nothing was added to any role. A role with only `View` sees no New / Copy to buttons and the API answers 403. The page-level rule for a document type (e.g. Purchase → Orders → Create) is enforced too.

Every create/activate/deactivate — successful or rejected — is written to the audit log (`ServerConfigurationAuditLog`: action, user, time, success, short detail; no passwords or tokens).

## 3. Masters

### Item (Inventory → Items → **New Item**)
Required: Item Code (≤ 50), Item Name, Item Group. Also: foreign name, Inventory/Sales/Purchase item, Manage by batches / serial numbers (not both; inventory items only), UoM group and Inventory/Sales/Purchase UoM, HSN/SAC (4–8 digits), GST category, barcode, default warehouse, manufacturer/brand. A duplicate code is refused before SAP is called. After saving, the new item opens. On the item page, **Deactivate / Activate** changes the SAP item's valid/frozen status.

![New item](images/sc-01-new-item-form.png)

### Customer (Business Partners → Customers → **New Customer**) and Supplier (… → Suppliers → **New Supplier**)
Required: Code (≤ 15), Name, Group. Also: phone, email, contact person, GSTIN (15-char format checked), PAN, payment terms, credit limit (customers), billing and shipping address (each with its own GSTIN). Created as SAP business partners (`cCustomer` / `cSupplier`). A code that already exists as *any* partner is refused.

### Warehouse (Inventory → **New Warehouse**)
Required: Code (≤ 8), Name. Created in SAP; the portal keeps no warehouse of its own.

## 4. Documents

Open the list (e.g. Purchasing → Orders) and press **New …**. The form has: supplier/customer, posting date, due/delivery/valid-until date, reference, remarks, price list (sales), and lines (item, quantity, warehouse, unit price, discount %, tax code). Totals shown are an **estimate**; SAP computes the real tax and total.

| Document | SAP entity | Can be copied from |
|---|---|---|
| Purchase Quotation | PurchaseQuotations | Purchase Request |
| Purchase Order | PurchaseOrders | Purchase Quotation |
| Goods Receipt PO | PurchaseDeliveryNotes | Purchase Order |
| A/P Invoice | PurchaseInvoices | Purchase Order, Goods Receipt PO |
| A/P Credit Memo | PurchaseCreditNotes | A/P Invoice, Goods Receipt PO |
| Sales Quotation | Quotations | — |
| Sales Order | Orders | Sales Quotation |
| Delivery | DeliveryNotes | Sales Order |
| A/R Invoice | Invoices | Sales Order, Delivery |
| A/R Credit Memo | CreditNotes | A/R Invoice, Delivery |

![Purchase order](images/sc-02-purchase-order-form.png)

Checks made by the server before SAP is called: the partner exists, is active and is the right type (supplier for purchase, customer for sales); every item exists, is active and is flagged Purchase item (purchase documents) or Sales item (sales documents); every inventory item has an existing, active warehouse; quantity > 0; discount 0–100; due date not before posting date; freight code and amount together.

### Copying from a base document
Open an **open** document and press **Copy to …**. The form is filled from SAP: partner (locked), items, warehouses, prices, tax codes and the **open quantity** of each open line. You can lower a quantity or remove a line; you cannot raise a quantity above the open quantity. The SAP base link (`BaseType`, `BaseEntry`, `BaseLine`) is sent with each line so SAP keeps the document flow and updates the base document's open quantities. The server re-checks: base is open and not cancelled, belongs to the same partner, the base line is open, a base line is not copied twice in one document, and the quantity does not exceed the open quantity (no over-delivery / over-receipt).

![Delivery copied from an order](images/sc-03-delivery-copied-from-order.png)

### Creating a master from a document
Next to the supplier/customer selector and each item there is a **New** button. After the master is created it is selected automatically and everything already typed on the document is kept.

## 5. Common master data
All selectors read the same SAP records: an item created once is offered on every purchase and sales document (subject to its Purchase/Sales/Inventory flags); a customer on every sales document; a supplier on every purchase document; warehouses on every line. Nothing is duplicated per module.

## 6. Troubleshooting
| Message | Meaning / action |
|---|---|
| Yellow "switched off" notice, Save disabled | `SapWrites:Enabled` is false on this server. Ask an administrator. |
| 403 / no New button | Your role lacks the Create permission for that module/page. |
| "… already exists in SAP" | Duplicate code; open the existing record instead. |
| "… exceeds the open quantity" | The base document has less left to copy. Lower the quantity. |
| "… is closed or cancelled" | Base document can no longer be copied. |
| "SAP Business One write access is not configured" (503) | Service Layer credentials for this company are missing. |
| "did not complete (timeout …)" (503) | SAP may or may not have created it. **Check the list before trying again.** |
| Any SAP error text | SAP rejected it (e.g. closed period, missing mandatory user field). Fix the cause and press Save again. |

## 7. Not available (requires development or SAP configuration)
* **Draft documents / edit a submitted document / cancel / close** — not implemented: the portal creates the SAP document directly; correcting a posted document must be done in SAP (cancel or credit memo).
* **Attachments** on documents.
* **Price list per business partner automatically**, discount groups, batch/serial selection on delivery/GRPO lines, landed costs, multiple freight lines, project/cost-centre dimensions, user-defined mandatory fields (e.g. the Purchase Request's `U_CapRev` is handled only on Purchase Requests).
* **Item Group, UoM, UoM Group, Price List master creation** — only *selected* from SAP; creating them is not implemented.
* **Warehouse creation** works only if the Service Layer account is allowed to add warehouses.
* Sales invoice quantity vs delivered quantity is enforced by SAP according to company settings; the portal checks only the base line's open quantity.
* Field names sent for India-localisation fields (`GSTIN` on addresses, `ChapterID`, `GSTTaxCategory`) follow the SAP Service Layer metadata but **have not been verified against this company's live `$metadata`**. Verify with one test record in a test company before enabling.

## 8. Manual test plan (test company only)
1. Set `SapWrites:Enabled=true` and valid `SapServiceLayerCredentials` for a **test** company in that environment's config (never the live one).
2. As a user with Create rights: create Item `ZT-ITEM1` (group, batch managed no) → it opens. Open it again via search.
3. Create Supplier `ZT-SUP1` and Customer `ZT-CUS1`.
4. Purchase → Orders → New: supplier `ZT-SUP1`, item `ZT-ITEM1`, qty 10, warehouse, tax, delivery date → Create. Note DocNum.
5. Open that order → **Copy to Goods Receipt PO** → qty 4 → Create. Reopen the order: open quantity is now 6. Try copying qty 7 → refused.
6. Open the GRPO → **Copy to A/P Invoice** → Create.
7. Repeat 4–6 for Sales: Quotation → Order → Delivery → A/R Invoice.
8. Double-click Create once: only one document appears.
9. Switch to a role with View only: no New / Copy to; API returns 403.
10. Check the audit log rows for each step.
