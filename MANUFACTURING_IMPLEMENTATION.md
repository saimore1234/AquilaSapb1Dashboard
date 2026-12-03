# Manufacturing implementation: what exists, what does not

For: developers and the project owner. Last verified: 1 December 2026. Details of the planning module: `SAPB1WebPortal/docs/ppc/README.md`.

**Integration boundary:** planning reads SAP and **never writes to it**. Plans, proposals, decisions and schedules are portal records. Creating any SAP document from planning is not implemented.

States used below: **Done** (built and tested on made-up data) · **Partial** · **Not built**.

| Area | State | What exists | Missing |
|---|---|---|---|
| A Dashboard | Partial | SAP production orders: counts, delayed, shortages, charts, filters, plan counts | Job cards, WIP, scrap, rejections |
| B BOM | Partial | List, search, multi-level explorer with expand/collapse, quantities, warehouses, by-products, circular and missing markers, CSV export, comparison of two BOMs | Portal planning copies of a BOM; component availability inside the explorer (shown in MRP) |
| C Production plan | Done | Number `PP-000001`, header and lines, Draft → Planning → Review → Approved; reject and cancel with reason; close; history; optimistic concurrency | Separate finished-goods and component warehouses per plan; linked work orders; progress |
| D Sales order demand | Done | Open lines, remaining and already-planned quantity, selection across pages, manual demand; **server refuses planning more than is open**, over all plans and concurrent saves | Delivered quantity column; consolidating lines into one |
| E Production planning | Partial | Quantities, dates, warehouse, priority, notes, validation, approval | BOM choice (SAP B1 has one production BOM per item); work order proposals as separate objects (MRP "Make" proposals serve this) |
| F MRP | Done | Netting, multi-level explosion, aggregation, warehouse pooling, supply rules, shortages, Buy / Make / Review, saved run history | Planning horizon filter on demand, transfer suggestions, minimum order quantities, item group |
| G Proposals | Done | Save a run (server recalculates), one per short material, edit quantity/date/warehouse, approve, reject with reason, withdraw, mark handled, supersede undecided duplicates, confirm before approving the same material twice, CSV | Creating SAP documents from them |
| H Work orders | Done (portal only) | From approved plan lines, with BOM and routing snapshots; release, hold, resume, complete, close short, cancel; job card or direct execution. SAP production orders stay a read-only list | Creating SAP production orders, material issue and receipt |
| I Job cards, operations | Done (portal only) | Operations per step, job cards with operator and supervisor, start, pause, partial and rejected quantities, shop floor screen | Rework, downtime, over-production |
| J Scheduling | Partial | Gantt: draft plan lines move and resize with confirm and undo; late / past / lead-time warnings; SAP orders locked. A production calendar and per-workstation availability exist | Gantt does not use the calendar yet; dependencies, overlap and workstation conflicts |
| K Production masters | Done | Operations, workstations, routings with versions, departments, shifts (across midnight), calendar, operator assignments; audit history | Job card assignment, actual utilization, capacity planning |
| L Shop floor | Partial | List of released, running and paused job cards with their actions | Operator-specific view, scanning, production tracking board |
| M Material movements | Not built | | Must go through SAP business objects, with a test company |
| N Quality | Not built | | |
| O Subcontracting | Not built | SAP configuration not inspected | |
| P Reports | Partial | CSV from plans, production orders, MRP, purchase suggestions, proposals, BOM | Production, efficiency, downtime, scrap, capacity reports |
| Q Permissions | Partial | Module `PPC`: View, Create, Edit, Delete, Approve; salesperson-limited logins refused; plan history and proposal decisions keep who and when | Separate schedule, SAP-transaction and report permissions; predefined roles; history of every proposal edit |

## SAP data read

`OITM, OITB, OITT, ITT1, OITW, OWHS, ORDR, RDR1, OPOR, POR1, OWOR, WOR1, OCRD`. Column list in `docs/ppc/README.md`. No SAP object is created or changed.

## Portal tables

| Script | Tables |
|---|---|
| `015_Ppc.sql` | `PpcPlans`, `PpcPlanLines`, `PpcPlanHistory` |
| `016_PpcMrpProposals.sql` | `PpcMrpRuns`, `PpcMrpProposals` |

| `018_PpcExecution.sql` | `PpcWorkOrders`, `PpcWorkOrderMaterials`, `PpcWorkOrderOperations`, `PpcJobCards`, `PpcProductionReports` |
| `017_PpcMasters.sql` | `PpcDepartments`, `PpcShifts`, `PpcWorkstations`, `PpcOperations`, `PpcOperators`, `PpcCalendarExceptions`, `PpcWorkingWeek`, `PpcRoutings`, `PpcRoutingOperations`, `PpcMasterAudit` |

All are additive, run by hand by a database administrator, with rollback scripts.

## Rules worth knowing

- A cancelled plan frees its sales order quantity. A closed plan still counts as planned.
- A proposal's calculated quantity never changes; the edited quantity may not exceed ten times it.
- Approving records a decision only. "Handled" is a person's statement; the portal does not check SAP for it.
- MRP does not subtract approved proposals from new requirements. It shows what is already approved and asks before approving more.

## Next, in order

1. Job card and operation design (needs the owner's decision on portal-only records and how production is reported today).
2. Use the production calendar and workstations for conflict checks on the Gantt.
3. SAP production order creation through the Service Layer, only with a SAP test company.
