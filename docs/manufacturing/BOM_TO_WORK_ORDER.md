# BOM → Work Order (Manufacturing phase 1)

How a work order is made straight from a BOM, how its quantity is controlled against demand, and how it is linked to the documents around it.
ERPNext v15 manufacturing is the behavioural reference; the screens, services and tables are Aquila's own. Nothing here writes to SAP: work
orders, their BOM copy and every linked document live in the portal database, and SAP is only read (items, stock, sales order lines).

## 1. The workflow

1. **Open an active BOM** (Manufacturing → Masters → BOM → a BOM). Only a portal BOM that is *Active*, inside its effective dates and with at
   least one component can make a work order. Draft, inactive, archived, expired or not-yet-valid BOMs show *Create → Work Order* disabled with
   the reason, and the server refuses them as well (`ResolveAsync` / `Unusable`).
2. **Create → Work Order** opens a dialog on the BOM page:
   - fixed from the BOM: production item and description, BOM number and version, BOM status, company, stock UOM, operations;
   - set by the planner: quantity to manufacture, *Planned against* (an open SAP sales order line of the item, or none), planned start date,
     expected delivery date, source / WIP / finished-goods warehouses, *Use multi-level BOM*, execution (job cards or direct, when the BOM has
     operations);
   - the materials table, operation time, planned end and estimated costs are the server's own preview (`POST /api/ppc/work-orders/preview`),
     recalculated as the fields change.
   *Open the full work order form* still leads to the existing wizard for the less common choices (routing, priority, planner, remarks).
3. **Create work order** saves a **Draft** work order and opens it. It carries an immutable copy of the BOM version (`BomSnapshot`) with its
   exploded materials and its operations; later BOM versions never change it (a draft can be switched to another version only by naming it).
4. From there the existing lifecycle applies: Release (with or without job cards), production, completion, close (see §5).

## 2. What is copied into the work order

