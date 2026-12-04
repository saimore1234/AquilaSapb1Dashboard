# Production plan: open sales orders → finished goods → sub-assemblies → raw materials

Status: implemented on `feature/production-masters`, uncommitted (2026-12-03). It runs in the portal database only. SAP is only read. Approval creates **draft portal** work orders and purchase requests. No SAP document is created.

The screen follows ERPNext's *New Production Plan* and is the main way to create a plan in PPC.

- **New plan:** `/ppc/plans/new`. You can open it from **Production Plans → New Production Plan**, or from the Planning menu.
- **Existing plan:** `/ppc/plans/:id/production`. The plan detail page links to it with **Open production plan**.

## Flow

| Step | Button | What happens |
|---|---|---|
| 1 | **Get Sales Orders** | Lists open SAP sales orders (see "Sales order selection" below). Nothing is selected until the planner selects it. |
| 2 | **Get Finished Goods for Manufacture** | Uses **only the selected orders**. For each open line it offers the **remaining** quantity (see "Planning eligibility"). Each line carries the BOM it resolves to: the Item Planning default portal BOM, otherwise the item's default. It skips, with a reason, any line that is already fully planned, is not a manufactured item, or has no usable BOM. You can also add manual rows. |
| 3 | **Get Sub Assembly Items** | Explodes the BOMs level by level (see "Sub-assembly rules" below). Each row is either **In House** or **Subcontract** (from Item Planning). |
| 4 | **Get Raw Materials for Purchase / for Transfer** | Works out raw materials for the assembly rows and the sub-assembly rows (see "Raw material rules" below). |
| 5 | **Save** | Saves the plan as a Draft. It uses the plan's existing validation and over-planning lock (see "Plan validation on save" below). |
| 6 | **Submit** | Moves the plan Draft → Planning → Review. |
| 7 | **Approve** | Needs PPC *Approve* on plans. Moves the plan Review → Approved, then runs the **hand-off**. |

The plan's existing status endpoint (`PUT /api/ppc/plans/{id}/status`) also runs the hand-off when it approves a plan that has options. Plans made the old way (with no options) are unchanged.

The Get buttons only calculate. Nothing is stored until you press **Save**.

### Sales order selection

- **Search** by SO number, customer code or customer name. The list filters as you type.
- **Filters** (server side): delivery date range, customer, item and warehouse.
- **Show**:
  - **All Eligible Sales Orders** (the default): orders with a quantity left to plan.
  - **MRP Processed**: orders with an open or approved MRP.
  - **PPC / Production Plan Processed**: orders on a non-MRP production plan.
  - **All Sales Orders**: every open order.
- With *All Eligible*, two checkboxes (both off by default) also list orders already processed:
  - **Include Sales Orders already processed through MRP**
  - **Include Sales Orders already processed through PPC / Production Plan**
- Listing an order is not the same as being able to plan it. An order with nothing left has its checkbox disabled, and the tooltip says why.
- **Select All** selects every shown order that can be planned. **Clear Selection** clears the selection. The selected count and the quantity left to plan are always shown. Orders selected but hidden by the search stay selected and are counted.
- **Each order shows:**
  - SO number, customer code and name, posting date and delivery date
  - the number of lines
  - ordered, delivered, open, planned and left-to-plan quantities
  - its planning status, with the MRP and plan numbers that cover it
- The arrow opens the **line breakdown**:
  - ordered, delivered / closed and open
  - on production plans, covered by MRP and on work orders
  - remaining, and the line status
  - any exception or note
- Statuses:
  - Not Planned, Partially Planned, MRP Processed, PPC / Production Plan Processed, Fully Planned
  - Work Order Created, In Production, Completed, Cancelled / Closed
  - Planning Exception

### Planning eligibility (one rule for the list, Get Finished Goods, save and MRP approval)

The rule is in `Services/Ppc/DemandCoverage.cs`. For each open SAP sales order line:

```
delivered        = ordered − open                                   (SAP)
plannedByPlans   = Σ quantity on non-cancelled, non-MRP production plan lines for the line
coveredByMrp     = min(open, max(open qty the MRP calculated for the line, MRP hand-off plan lines))
                   MRP = the sales order's MRP if it is open (Calculating / Draft / PendingReview / NeedsCorrection),
                   or approved and not cancelled. Rejected or cancelled without an approval: no cover.
if plannedByPlans > 0 and coveredByMrp > 0  → Planning Exception: covered = min(open, max(both)), remaining = 0
else covered     = min(open, plannedByPlans + coveredByMrp)
     remaining   = 0 when the MRP covers the line, otherwise open − plannedByPlans − coveredByMrp
```

