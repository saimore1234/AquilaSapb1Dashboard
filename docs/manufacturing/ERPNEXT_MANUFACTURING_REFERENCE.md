# ERPNext manufacturing reference

**Source studied:** `frappe/erpnext`, branch `version-15`, commit `377d04a` (v15.128.0, 2026-12-02). The study used a read-only sparse clone of the public repository and read the source only.

- No ERPNext installation was used.
- No ERPNext record was read, created, changed or cancelled.
- No Python/Frappe code was copied into Aquila. The portal implements the behaviour in its own C#.

The methods studied, the formulas verified and how each maps to the portal are in [PPC_CALCULATION_ENGINES.md](PPC_CALCULATION_ENGINES.md). That document marks every formula as either **ERPNext** (verified in source) or an **Aquila rule** (the portal's own, with the difference stated).

## Studied (source)

| Doctype | Files |
|---|---|
| Bin (projected quantity) | `stock/doctype/bin/bin.py` |
| Production Plan (material request quantities, minimum order quantity, exploded items) | `manufacturing/doctype/production_plan/production_plan.py` |
| BOM (explosion, operating cost, process loss) | `manufacturing/doctype/bom/bom.py` |
| Workstation (hour rate) | `manufacturing/doctype/workstation/workstation.py` |
| Work Order (operation time, fixed time, operating cost) | `manufacturing/doctype/work_order/work_order.py` |
| Stock Entry (backflush by BOM or material transferred, process loss) | `stock/doctype/stock_entry/stock_entry.py` |
| Job Card (time logs, completed quantity, capacity) | `manufacturing/doctype/job_card/job_card.py` |

## Not studied

These were not read in this round. Nothing in the portal claims parity with them:

- Routing
- Quality Inspection templates
- Subcontracting Order and Receipt
- Manufacturing Settings as a whole
- The manufacturing reports

The older `SAPB1WebPortal/docs/ppc/ERPNEXT-GAP-ANALYSIS.md` was written before this study. Treat it as the owner's expectation, not a verified comparison.