| From the BOM | In the work order |
| --- | --- |
| BOM code + version | `BomSource`, `BomRef`, `BomVersion` and the full document in `BomSnapshot` (JSON) |
| Component lines | `PpcWorkOrderMaterials`: per unit = line quantity ÷ BOM quantity (scrap kept as its own %), required = per unit × work order quantity |
| Multi-level (BOM setting, or the dialog's choice) | sub-assemblies that have their own default BOM are replaced by their materials, scrap included, recursively; a loop is refused |
| Operations | `PpcWorkOrderOperations`: sequence, operation, workstation, setup and run minutes, batch size, fixed time, hour rate, quality check, dependency |
| Schedule | planned start from the dialog; planned end from the workstation calendar (`ScheduleAsync`) |

The explosion is the existing engine (`BomService.ExplodeAsync` + `Scale`), the same one MRP, the production plan and costing use.

## 3. Quantity control against demand

A work order made from a BOM can be planned **against a sales order line** or **without a sales order**.

- **Without a sales order**: no demand limit. The quantity is the planner's decision; the BOM's Work Orders tab lists it under
  *Without a sales order*.
- **Against a sales order line**: the line must be open in SAP, for the same item. What may still be planned is

  ```
  remaining = open quantity in SAP − on production plans − on work orders made from a BOM − covered by an MRP
  ```

  with the existing rule that a line an MRP has processed belongs to the MRP route (remaining 0), and a line claimed by both PPC planning and an
  MRP is a *Planning Exception* (remaining 0) until one is cancelled. Cancelled work orders give their quantity back.

**Example.** Sales order line open = 1,000. Work order 1 = 500, work order 2 = 300 → remaining = 200. Another work order of 500 is refused:
*"Sales order 9300 line 1 (BW-FG): only 200 of the open 1000 is left to plan (800 on WO-000001, WO-000002). Nothing was saved."* A work order of
200 is accepted; after it, even 1 is refused.

**Where it is enforced.** On the server, inside the saving transaction, under the company lock (`PpcLock`) that production plans and MRP approval
also take (`ExecutionService.CheckDemandAsync` → `DemandCoverage`). Eight planners asking for the last 150 of 200 at the same moment get exactly
one work order (test `Two_planners_creating_at_the_same_moment_cannot_both_take_the_last_units`). The dialog shows the same figures and blocks an
over-quantity before sending, but it is never the only check.

**Both directions.** `DemandCoverage` now counts work orders made from a BOM as a third planning route, so the production plan screen and its save
check see them too (a plan for a line already taken by BOM work orders is refused, and the sales order selector shows the WO numbers).

**Retries.** The dialog sends one request key per opening. The same key sent twice (double click, a retry after a lost answer) returns the work
order the first request made (`PpcWorkOrders.RequestKey`, unique per company).

## 4. BOM page: quantities and linked work orders

- A strip above the tabs: **Planned on work orders**, **Completed**, **Rejected**, **Still open**, **Work orders** (+ cancelled), over every work
  order made from any version of the BOM, cancelled ones left out. Completed/rejected are each work order's own totals from its production
  reports; *still open* is the remaining quantity of work orders that are not completed, closed or cancelled.
- **Work Orders tab**: the demand the work orders are planned against (each sales order line with its open quantity, what is on these work orders,
  what is planned elsewhere and what is left; production plan / MRP plan lines with their limit; *Without a sales order*), and the list of linked
  work orders (status, BOM version, quantity, completed, rejected, remaining, sales order, plan / MRP, dates). Every row opens the real page.
- API: `GET /api/ppc/work-orders/by-bom?source=Portal&code=BOM-000001`.

## 5. Work order screen

Existing tabs, kept (renaming them would break links and the shop-floor habits): **Overview** (production item, quantities planned / completed /
rejected / remaining, progress, source documents, planned and actual dates, operations and material summaries, planned vs actual cost), **BOM
Components** (materials with readiness), **Operations & Routing** (operations, schedule, machines), **Job Cards**, **Material Transfer**,
**Material Consumption**, **Production Entries**, **Quality Inspection**, **Scrap & Rework**, **Costing**, **Connections** (was *Documents*),
**Audit History**. The overview now links the sales order line and an SAP BOM, and shows when the BOM was exploded multi-level.

**Connections** (`GET /api/ppc/work-orders/{id}/connections`), read from the database, each entry opening its own page:

| Group | Kind | Opens |
| --- | --- | --- |
| Source | BOM (the exact version) | `/ppc/bom/portal/{id}` or `/ppc/bom/sap/{code}` |
| Source | Sales order (+ line) | `/ppc/sales-order/{docNum}` |
| Source | Production plan / MRP | `/ppc/plans/{id}` / `/ppc/mrp-runs/{id}` |
| Production | Job cards, production entries, finished goods receipts | their detail pages |
| Material | Material requests, material transfers | their detail pages |
| Material | Material issues & consumption | the work order's Material Consumption tab (these rows have no page of their own) |
| Quality | Quality inspections, scrap entries, rework orders | their detail pages |

An empty kind says *None*; no link is ever made up.

## 6. Status rules (unchanged, verified)

Draft → Released → In progress (first production) → Completed → Closed; On hold from Released / In progress; Cancelled from Draft, Released,
In progress or On hold. Any other move is refused. Completing needs production reported, no job card in progress, no open rework, no material left
at an operation, passed quality checks on quality-checked steps, and — when units are still outstanding — a reason and the approve permission
(*close short*). Cancelling needs a reason and no material in WIP or received finished goods. No status change creates a stock movement or a SAP
document.

## 7. Database

`db/034_PpcWorkOrderDemand.sql` (rollback `034_PpcWorkOrderDemand_rollback.sql`), additive and re-runnable:

- `PpcWorkOrders.SoDocEntry`, `SoLineNum` — the SAP sales order line a BOM work order is planned against (`SalesOrderNum`, `CustomerCode` are
  filled from it);
- `PpcWorkOrders.RequestKey` + unique filtered index `UX_PpcWorkOrders_RequestKey (CompanyCode, RequestKey)`;
- `PpcWorkOrders.UseMultiLevel` — the dialog's multi-level choice;
- indexes `IX_PpcWorkOrders_SalesLine`, `IX_PpcWorkOrders_Bom`.

Apply after a backup (the local development database was backed up to
`SapB1Portal_Dev_pre034_<timestamp>.bak`, verified with `RESTORE VERIFYONLY`, before 034 was applied).

The rollback was checked on a throwaway LocalDB database (never on the Dev database): 034 applied twice → 4 columns, 3 indexes, a
duplicate request key refused; rollback applied twice → 0 columns, 0 indexes, every work order row, quantity and `SalesOrderNum` kept;
034 applied again afterwards → 4 columns, 3 indexes.

## 8. Tests

`SAPB1.Api.Tests/PpcWorkOrderFromBomTests.cs` (made-up SAP rows, temporary tables):

1. creation from an active BOM: snapshot, scaled materials with scrap and UOM, operations in sequence with workstation/times/batch/rate, schedule;
2. draft, inactive and other-item BOMs refused by the server;
3. multi-level explosion only when chosen;
4. several work orders against one sales order line (500 + 300 → 200 left; 500 refused; cancel gives back; an edit cannot exceed; an edit keeps its line);
5. a line covered by an MRP, or partly by a production plan, cannot be planned twice (and the plan sees the BOM work orders);
6. concurrent creation: exactly one of eight succeeds;
7. the same request key makes one work order;
8. BOM usage totals (planned / completed / rejected / open, cancelled left out) and demand rows;
9. a new BOM version never changes an existing work order;
10. connections BOM → work orders and work order → BOM version, sales order, production entries (whose page links back).

Run the backend suite with the E2E demo host stopped (`Get-Process SAPB1.PpcDemoHost | Stop-Process`): the demo host synchronises
sales orders every 10 s on the same LocalDB and takes the same `mrp-sync:AOPL` lock, so a test's manual sync can meet a 409 "already running".

Browser: `e2e/tests/bom-create-order.spec.ts` (dialog, materials follow the quantity, draft saved, Connections → BOM, BOM Work Orders tab, release
and job cards; sales order line limit in the dialog and on the server), `workorder-module.spec.ts` (Connections tab).

## 9. Not in phase 1

- The dialog does not choose a routing for a BOM without operations, nor priority / planner / remarks; *Open the full work order form* does.
- The browser tests cover portal BOMs; the same dialog and usage tracking are offered on a SAP production BOM (read only, no version number).
- Material issues and consumption rows open the work order's tab, not a page of their own.
- Manufacturing settings for default WIP / finished-goods warehouses do not exist yet: the dialog takes them from the BOM and the sales order line.