- **One route per line.** A line the MRP calculated belongs to the MRP. If the MRP covers only part of it, the line gets a note: "recalculate the MRP". The rest is not planned here. Nothing is counted twice.
- **Overlap.** A line claimed by both routes is an exception. The portal cannot tell whether the two cover the same demand, so nothing more is planned until one of them is cancelled or rejected.
- **Revalidation under the company lock.** The plan store's save (`CheckNotOverPlannedAsync`) and MRP approval both take the same company lock (`PpcLock`).
  - On save, a line is refused if it is in exception or MRP-processed, or if its quantity is more than the remaining quantity.
  - On approval, the MRP preview lists `planOverlaps`: production plan lines already on this order. While the MRP can be edited they are approval blockers, and approval checks them again inside its locked transaction.
- **Cancelled and closed orders.** They are not in the open-orders list. A selected order that has closed meanwhile is skipped as *Cancelled / Closed*, and saving a line of it is refused.

### Finished goods / sub-assemblies / raw materials

The three sections are titled and badged **FG**, **SFG** and **RM**, always in that order.

- **FG (finished goods):** the item, and the BOM.
  - Quantities: ordered, delivered, open, already planned, planned.
  - Also: UOM, Make / Buy, warehouse, planned start, required date, sales order and line status.
- **SFG (sub-assemblies):** the item, its parent item and BOM level.
  - Also: target warehouse and schedule date.
  - Quantities: gross, from stock, required.
  - Also: the BOM and the manufacturing type.
- **RM (raw materials):** the existing columns.
  - The supplier shows **Missing Supplier** when none is known.

Classification comes from the BOM, never from an item-code prefix:

- **FG:** the sales order item (BOM level 0).
- **SFG:** made below a finished good from its own BOM (Manufacture or Subcontract).
- **RM:** everything else.

The same rule is used on the MRP screens (`ItemCategory` in `MrpModels.cs`) and on the plan detail page.

### Sub-assembly rules

- A component is a sub-assembly when it is made and has a usable BOM. "Made" means Item Planning says Manufacture or Subcontract; if the item has no Item Planning, it means SAP's procurement method is Make.
- Phantom items are exploded in place.
- Circular BOMs are refused.
- **Skip available sub assembly items:** stock is used first. Available stock means on hand less committed in the target warehouse. It is used up across rows, so two rows never count the same stock. Only the rest is made.
- **Consolidate:** gives one row per item, warehouse, type and BOM, instead of one row per parent.
- **Sub assembly warehouse:** the default is the parent's warehouse.
- **Schedule date:** the parent's planned start.
- A subcontracted part's own components are exploded only when **Include subcontracted items** is ticked.

### Raw material rules

- A component that already has its own sub-assembly row is not exploded again from its parent.
- If there are no sub-assembly rows, made components are exploded through to their materials.
- Rows are grouped by item and warehouse. The warehouse is the **Raw materials warehouse** option, otherwise the BOM line's warehouse, otherwise the parent's warehouse.
- **Required quantity:** BOM quantity + safety stock (if ticked) − available stock. Available stock is on hand less committed, unless **Ignore available stock** is ticked.
- **Safety stock:** taken from Item Planning, otherwise SAP's minimum stock for the warehouse.
- **Minimum order quantity** (purchase only, if ticked): Item Planning's minimum order and order multiple are applied.
- **Non-stock lines** are requested in full, and only when **Include non stock items** is ticked.
- **Transfer rows** also show how much other warehouses hold. A warning appears when that is not enough.
- Every row shows its calculation with the real figures.

### Plan validation on save

- A sales order line is checked against SAP's open quantity.
- No two plans can together take more than a line's open quantity.
- Item, warehouse and customer are taken from SAP.
- A sub-assembly line can never be a sales order line.

## Hand-off (approval)

The hand-off is safe to repeat. **Make missing documents** (`POST …/{id}/handoff`) runs it again.

- **Draft work orders** are created for the open quantity of every assembly row and every **In House** sub-assembly row. Sub-assemblies come first, deepest level first.
  - Each order carries the plan, the plan line, and the line's BOM.
  - The raw materials warehouse, if set, becomes the source warehouse.
  - JobCard mode is tried first, then Direct.
  - A line never gets more than its own quantity.
  - A line that cannot get an order is reported, not hidden.
- **Draft portal purchase requests** (`Source = 'Plan'`) are created for **Purchase** rows with quantity above 0, and for **Subcontract** sub-assemblies.
  - There is one request per supplier and warehouse. The supplier is the preferred supplier from Item Planning, otherwise SAP's preferred vendor. Otherwise the purchase manager chooses one.
  - Every line has a unique source reference (`PP{plan}-M{row}` or `PP{plan}-L{line}`), so a line is never requested twice.
  - Each material row is linked to its request.
- **Transfer** rows are information for the stores. The job card's material transfer moves the stock.

## APIs (`/api/ppc/production-plans`)

