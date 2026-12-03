# ERPNext manufacturing → Aquila PPC feature mapping

This file maps ERPNext Manufacturing concepts to where the same behaviour lives in the Aquila SAP B1 Business Hub. ERPNext was used as a **functional reference only**. No Frappe/ERPNext (Python or JavaScript) code was copied. No code was adapted from the reference PPC repository (`saimore1234/Prodcution-Plan-Control`), so no MIT attribution notice is needed. If code from that repository is adapted later, keep its MIT notice next to the adapted code.

SAP Business One is **read only** throughout. Every document below is a portal record in the portal database. SAP posting stays disabled, and no SAP B1 table is written.

## Documents

| ERPNext | Aquila | Number | Page | Backend |
|---|---|---|---|---|
| Material Request (from MRP / Production Plan) | MRP document, versions and approval | `MRP-000001` | `/ppc/mrp-runs/:id` | `Services/Ppc/Mrp/*` |
| Production Plan | Production plan | `PP-000001` | `/ppc/plans/:id` | `PpcPlanStore.cs` |
| BOM | Portal BOM (versioned), SAP BOM read only | — | `/ppc/bom/portal/:id`, `/ppc/bom/sap/:code`, `/ppc/bom/code/:code` | `Services/Ppc/Bom/*` |
| Work Order | Work order | `WO-000001` | `/ppc/work-orders/:id` | `ExecutionService.cs` |
| Job Card | Job card | `JC-000001` | `/ppc/job-cards/:id` | `ExecutionService.cs`, `JobCardExecution*` |
| Material Request (job card) | Material request | `MR-000001` | `/ppc/material-requests/:id` | `DocumentService.cs` |
| Stock Entry: Material Transfer for Manufacture | Material transfer document | `MT-000001` | `/ppc/material-transfers/:id` | `MaterialTransfers.cs` |
| Stock Entry: Manufacture (production part) | Production entry | `PE-000001` | `/ppc/production-entries/:id` | `ExecutionService.InsertReportAsync` |
| Stock Entry: Manufacture (receipt part) | Finished goods receipt | `FG-000001` | `/ppc/finished-goods/:id` | `MaterialService.ReceiveAsync` |
| Quality Inspection | Quality inspection | `QI-000001` | `/ppc/quality/inspections/:id` | `QualityService` |
| Stock Entry: Material Issue (scrap) | Scrap entry | `SE-000001` | `/ppc/quality/scrap/:id` | `DocumentService.cs` |
| (custom) rework | Rework order | `RW-000001` | `/ppc/quality/rework/:id` | `DocumentService.cs` |
| Sales Order | SAP sales order (read only) | SO number | `/ppc/sales-order/:docNum` → `/sales/orders/:docEntry` | read from SAP |

Every document number in lists, detail pages, reports and dashboard rows is a link. The mapping is centralised in `features/ppc/kit/links.tsx` (`docHref`, `DocLink`, `SalesOrderLink`, `BomLink`, `LinkedText`).

## Work Order settings (ERPNext Work Order → "Settings" section)

| ERPNext field | Aquila | Notes |
|---|---|---|
| Transfer Material Against (Work Order / Job Card) | `TransferAgainst` | `JobCard` requires job card execution. A work-order-level transfer is then refused. |
| Skip Material Transfer to WIP | `SkipTransfer` | Transfer and return are refused. Issue comes from the source warehouse after a stock check. Cannot be combined with job card transfer or "Transferred" backflush. |
| Backflush Raw Materials Based On (BOM / Material Transferred) | `Backflush` = `Manual` / `BOM` / `Transferred` | On the final production report, Issue and Consumption movements are created, linked to that report (`ReportId`), and reversed with it. Refused with a clear message when WIP holds too little. |
| Produce semi-finished goods for each operation | `FgPerOperation` + `OutputItemCode` per operation | Method C. `PpcSemiFinishedMoves` records the output into WIP and its use by the next operation. Reversal is refused once the next step has used it. |
| Process Loss Qty | `ProcessLossQty` on the finished goods receipt | Received = good − loss. The loss is ≥ 0 and less than the good quantity. |
| Use Multi-Level BOM, Planned Start/End, Expected Delivery, Actual Start/End, Source/WIP/Target/Scrap warehouses | Work order header ("Work order information") | |

