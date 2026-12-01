# Production Planning (PPC) and MRP

For: developers and whoever releases the portal. Written 30 November 2026.

**In one line:** planning screens, an MRP calculation and draft scheduling that **read SAP and never write to it**. Spot-checked read-only against a real SAP company through a local preview. Not deployed.

## 1. What is built

| Area | State |
|---|---|
| Dashboard | SAP production orders by due date: 8 figures, 5 charts, delayed list, filters, plan counts |
| Sales order planning | Open sales order lines, selection, quantities, draft plan or direct MRP run |
| Production plans | Create, edit, delete draft, search, filter, export. Draft → Planning → Review → Approved, with history |
| MRP | Netting, multi-level BOM explosion, circular BOM detection, shortages, timeline, purchase recommendations, CSV |
| Work orders | SAP production orders, read only, with CSV. Detail opens the existing Production Order page |
| Gantt | Day / week / month, grouping, filters, drag, resize and keyboard moves of draft plan lines, confirm and undo. SAP orders locked |
| Permissions | New module `PPC`: View, Create, Edit, Delete, Approve (appears in Administration → Roles) |
| Item Master, BOM Explorer, Inventory by Warehouse, Open Supply | Read-only views of SAP items, production BOMs (all levels), stock per warehouse, open purchase and production orders |

## 2. Not built

- **Job cards.** SAP B1 has no job card document, and the portal holds no operation data.
- **Capacity planning** and resource conflicts. Resource lines in BOMs are ignored, with a warning. No capacity figure is estimated.
- **Creating work orders or purchase documents** in SAP. The step "Work Orders Generated" does not exist.
- Overlap and sequencing checks, dependencies between bars, and any automatic optimisation.
- Forecast demand and backlog as sources (sales orders and manual demand only).
- Scrap percentages, BOM versions, alternative items, minimum order and multiple quantities, stock in other warehouses.
- "Production planner" filter. Excel (`.xlsx`) export: CSV only.

## 3. How MRP calculates

Per item and warehouse (or per chosen pool of warehouses), earliest requirement first:

```
other committed = max(0, OITW.IsCommited - the sales order quantity being planned)
free stock      = OnHand - other committed - MinStock
from stock      = taken from max(0, free stock)
open supply     = counted purchase lines + counted production orders, less any negative free stock
net requirement = gross demand - from stock - from open supply
order date      = required date - OITM.LeadTime
```

A shortfall against **other** demand is used up from supply first, but what is still short there is not added to this run.

**Supply rules** (on the MRP screen):