| Method | Path | Permission | Notes |
|---|---|---|---|
| GET | `sales-orders?from&to&customer&item&warehouse&search&view&includeMrp&includePpc` | View | open SAP sales orders, grouped by order, with line-level coverage and status. `view` = Eligible (default), Mrp, Ppc or All |
| POST | `finished-goods` `{ salesOrders, planId? }` | View | assembly rows and skipped lines |
| POST | `sub-assemblies` `{ assemblies, options }` | View | calculation only |
| POST | `raw-materials` `{ assemblies, subAssemblies, options, materialType }` | View | calculation only |
| GET | `{id}` | View | the plan (lines, options, materials, history) and its hand-off documents |
| POST / PUT | `` / `{id}` | Create / Edit | save the whole plan (version-checked) |
| POST | `{id}/submit` `{ version }` | Edit | → Review |
| POST | `{id}/approve` `{ version }` | Edit + plans *Approve* | → Approved, then hand-off |
| POST | `{id}/handoff` | Edit | makes only what is missing |

## Database: `033_PpcProductionPlanning.sql` (rollback `033_PpcProductionPlanning_rollback.sql`)

The migration only adds things, and it is safe to re-run.

| Object | Change |
|---|---|
| `PpcPlans` | adds `OptionsJson` and `GetItemsFrom` |
| `PpcPlanLines` | adds `LineType` (Assembly / SubAssembly, default Assembly), `BomLevel`, `ParentItemCode`, `ManufacturingType`, `BomSource`, `BomRef`, `BomVersion` and `Uom` |
| `PpcPlanMaterials` (new) | the raw material rows: type, BOM quantity, available quantity, safety stock, minimum order, quantity to request, required by, supplier, calculation, and the linked request |
| `PpcPurchaseRequests`, `PpcPurchaseRequestLines` | add `PlanId` |

Before 033 is applied, plans work exactly as before. A production plan with options is refused, with a message naming the script.

Applied to `SapB1Portal_Dev` after a verified copy-only backup (`SapB1Portal_Dev_pre033_20261203_161910.bak`). It ran twice. Plans, plan lines, work orders, purchase requests and request lines all had the same row counts before and after: 10, 19, 34, 3 and 9.

## Tests

- **Backend:** `SAPB1.Api.Tests/PpcProductionPlanTests.cs`, 5 tests.
  - Sales orders: filters, and the quantity left to plan.
  - Finished goods: BOM per line, and non-made items skipped.
  - Sub-assemblies:
    - skipping available stock (20 needed, 4 in stock, 16 made)
    - one row per parent versus consolidated
    - subcontract rows
  - Raw materials:
    - stock, safety stock, minimum order (48 raised to 50) and non-stock lines
    - subcontracted materials when ticked
    - stock ignored when ticked
    - multi-level explosion when there are no sub-assembly rows
    - Transfer rows showing other warehouses' stock
  - Save and approval:
    - over-planning refused, and Get Finished Goods says the line is already planned
    - submit, and the approval permission (403 without it)
    - hand-off: 2 draft work orders, 2 draft purchase requests split by supplier, a subcontracted part requested
    - hand-off repeated: nothing new is made
    - approved plan is locked
    - SAP is untouched
  - Approval through the old status endpoint also runs the hand-off; a simple plan is unchanged.
- **Sales order selection and coverage** (`PpcProductionPlanTests.cs`, 4 more tests, cases 1–14 of the spec):
  - several orders listed with lines and status
  - one, two and all orders selected, and an unselected order never added
  - search by SO number and by customer
  - a fully planned order hidden by default
  - Include MRP, Include PPC and both together, plus the Mrp / Ppc / All views
  - a partly planned line offers only its remaining quantity
  - a plan and an MRP on the same line make one exception, counted once (10, not 16)
  - cancelled and closed orders never planned
- **Browser:** `e2e/tests/production-plan.spec.ts`. The order's automatic MRP is rejected first, because the order belongs to the MRP route until then. It covers sales order → Get Sales Orders → finished goods → sub-assemblies → purchase and transfer materials → save → over-planning check → submit → approve → hand-off work orders → open the work order. It also checks the layout on a laptop and a phone.

## Known limits

- The delivered quantity is ordered − open, as SAP has it. A line closed without delivery counts as delivered / closed. The portal has no separate cancelled quantity per line.
- Only open sales orders are read from SAP. *Cancelled / Closed* appears only for a selected order that closed after it was listed. The **All Sales Orders** view does not list closed orders.
- An order whose lines are covered by an MRP is planned through that MRP. To plan it on the production plan screen instead, reject the MRP first.

- Get Items From supports Sales Order and manual rows. Material Request is not offered, as agreed.
- Sub-assembly lead time is taken from Item Planning or SAP as whole days before the parent's start. Machine capacity is not considered here. The work order and the Gantt schedule it.
- A Transfer row does not create a document. The stores move the material through the job card or material transfer.
- Purchase request currency is left empty for the purchase manager to set.
