# Machine recommendations: sales order → MRP preview → work order → Gantt

Status: implemented on `feature/production-masters`, uncommitted (2026-12-03). Portal database only. **Advisory:** a recommendation never reserves machine capacity, never creates a work order, never starts production, never issues material and never writes to SAP.

## What it does

For every item an MRP version **makes**, the engine takes each operation of the item's BOM (or its routing, when the BOM has no operations) for the **Make quantity**. It ranks the machines that can do that operation.

| MRP decision | Recommended for |
|---|---|
| Make | the Make quantity (the MRP's net requirement after process loss, MOQ, multiples and maximum) |
| Both | only the Make part; the Buy part goes to the "Not recommended" list |
| Buy | nothing ("Buy: purchased, so no production machine is recommended") |
| Excluded / Subcontract | nothing, with the reason |
| No BOM, invalid or draft BOM | nothing; "Manual set-up required: …" with the MRP's own blocking message |
| BOM without operations and no valid routing | line status **Manual selection required**: "Manual routing configuration is required" |

The MRP's own calculation is not changed: Make + Buy = net, BOM explosion for Make only, date-based netting, late supply, safety stock, MOQ / multiples / maximum, process loss and scrap, multilevel and circular-BOM checks, immutable approved versions.

## Lifecycle

1. **Sales order is synchronised.** This happens through the background MRP sync worker, "Sync now", or "Plan sales order". After each sync, `RefreshPendingAsync` calculates a **preliminary** recommendation (trigger `SalesOrder`) for every open MRP version that has none yet, at most 25 per run. Errors are written to the audit and never stop the sync.
2. **MRP preview.** "Preview Machine Recommendations" on the MRP page opens `/ppc/mrp-runs/:id/machine-recommendations`. This is the authoritative view. *Calculate* / *Recalculate* store a new calculation (trigger `Mrp` / `Recalculate`).
3. **Staleness.** Each calculation stores checksums of what it used:
   - demand and Make/Buy decisions
   - BOM, BOM operations, routings and operations
   - machines, capabilities, shifts, working week, holidays and maintenance windows
   - the schedule (allocations and scheduled work-order operations)

   Any change shows **Recalculation required** with the reasons, and every unscheduled line shows that status too. A newer MRP version, or a calculation older than 24 h, is also stale.
4. **Approval** reserves nothing. Work orders made by the MRP hand-off keep their BOM machine.
5. **Work order.** "Machine recommendation" → "From the MRP preview" (`GET /api/ppc/work-orders/{id}/mrp-machine-check`) checks the MRP's machine for each operation again: compatibility, maintenance, batch size, and free time now. The result is one of:
   - **In use** — the work order already uses it
   - **Valid** — free from … to …
   - **Invalid** — with the reason
   - **No recommendation**

   *Use this machine* is the normal machine assignment (reason required, audited, version-checked).
6. **Gantt.** The operation drawer shows the same check. *Use this machine* goes through the Gantt's own change preview, which runs the full validation (compatibility, capacity, shift calendar, maintenance, dependencies, permissions, concurrency) before anything is saved and audited. A recommendation never moves a scheduled operation on its own.
7. **Scheduled.** When a work order from this MRP has the operation scheduled, the recommendation line shows **Scheduled** with the work order and the time.

Every calculation is kept. The newer one supersedes the older (`Current` → `Superseded`). History: `GET /api/ppc/mrp-runs/{id}/machine-recommendations/history`.

## Hard rules (applied before scoring)

A machine is never recommended if any of these is true:

- **Not compatible.** It is not configured for the operation, is not the routing or default machine, and has neither the same machine type nor the same category. The scheduler's own rule is reused.
- **Inactive** or **Under maintenance**.
- **Batch size.** The make quantity is outside its minimum or maximum batch.
- **No calendar.** It has no shift calendar.
- **No capacity.** There is no free time for the operation within 92 days. Shifts, breaks, holidays, maintenance windows and booked work are all taken into account.

**Material readiness** (Ready / Partial / Shortage / Unknown) is shown beside the machine. It is never a reason to reject one. A short component shows its shortage and the supply expected from this MRP or from open documents.

## Scoring

```
score = 100 × Σ(weight_f × score_f) / Σ(weight_f)      over the factors whose score is known
```

Default weights per company (`PpcRecommendationSettings`, editable on the page; 0–100 each, compatibility must stay above 0):

| Factor | Weight | Score (0–1) |
|---|---|---|
| Compatibility | 30 | 1 configured for the operation, routing machine or default machine; 0.85 same machine type; 0.7 same category |
| Available capacity | 25 | free hours until the required date (or 7 days ahead), spread best = 1 → worst = 0; when all are equal: 1 if the free time covers the operation, else 0.5 |
| Delivery feasibility | 20 | meets the required date (later steps included) 1; tight 0.7; misses by d days 1/(1+d); no required date: unknown |
| Current workload | 15 | booked share of its time, spread lowest = 1 → highest = 0; when all are equal: 1 − utilisation |
| Efficiency / cost | 10 | estimated cost (hourly rate × time) spread, cheapest = 1, when every machine has a rate; otherwise efficiency spread; otherwise **unknown** |

An unknown factor is shown as "unknown" and leaves both the sum and the total weight. It is never counted as zero.

**Ties** are broken by earliest finish, then by machine code.

**Explanation.** The page explains why the first machine ranks first (its factor products, its start and finish). For each alternative it shows "Lower on …": the two factors where it loses the most weighted points against the first.

**Time on a machine** = (setup + run × quantity / batch) ÷ efficiency. A fixed-time operation takes its run time once, whatever the quantity.

**Placement.** Operations are placed one after another on a *copy* of each machine's calendar: sub-assemblies first, then in the order of the steps. Two proposed operations never take the same free time, and a step never starts before the one it depends on, or before the sub-assembly it uses, has finished. Nothing is written to the real calendar.

## Manual selection

`PUT /api/ppc/machine-recommendations/lines/{lineId}/selection` `{ workstationId, reason, version }` (PPC Edit):

- The page offers only the eligible machines. The server checks the choice again whatever is sent:
  - an incompatible machine → **400**
  - inactive, under maintenance, wrong batch size or no free time → **409**
- Rejected with **409**: an outdated line version (somebody else changed it) or an older calculation.
- A reason is required for a machine other than the recommended one. Choosing the recommended machine again clears the manual choice.
- Every choice is audited (entity `machine-recommendations`).
- A manual choice is carried into the next calculation while it is still valid. If it is not, the line shows *Manual selection required* with the reason.

## APIs

| Method | Path | Notes |
|---|---|---|
| GET | `/api/ppc/mrp-runs/{id}/machine-recommendations?version=` | latest calculation of the version (or a *Not evaluated* view) |
| POST | `/api/ppc/mrp-runs/{id}/machine-recommendations` | `{ force, versionNo }`. Returns the up-to-date calculation without storing a new one; `force` (PPC Edit) recalculates |
| GET | `/api/ppc/mrp-runs/{id}/machine-recommendations/history` | all calculations |
| GET | `/api/ppc/machine-recommendations/{id}` | one calculation |
| PUT | `/api/ppc/machine-recommendations/lines/{lineId}/selection` | manual choice (PPC Edit) |
| GET | `/api/ppc/machine-recommendations/summary` | dashboard counts and open MRPs |
| GET / PUT | `/api/ppc/machine-recommendations/settings` | weights (PUT: PPC Edit, version-checked) |
| GET | `/api/ppc/work-orders/{id}/mrp-machine-check` | MRP machine per operation, checked again now |

**Idempotency and concurrency.**

- Calculations are stored inside the company lock, and freshness is checked again inside it. Repeated or concurrent calls return the same calculation; the test sends 4 at once and gets 1 row.
- Selections are version-checked; of two at once, one wins and the other gets 409.
- A unique index `(RecommendationId, RequirementId, OperationSeq)` prevents duplicate lines.

## Database: `032_PpcMachineRecommendations.sql` (rollback `032_PpcMachineRecommendations_rollback.sql`)

All three tables are additive and the script is safe to re-run.

| Table | Holds | Notes |
|---|---|---|
| `PpcMachineRecommendations` | one calculation | stamps, totals, weights, not-recommended lines, who / when |
| `PpcMachineRecommendationLines` | one operation | recommended / selected machine, statuses, hours, planned start / end, score, detail JSON with candidates, exclusions, steps, dependencies and materials; versioned |
| `PpcRecommendationSettings` | weights per company | |

Applied to `SapB1Portal_Dev` after a verified copy-only backup (`SapB1Portal_Dev_pre032_20261203_133101.bak`). The script ran twice. Existing row counts were unchanged.

## Screens

| Screen | Change |
|---|---|
| MRP run (`/ppc/mrp-runs/:id`) | "Preview Machine Recommendations" button and recommendation status badge; shared breadcrumbs |
| **Machine recommendations** (`/ppc/mrp-runs/:id/machine-recommendations`, new) | See the breakdown below this table |
| PPC dashboard | Machine recommendations card: counts and open MRPs with their state |
| MRP runs list | "Machines" column (state per MRP, links to the preview) |
| Sales order demand, production plan lines | preliminary recommendation badge per sales order |
| Work order → Operations & Routing | "From the MRP preview" check with *Use this machine* |
| Production Gantt → operation drawer | "MRP machine recommendation" section with *Use this machine* (through the Gantt's validated change preview) |
| Job card, material transfer pages | shared breadcrumbs (uniform header) |

The machine recommendations page has:

- **Document header:** MRP run ID, sales order, customer, calculated at / by, trigger, horizon, total Make and Buy quantity, operations, machines evaluated, unassigned operations, company.
- **Summary cards:** Recommended, Alternatives, Capacity conflicts, No suitable machine, Material readiness issues, Manual selection required.
- **Filters:** item, machine, workstation, status.
- **Table** (scrolls inside its box), with expandable rows:
  - why the first machine ranks first
  - the candidates, with factor scores and why each is lower
  - machines that are not eligible, with the reason
  - calculation steps
  - dependencies
  - materials
  - links to each machine's calendar (shifts, maintenance)
  - manual choice
- **Not recommended list.**
- **History.**
- **Scoring weights.**

## Tests

- **Backend** — `SAPB1.Api.Tests/PpcMachineRecommendationTests.cs`, 11 tests:
  - SO sync gives a preliminary recommendation for Make; nothing for Buy; manual routing and BOM set-up messages; no allocation and no work order
  - Both: Make quantity only; process loss included; the decision makes it stale
  - fixed-time operation, multilevel sub-assembly dependency, shift calendar
  - maintenance excluded, incompatible machine 400, maintenance machine 409, every machine down → no suitable machine
  - capacity conflict
  - material shortage does not reject the machine
  - manual choice: viewer 403, version 409, kept on recalculation, undone, history superseded, audited
  - idempotent and concurrent calculation, a machine change makes it stale, concurrent selections
  - approval reserves nothing; work order check Valid / Invalid; Gantt scheduling → *Scheduled*
  - weights: validated, versioned, used
  - SAP only read
- **Browser** — `e2e/tests/machine-recommendations.spec.ts`:
  - SO → preliminary recommendation → MRP page button → preview with recommended and alternative machines → details → manual choice → incompatible machine refused (400) → recalculate (choice kept, history) → filters → approve (nothing moved) → work order check and *Use this machine* → Gantt drawer → dashboard and list
  - layout at 1366, 1920 and 390 px wide: the page never scrolls sideways

## Known limits

- Changes to a **SAP** production BOM (OITT/ITT1) are not part of the stamps. Recalculating the MRP version picks them up.
- The delivery projection adds the later steps' working minutes as clock time. It does not place them on their machines' calendars.
- The SO-trigger refresh calculates at most 25 MRP versions per sync run; the rest follow on the next runs.
- After approval, scheduling the MRP's own work orders changes the schedule stamp, so the calculation shows *Recalculation required*. Its scheduled lines show *Scheduled*.
