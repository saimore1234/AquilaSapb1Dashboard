# Manufacturing: Aquila compared with ERPNext

For: the project owner and developers. Written 1 December 2026.

**Reference used:** the public ERPNext source, branch `version-15` (commit `9bab8ce`), `erpnext/manufacturing`. **The owner's ERPNext installation was not inspected** (no `ERPNEXT_URL`, `ERPNEXT_API_KEY`, `ERPNEXT_API_SECRET`), so site customisations, settings and permissions are unknown. Only the Work Order and Job Card definitions and the Work Order validation entry point were read in detail; other rows below rest on the doctype list and general knowledge of ERPNext and need checking before design.

## ERPNext Work Order, as read

Submittable and amendable. Item and BOM required; production plan and sales order optional. Warehouses: source, WIP, finished goods, scrap. Planned, actual and expected dates. Required items carry transferred, consumed, returned and available quantities and rates. Operations carry planned and actual times, hour rate and cost. Options: skip material transfer, multi-level BOM, alternative items, serial and batch numbers, process loss. Validation covers dates, operation sequence, workstation type, sales order, warehouse company and quantity.

## Gap

| Area | Aquila now | Missing |
|---|---|---|
| Work order creation | Wizard: item or approved plan, SAP BOM, quantity, mode, routing, source / WIP / finished / scrap warehouses, planned start; stock and shortage preview; estimated dates; draft edit | Material editing, alternatives, multi-level BOM on the order, rates and cost, sales order link, serial / batch |
| BOM | SAP production BOM, read only; explorer, comparison, export | A BOM editor. SAP B1 owns the BOM and has one per item; editing needs a decision on writing through the Service Layer |
| Routing, operations, workstations | Done as portal masters | Hour rates and operation cost, sub-operations, workstation types, downtime entries |
| Job cards | Done: assign, edit, start, pause, partial, reject, complete; reversal of reports | Time logs, attachments, materials, quality checks per card |
| Scheduling | Estimate from calendar hours; Gantt of plan lines | Capacity-checked scheduling, Gantt of operations and job cards, rescheduling |
| Material transfer, issue, consumption, return | Not built | Needs a decision: portal ledger only, or SAP documents through the Service Layer with a test company |
| Finished goods receipt | Not built (completion is a portal record) | Same decision |
| Quality | Flag on routing step only | Templates, readings, pass / fail, blocking |
| Scrap, rework, process loss | Rejected quantity only | All |
| Subcontracting | Not built | All |
| Costing | Workstation cost rate stored, not used | All |
| MRP, production plan | Done earlier, see `README.md` | Safety stock beyond minimum stock, purchase requests as supply |
| Dashboard | SAP production orders and plans | Job card, quality, scrap, utilisation figures from portal records |
| Reports | CSV from existing screens | The report list requested |

## Suggested order

1. Material ledger (transfer, issue, consumption, return) as portal records.
2. Quality inspections that can block completion.
3. Scrap and rework.
4. Costing, then reports and dashboard, which need the data above.
5. Capacity scheduling, subcontracting.