| Rule | Default |
|---|---|
| Count open purchase and production orders dated no more than N days ago | 30 |
| Count Planned production orders (Released are always eligible; disassembly orders never) | Yes |
| Ignore stock committed to production orders older than N days | No (SAP's committed figure is used) |
| Plan chosen warehouses as one pool | No (each warehouse on its own) |

- Only the **net** quantity of a made item is exploded. Components are needed on the parent's order date.
- Only production BOMs are exploded; SAP B1 production BOMs have no version number. Negative lines are by-products: shown, never demand or supply.
- Phantoms pass through. Resource lines are ignored. Make or Buy follows `OITM.PrcrmntMtd`.
- The BOM tree shows gross quantities. Shortage is netted per item across all branches.

**Stock views:** Free = OnHand − IsCommited. Available = OnHand − IsCommited + OnOrder (the SAP B1 item master figure).

## 3a. Over-planning and proposals

- A sales order line cannot be on non-cancelled plans for more than its open quantity. Checked in the saving transaction under a per-company lock.
- Plan states: Draft, Planning, Review, Approved, then Closed; Cancelled from Draft or Planning. Rejecting and cancelling need a reason.
- **Save as proposals** recalculates on the server and stores one proposal per short material (`016_PpcMrpProposals.sql`). The same save sent twice is stored once.
- A later run supersedes undecided proposals for the same material, warehouse and date. Approved ones stay; approving the same material again needs confirmation.
- Quantity may be edited up to ten times the calculated figure. Approve, reject and withdraw need `PPC.Approve`.
- Approving creates nothing in SAP. "Handled" is recorded by a person and not verified.

## 4. SAP data read

Columns confirmed to exist in the SAP company database used for validation:

`OITM` (`ItemCode`, `ItemName`, `InvntryUom`, `InvntItem`, `SellItem`, `PrchseItem`, `PrcrmntMtd`, `ItmsGrpCod`, `Phantom`, `LeadTime`, `MinLevel`, `CardCode`, `frozenFor/From/To`, `OnHand`, `IsCommited`, `OnOrder`) · `OITB` · `OITT` (`TreeType`, `Qauntity`, `ToWH`, `UpdateDate`) · `ITT1` (`Father`, `ChildNum`, `Code`, `Quantity`, `Warehouse`, `Type`) · `OITW` (`OnHand`, `IsCommited`, `OnOrder`, `MinStock`) · `OWHS` (`WhsName`, `Inactive`, `Nettable`) · `ORDR`/`RDR1` (`OpenInvQty`, `ShipDate`, `LineStatus`) · `OPOR`/`POR1` (`InvQty`, `OpenInvQty`, `ShipDate`) · `OWOR` (`Status`, `Type`, `StartDate`, `DueDate`, `PlannedQty`, `CmpltQty`, `OriginAbs`, `OriginNum`) · `WOR1` (`PlannedQty`, `IssuedQty`, `ItemType`) · `OCRD`

`OIBQ` (bin locations) is not used.

### Data quality

Results depend on SAP data: dates of open purchase and production orders, stock committed to old orders, item lead times, preferred vendors,
production BOMs for items set to Make, and frozen items. Have a planner check them before acting on a recommendation.

## 5. API

All under `/api/ppc`, all needing sign-in, `PPC.View`, and a login **not** limited to particular salespersons.

| Call | Also needs |
|---|---|
| `GET dashboard`, `orders`, `demand`, `plans`, `plans/{id}`, `gantt` | |
| `POST plans`, `POST mrp/run` | `PPC.Create` |
| `PUT plans/{id}`, `PUT plans/{id}/status`, `PUT gantt/{planId}/lines/{lineId}` | `PPC.Edit`; approving or reopening also `PPC.Approve` |
| `DELETE plans/{id}?version=` | `PPC.Delete`; drafts only |

A save names the `version` it was made from; a stale one gets 409. Plans are limited to the signed-in company.

## 6. Local preview on real data

```powershell
cd SAPB1WebPortal
powershell -ExecutionPolicy Bypass -File .\Start-PpcDemo.ps1            # real SAP data, read only
powershell -ExecutionPolicy Bypass -File .\Start-PpcDemo.ps1 -NoBuild   # restart without building
powershell -ExecutionPolicy Bypass -File .\Start-PpcDemo.ps1 -Demo      # made-up data
```

- Opens `http://127.0.0.1:5098/preview`, this machine only, with an access key printed in the window.
- SAP is read through `CompanyConnectionStrings:AOPL` in user secrets. The preview **refuses to start reading** if that login can change anything. Each statement must also be a single `SELECT`.
- Reads use `READ UNCOMMITTED`, so SAP users are never kept waiting; a figure can include a change being saved at that instant.
- Plans made in the preview are temporary tables in `tempdb` and vanish when it stops.
- If SAP cannot be read it shows an error. It never switches to made-up data.

## 6a. Releasing

1. Back up the portal database and try `db/015_Ppc.sql` on a copy first. It is **not** applied automatically. Rollback: `015_Ppc_rollback.sql` (deletes the plans). Until it is run, plan screens say it is needed; the other screens work.
2. Compare the dashboard, a demand list and one MRP run with SAP for a few known items.
3. Grant `PPC` permissions to roles. Only full-access roles see the module until then.
4. The branch also contains unfinished notification work: build a release from the live baseline plus only the intended changes.

## 7. Limits

A search over all items takes a second or two. 500 lines per plan or MRP run, 5,000 items per run, 30 BOM levels, 5,000 orders on the dashboard, 500 Gantt bars, 500 rows per CSV of plans or orders. Dashboard shortages compare open-order component need with stock on hand only (no incoming supply), up to 500 items. Plan list column sorting orders the page shown.

## 8. Reference project

`Prodcution-Plan-Control` is a Frappe / ERPNext app (Python), so none of its code is used.

| Taken from it as an idea | Done differently here |
|---|---|
| One netting engine, pure and testable; parents-first processing; only net shortage exploded; supply to earliest need first | Reads SAP B1 tables; committed stock handled through `IsCommited` rather than ERPNext reservations |
| Make / Buy from the item master, "review" when unclear; BOM loops are errors | Phantom items added |
| Draft-only scheduling, version token against stale saves, history of changes | SAP orders are never rescheduled |
| Gantt written in-house; no invented capacity | React, within the portal's design system |

Not carried over: automatic runs on document submit, draft document creation, MRP approval dialog, supply allocation between orders, machine recommendation, workstation changes, job cards, workload.
