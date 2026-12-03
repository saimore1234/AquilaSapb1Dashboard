# MRP and PPC calculation engines

How the portal calculates MRP quantities, operation time, capacity and production cost, and where each formula comes from.

- **ERPNext** means the behaviour was read in the ERPNext source: `frappe/erpnext`, branch `version-15`, commit `377d04a` (v15.128.0, 2026-12-02). Read-only study. No code was copied.
- **Aquila rule** means it is this portal's own rule. Where it differs from ERPNext, the difference is stated.

Every figure below is calculated on the server. The pages show the server's own record of the calculation: label, formula with the figures used, and result. The pages never recompute these figures.

## 1. ERPNext methods studied

| Area | ERPNext file and method | Behaviour verified |
|---|---|---|
| Projected stock | `stock/doctype/bin/bin.py` `set_projected_qty` | projected = actual + ordered + indented + planned − reserved − reserved for production − reserved for subcontract − reserved for production plan |
| Material request quantity | `manufacturing/doctype/production_plan/production_plan.py` `get_material_request_items`, `_required_qty_for_mr`, `_quantity_in_purchase_uom` | required = qty + safety stock when existing stock is ignored or projected < 0; otherwise max(0, qty − (projected − already consumed − safety stock)). The minimum order quantity is applied only when "consider minimum order qty" is set. |
| BOM explosion | `manufacturing/doctype/bom/bom.py` `get_exploded_items`, `calculate_op_cost`, `process_loss_qty` | component qty = Σ (stock_qty ÷ BOM quantity) × qty; process loss qty = quantity × % ÷ 100; operating cost = hour_rate × time_in_mins ÷ 60 |
| Workstation rate | `manufacturing/doctype/workstation/workstation.py` | hour_rate = labour + electricity + consumable + rent |
| Work order operations | `manufacturing/doctype/work_order/work_order.py` `set_work_order_operations`, `calculate_operating_cost` | time = BOM time × (1 ÷ BOM qty) × (order qty ÷ batch size), except with **fixed_time** set; planned cost = hour_rate × planned minutes ÷ 60; actual cost uses job card minutes |
| Backflush | `stock/doctype/stock_entry/stock_entry.py` `get_pending_raw_materials`, `set_process_loss_qty` | "BOM": issue = finished qty × required ÷ order qty. "Material Transferred": min((transferred − consumed) ÷ (to produce − produced − process loss), required ÷ order qty) × finished qty |
| Job card | `manufacturing/doctype/job_card/job_card.py` `validate_time_logs`, `validate_job_card_qty` | completed = Σ time-log completed qty; completed + process loss must equal the card quantity; time = to − from |

## 2. Formulas, and where each comes from

### MRP (`Services/Ppc/PpcEngine.cs`, `Services/Ppc/Mrp/MrpService.cs`)

| Step | Formula | Source |
|---|---|---|
| Free stock | on hand − other commitments − safety stock | ERPNext projected-qty idea; Aquila keeps a negative free stock as a deficit that supply refills first |
| Supply counted | open purchase and production **due on or before the requirement date** | **Aquila rule.** ERPNext's projected quantity ignores dates. Supply due later is shown as `LateSupply` with a warning, and a later demand can still use it |
| Net requirement | max(0, gross − taken from stock − taken from supply) | ERPNext `_required_qty_for_mr` |
| Component quantity | parent qty × line qty × (1 + scrap % ÷ 100) ÷ (BOM qty × (1 − process loss % ÷ 100)) | Division by BOM quantity: ERPNext. Process loss gross-up of components: **Aquila rule** (ERPNext records process loss on the finished item, not on the inputs) |
| Multilevel | only the net requirement of a made item is exploded; items processed parents-first so shared components are netted once; circular BOMs refused | Aquila (existing) |
| Minimum order | max(net, minimum) | **Aquila rule.** ERPNext caps the minimum at the requirement |
| Order multiple | ceiling(qty ÷ multiple) × multiple | Aquila |
| Maximum order | proposal split into lots of at most the maximum (e.g. 1,050 → 400 + 400 + 250) | Aquila. The split is shown; purchase requests and work orders are not yet created per lot |
| Order date | required date − lead time days | Aquila (existing) |

### Operation time (`Services/Ppc/Bom/BomService.cs` `OperationMinutes`, `OperationTimeFormula`)

| Basis | Formula |
|---|---|
| Per unit (batch ≤ 1) | setup + qty × run |
| Per batch | setup + ceiling(qty ÷ batch) × run. A started batch is a whole batch: **Aquila rule** (ERPNext divides without rounding) |
| Fixed time | setup + run, whatever the quantity: ERPNext `fixed_time` |
| Scheduled duration | standard minutes × 100 ÷ efficiency % (Aquila, existing) |

### Capacity (`Services/Ppc/Execution/CalculationEngines.cs` `CapacityMath`)

- gross shift hours = end − start. A shift ending before it starts runs past midnight.
- net = gross − break
- effective = net × efficiency ÷ 100
- available = net working hours − scheduled hours
- utilization = scheduled ÷ net × 100

These are Aquila rules. ERPNext has no shift efficiency; it limits overlapping job cards with `production_capacity`.

### Costing (`CostEngine`)

- material = Σ quantity × valuation rate
- machine = hours × machine rate. This is ERPNext's `hour_rate × minutes ÷ 60`.
- labour = hours × labour rate
- overhead = hours × overhead rate. ERPNext folds electricity, consumables and rent into one hour rate; Aquila keeps labour and overhead separate so each can be shown.
- total = material + machine + labour + overhead + scrap
- unit cost = total ÷ planned quantity (planned), or ÷ accepted quantity (actual)

**Missing rates.** A rate that is not configured makes its category, and the total, **unknown (null)**. It is never taken as 0. Planned and actual figures are never mixed. Direct work orders keep no time logs, so their actual time costs are unknown.

## 3. Database (migration `030_PpcCalculationEngines.sql`, additive; rollback script alongside)

| Table | New columns |
|---|---|
| `PpcItemPlanning` | `MaxOrderQty`, `ProcessLossPercent` |
| `PpcMrpRequirements` | `CalculationJson` (the trace), `LateSupply` |
| `PpcBomOperations` | `FixedTime` |
| `PpcWorkOrderOperations` | `FixedTime` |
| `PpcWorkstations` | `LabourRatePerHour`, `OverheadRatePerHour` |

Requirements calculated before 030 have no trace. The page says so and suggests recalculating.

## 4. Where users see it

| Page | What it shows |
|---|---|
| MRP preview → **Calculation Details** | each requirement's netting and order-policy steps; the BOM Explosion tree shows each quantity's formula |
| Gantt operation drawer → **Calculation Details** | quantity, time basis, setup, efficiency, scheduled duration, dates, progress, machine capacity |
| Workstation calendar | net and effective hours of each shift |
| Work order → **Costing** | Material, Machine, Labour, Overhead, Scrap: planned, actual, variance, and what is not configured; "Calculation details" |
| Item Planning | Maximum order quantity, Process loss % |
| BOM editor | Fixed time per operation |
| Workstation master | Labour and overhead rate per hour |

## 5. Known gaps

- Lots are not yet turned into separate purchase requests or work orders.
- Reorder-level planning is not implemented.
- UOM conversion between purchase and stock units is not implemented.
- Operation overlap (start the next step before the previous finishes) is not implemented. ERPNext has no overlap either.
- Labour is a rate per workstation hour, not per operator.
- Rework cost is not known.
- Overhead is per machine hour only.
- Inventory and accounting effects stay in the portal. Nothing is posted to SAP.
