# ERPNext manufacturing reference: status and limitation

**ERPNext was NOT inspected for this document.**

- `ERPNEXT_URL`, `ERPNEXT_API_KEY` and `ERPNEXT_API_SECRET` are not set in the environment where the work ran.
- No local ERPNext / Frappe source tree was found on this machine (`frappe-bench`, `erpnext` folders).
- No ERPNext record was read, created, changed or cancelled.

Nothing below is a finding from the installation. The list is the set of ERPNext manufacturing doctypes the project owner asked to be studied. It stays a checklist until read-only access is provided.

## Doctypes to study once access exists

BOM, BOM Item, BOM Operation, Operation, Workstation, Routing, Work Order (and its Required Items and Operations), Job Card (and Time Log), Production Plan, Stock Entry (Material Transfer for Manufacture, Material Consumption for Manufacture, Manufacture, Material Issue, Material Receipt), Quality Inspection (and Template), Subcontracting Order and Receipt, Manufacturing Settings, BOM costing, scheduling and the manufacturing reports.

For each: fields, child tables, validations, calculations, statuses, permissions, reports.

## What is needed to complete this

Either of the following, supplied by the project owner and used read-only:

1. Environment variables `ERPNEXT_URL`, `ERPNEXT_API_KEY`, `ERPNEXT_API_SECRET` for an API user limited to read permission, or
2. A copy of the ERPNext `manufacturing`, `stock` and `subcontracting` app folders.

The existing `SAPB1WebPortal/docs/ppc/ERPNEXT-GAP-ANALYSIS.md` was written without inspecting ERPNext as well. It should be treated as the owner's expectation, not a verified comparison.