Settings change only while the order is a Draft, or Released before any movement or report. Changes use an optimistic version check and are audited. The rules are in `Services/Ppc/Execution/ManufacturingMethods.cs` and tested in `PpcManufacturingMethodsTests.cs`.

### The three manufacturing methods

| Method | Execution | Finished goods |
|---|---|---|
| A: without job cards | Production is reported on the work order (and its steps) | Received on the work order |
| B: job cards | Each operation runs on a job card. Completing a job card never receives finished goods. | The last operation's good output is received on the work order |
| C: semi-finished per operation | Job cards; every step but the last produces its own item into WIP and the next step consumes it | Only the last step makes the finished item, received on the work order |

## Material model

Transfer ≠ Issue ≠ Consumption, as in ERPNext's "Material Transferred for Manufacturing" vs "Consumed Qty":

- **Transfer**: source → WIP. A document (`MT-`), all or partial lines, reversible, batch aware, idempotent through `RequestKey`.
- **Issue**: WIP → the operation.
- **Consumption**: what production used. It never exceeds what was issued.
- **Return**: WIP → source, and needs a reason.
- Cap = Required + scrap allowance. In WIP = Transferred − Returned − Issued.

The Work Order page shows these on separate **Material Transfer** and **Material Consumption** tabs.

## Work Order tabs (12)

Overview, BOM Components, Operations & Routing, Job Cards, Material Transfer, Material Consumption, Production Entries, Quality Inspection, Scrap & Rework, Costing, Documents, Audit History.

## Costing

ERPNext shows planned and actual operating cost on the Work Order and the Job Card. Aquila shows the same with `CostSummary` (planned, actual and variance), from BOM rates and workstation hour rates. A missing rate is shown as "—" with a warning and is **never** treated as zero or invented. Every figure is labelled "Portal estimate, not a SAP valuation". Nothing is posted to the GL or to SAP.

## Dashboards

- **MRP Dashboard** (`/ppc/mrp-workspace`, `GET /api/ppc/mrp-dashboard`):
  - 10 KPIs and 8 charts, all counted by the API under the chosen filters (sales order, customer, delivery dates, status, item, planner, warehouse).
  - Every KPI and chart point opens the filtered MRP list.
  - The sales order sync (reading SAP) and the MRP calculation are shown separately.
- **Production Dashboard** (`/ppc/production`, `GET /api/ppc/production-dashboard?days=`):
  - 19 KPIs, 9 charts and 8 operational lists, for a chosen period.

## Reports (27, CSV export on each)

| Part 14 report | Key |
|---|---|
| Work Order Summary | `work-orders` |
| Work Order Consumed Materials | `wo-consumed-materials` |
| Job Card Summary | `job-cards` |
| Production Achievement | `production-achievement` |
| Planned vs Actual Production | `planned-vs-actual` |
| Material Transfer Report | `material-transfer` |
| Material Consumption Report | `material-consumption` |
| Material Variance Report | `material-variance` |
| Stock in WIP | `stock-in-wip` |
| Machine Utilization | `machine-utilization` |
| Workstation Utilization | `workstation-utilization` |
| Operator Performance | `operator-performance` |
| Scrap Report | `scrap` |
| Rework Report | `rework` |
| Quality Report | `quality` |
| Production Delay Report | `production-delay` |
| Production Costing Report | `production-cost` |
| Schedule Revision Report | `schedule-revision` |
| Capacity Overload Report | `capacity-overload` |
| Production Reconciliation Report | `production-reconciliation` |

The catalogue also keeps the production register, operation efficiency, downtime, material requirement, material shortage, material return and material movement reports.

## Not implemented (ERPNext features with no counterpart yet)

- Subcontracting orders.
- Workstation groups.
- A global "Manufacturing Settings" page; settings are per work order.
- Posting stock entries to SAP (deliberately disabled).
