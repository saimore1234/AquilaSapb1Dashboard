# Phase 3 plan: production completion, quality, cost and closure

Status: **P1 is implemented** (migration 037, 2026-12-04); see `WORK_ORDER_CLOSURE_RECONCILIATION.md`. **P2 is implemented** (migration 038, 2026-12-06); see `BATCH_GENEALOGY_TRACEABILITY.md`. P3 to P9 are still a plan only. The plan was written from the code on branch `feature/production-masters` (migrations up to 036) on 2026-12-04.

Rules that apply to every item:
- SAP posting stays disabled. The stock posting adapter keeps returning "not posted", and nothing writes to SAP transaction tables.
- No ERPNext writes.
- Each migration has a re-runnable rollback script, is tested on a throwaway database, and is applied to Dev only after a backup.

---

## 0. What already exists (baseline)

| Area | Exists today | Where |
|---|---|---|
| Production entry | Good and rejected quantity reported per operation or job card, with request keys, step hand-over limits, reversal with reason, and the `/ppc/production-entry` page | `ExecutionService.InsertReportAsync`, `ManufacturingMethods.AfterReportAsync`, `PpcProductionEntry.tsx`, `/ppc/production-entries/:id` |
| Finished goods receipt | Receipt per last-step report or per completed rework order; process loss; FG batch (new or existing, with manufacturing and expiry dates); serial numbers; quality gate (a QC step needs a passed inspection, a failed final inspection blocks); reversal; the planned unit cost is stored; register at `/ppc/finished-goods` | `MaterialService.ReceiveAsync` and `ReverseReceiptAsync`, `ReceiptBatchAsync` |
| FG receipt before finish | Company setting (migration 036), OFF by default | `WorkOrderFinish.cs`, `/ppc/manufacturing-settings` |
| Quality | Templates (Incoming, InProcess, Final) with numeric and pass/fail parameters, a lifecycle, inspections with results, and a "latest inspection decides" rule per operation | `QualityService`, `/ppc/quality/templates`, `/ppc/quality/inspections` |
| Scrap | Product scrap (from the open rejected pool) and material scrap (from material at an operation), with amount, warehouse and reversal | `ScrapReworkService.ScrapAsync` |
| Rework | Rework order Draft → InProgress → Completed or Cancelled. Completion must account for every unit (recovered + scrapped). Recovered units can be received as FG. Open rework blocks completion. | `ScrapReworkService` |
| Planned vs actual material | Per-component required against consumed + scrapped; reports `material-variance`, `wo-consumed-materials`, `stock-in-wip` | `MaterialService.ProgressAsync`, `ReportService` |
| Planned vs actual cost | `CostingAsync`: material, machine (from job card time logs), labour and overhead (workstation rates through `CostEngine`), and scrap. Unknown rates stay unknown. Report `production-cost`. | `MaterialService.CostingAsync`, `CalculationEngines.cs` |
| Closure | Moves Completed → Closed. Completion checks: in-progress cards, open rework, unused issued material, QC, close-short needs a reason and Approve. Job card mode adds the Finish check. Report `production-reconciliation` (good + recovered − received − process loss). | `ExecutionService.MoveAsync`, `ReportService` |
| Batch traceability | Batch search across SAP (OITW and OITL/ITL1, read only) and portal movements and FG receipts; forward (work orders that consumed the batch → FG batches); backward (FG batch → component batches consumed) | `BatchTrace.cs`, `/ppc/batch-trace` |

**Conclusion:** most Phase 3 pieces exist individually. The real gaps are:
- **closure and reconciliation** — Closed has no checks and there is no closure document;
- **batch identity on quality, scrap and rework**;
- **rework cost and actual cost per unit on receipts**;
- **end-to-end scenario coverage** across the whole lifecycle.

---

## Priority order

| # | Feature | Why this order |
|---|---|---|
| P1 ✅ | Work order closure and reconciliation (**implemented**) | Closed was an unchecked status flip. This is the main financial-control gap, and every later item feeds the closure summary. |
| P2 | Batch traceability across the lifecycle | Inspections, scrap and rework lose batch identity today. That breaks recall tracing, and it is a prerequisite for batch-level quality. |
| P3 | Quality Inspection gaps | Batch, sample-size rules, and quality holds on received FG |
| P4 | Scrap and Rework gaps | Rework material and time, rework cost, batch on scrap |
| P5 | Planned vs actual cost (completion) | Actual unit cost at closure, rework cost, cost freeze on Closed |
| P6 | Planned vs actual material (completion) | Variance reasons and thresholds, per-batch actuals on one screen |
| P7 | Finished goods receipt refinements | Receipt from the Finish dialog, bulk receipt, actual cost on receipt |
| P8 | Production Entry refinements | Mostly complete; shift and operator validation, bulk entry |
| P9 | End-to-end scenarios | Runs throughout; the final gate for Phase 3 |

---

## P1. Work order closure and reconciliation — IMPLEMENTED

Implemented on 2026-12-04 with migration 037. The full description is in **`WORK_ORDER_CLOSURE_RECONCILIATION.md`**.

**What was built**
- A server-side reconciliation of the work order:
  - production: `Planned = Good + Rejected + Remaining − OverProduced`, with finished goods receipt reconciled separately;
  - material by item, job card, batch and warehouse, for all three transfer modes;
  - WIP with its origin;
  - quality;
  - operations;
  - cost from the existing costing engine, with UNKNOWN never shown as zero.
- Blockers, each with a link to the screen that resolves it.
- Eleven closure settings, with strict defaults, validated and audited. The finished goods receipt setting is unchanged.
- An approval workflow (`PpcWorkOrderClosureRequests`):
  - an explanation and comments are required;
  - nobody can approve their own request;
  - a request is bound to the reconciliation fingerprint and becomes stale when anything changes.
- Close, which is idempotent and concurrency-safe, freezes an immutable, hash-checked snapshot (`PpcWorkOrderClosures`) and blocks ordinary activity on Closed orders. The status route to Closed goes through the same checks.
- Reopening with a reason, an explanation and an approval if enabled. It has an SAP guard, keeps every earlier snapshot, and each new closing is a new version linked to its reopening.
- Screens: Closure Review (eight sections), Closure History with read-only snapshots, Reopen, Closure Approvals, and the closure settings.

**Differences from the original sketch below:** the closure check is `GET …/closure/readiness` and `GET …/closure`, not `close-check`. Reopening needs Edit, plus Approve from another user when approval is on, and it keeps the snapshot instead of clearing it. Closures are versioned (`ClosureNo`), not one row per work order. `ActualUnitCost` on receipts was not added: the actual unit cost is frozen in the snapshot.

<details><summary>Original plan (kept for reference)</summary>



**Current status**
- `Completed → Closed` is allowed with no checks (`OrderMoves` in `ExecutionService.MoveAsync`).
- The `production-reconciliation` report computes quantity balance, but nothing enforces it.
- WIP left over after completion is only a note in the Finish check.

**Missing**
- Closure checks:
  - quantity balance: good + recovered = received + process loss, and rejected = scrapped + recovered + rework scrap;
  - no material left in WIP or at an operation (returned, consumed or scrapped);
  - no pending SAP posting state;
  - no Draft or InProgress rework.
- A frozen **closure summary**: quantities, material variance and cost snapshot, saved when the order closes.
- Close with variance: a reason plus the Approve permission when a configurable tolerance is exceeded.
- Re-open (Closed → Completed) with Approve and a reason, which clears the snapshot.

**Backend/API**
- `GET /api/ppc/work-orders/{id}/close-check`: the same shape as `finish-check` (blocking, needReason, notes).
- `POST /api/ppc/work-orders/{id}/close` (PPC Edit; Approve on work-orders for variance), body `{ version, reason? }`.
- `POST /api/ppc/work-orders/{id}/reopen` (Approve).
- Route `PUT …/status` to Closed through the same check, so no page can bypass it.
- New `WorkOrderClosure.cs`. It reuses `PendingReceiptAsync`, `MaterialService.OutstandingAsync`, `CostingAsync` and the reconciliation SQL, moved into a shared query.

**UI**
- The Close action on the work order runs a Close dialog that lists the checks with links, mirroring Finish.
- A read-only "Closure" tab on Closed orders: the reconciliation table, variance and the cost snapshot.

**Database (migration 037)**
- `PpcWorkOrderClosures`: WorkOrderId (primary key), ClosedBy, ClosedAt, Reason, the quantity columns, the material and cost JSON snapshot, ReopenedBy and ReopenedAt.
- `PpcManufacturingSettings` gains `CloseVarianceTolerancePct DECIMAL(9,4) NULL`.

**Dependencies:** the existing reconciliation report and costing. Benefits from P4 and P5 (rework cost in the snapshot).

**Acceptance criteria**
- Closed cannot be reached while WIP remains or quantities do not balance.
- A variance above the tolerance needs a reason and Approve.
- The snapshot does not change after later master-data edits.
- Re-open needs Approve and is audited.

**Automated tests**
- Backend: close blocked by WIP; close blocked by unreceived good units; close blocked by an unbalanced rejected pool; close with variance needs Approve (403 without); a Store Manager gets 403; status PUT to Closed is blocked too; the snapshot survives a BOM or rate change; re-open needs Approve.
- Browser: the Close dialog shows blockers and links; after closing, the Closure tab shows the snapshot.

</details>

---

## P2. Batch traceability across the lifecycle

> **Implemented (2026-12-06).** What was built, and where it differs from this plan, is in `BATCH_GENEALOGY_TRACEABILITY.md`. Notably: the genealogy is recorded explicitly (input batch → output batch rows chosen by the operator), not derived; inspections carry one line per batch; material scrap and rework carry an optional batch, and material scrap with no batch is stored as an explicit *Unallocated* exception. The text below is the original plan.

**Current status**
- Movements and FG receipts carry `BatchNo`.
- Trace forward and backward through work orders works.
- `PpcQualityInspections`, `PpcScrapEntries` and `PpcReworkOrders` have **no batch column**, so a failed inspection or a scrapped batch cannot be traced.
- Product scrap posts with batch `null`.

**Missing**
- Batch on inspections: the incoming component batch, or the FG batch for a final inspection.
- Batch on material scrap: the batch taken from WIP, validated against the batch's WIP balance as returns are today.
- FG batch on rework orders and recovered units.
- The trace shows inspections, scrap and rework per batch.
- Multi-level trace: an FG batch that is a component of another work order.

**Backend/API**
- `InspectionInput.BatchNo`; `ScrapInput.BatchNo`, required for batch-managed items and validated against the batch WIP balance; `ReworkInput.BatchNo`.
- `BatchTraceResult` gains `Inspections`, `Scrap` and `Rework` lists.
- Recursive backward and forward trace, depth-limited to 5 levels.

**UI**
- Batch pickers in the inspection, scrap and rework dialogs, reusing the existing batch selection component.
- New sections in `/ppc/batch-trace` and a depth tree.

**Database (migration 038)**
- Add nullable `BatchNo NVARCHAR(50)` to the three tables, plus indexes on `(CompanyCode, BatchNo)`.

**Dependencies:** `BatchSelection.cs` (FEFO and the batch WIP balance).

**Acceptance criteria**
- A batch-managed scrap without a batch is rejected.
- Scrap cannot exceed the batch's WIP balance.
- The trace of a component batch shows the work order, the job card, the inspection result, the scrap, and the FG batch it went into, and back again.

**Automated tests**
- Backend: scrap over the batch WIP balance → 409; an inspection with a batch appears in the trace; a two-level FG-as-component trace; old rows with a null batch still trace.
- Browser: trace a component batch through to its FG batch and see the inspection and scrap rows.

---

## P3. Quality Inspection

**Current status:** templates, three inspection types, results, the operation gate, and the final-inspection gate on receipt are complete.

**Missing**
- Batch (P2).
- Sample size or AQL rules per template: minimum sample against lot quantity.
- **Quality hold** on received FG: the receipt's `QualityStatus` exists but nothing holds stock. Today it only writes Passed or NotRequired, so a "Pending" state is needed when the final template requires inspection after receipt.
- An incoming inspection that blocks the transfer or consumption of a failed component batch.
- Rejected quantity from an inspection feeding the rejected pool, so it can go to scrap or rework.

**Backend/API**
- Template `MinSampleQty` and `SamplePct`.
- `QualityStatus = 'Pending'` on receipt when the template's `InspectAfterReceipt` is set.
- `POST …/receipts/{id}/release-hold`.
- Transfer and consumption check the latest incoming inspection for the batch.

**UI**
- Sample hint in the inspection dialog.
- Hold badge and release action in the FG register.
- A "failed batch" warning in batch selection.

**Database (migration 039)**
- Template columns `MinSampleQty`, `SamplePct` and `InspectAfterReceipt`.
- Inspection column `RejectedQty`.

**Dependencies:** P2.

**Acceptance criteria**
- A failed incoming batch cannot be transferred or consumed.
- FG under hold is visible and cannot be counted as received for the P1 closure until it is released.

**Automated tests**
- A sample below the minimum → 400.
- A failed incoming batch blocks the transfer; another batch is allowed.
- The hold blocks closure; releasing it clears the block.

---

## P4. Scrap and Rework

**Current status:**
- Product scrap and material scrap, with reversal.
- The rework lifecycle, with every unit accounted for.
- Recovered units can be received.
- Open rework blocks completion.

**Missing**
- Rework carries no material, time or cost: `CostingAsync` notes "Rework orders carry no cost data".
- Rework operations are not routed through job cards.
- No scrap batch (P2).
- No scrap reason codes, which the reports need.

**Backend/API**
- A rework order can carry:
  - extra material lines, consumed from WIP through the existing `MaterialService.MoveAsync` with a `ReworkId` tag;
  - time logs.
- `ReworkOrder` gains `MaterialCost`, `LabourMinutes` and `Cost`.
- Scrap gets a `ReasonCode`, taken from a new master table.

**UI**
- Rework document: Material and Time sections.
- A reason-code picker in the scrap dialog.
- The scrap report grouped by reason.

**Database (migration 040)**
- `PpcMaterialMovements.ReworkId INT NULL`.
- `PpcReworkTimeLogs`.
- `PpcScrapReasons` master table, and `PpcScrapEntries.ReasonCode`.

**Dependencies:** P2. Feeds P5.

**Acceptance criteria**
- Rework material is consumed from WIP within the WIP balance.
- Rework cost appears in costing and in the closure snapshot.

**Automated tests**
- Rework consumes material within WIP; over WIP → 409.
- Rework cost appears in costing.
- A scrap reason is required when the master list is not empty.

---

## P5. Planned vs actual cost

**Current status:** `CostingAsync` together with `CostEngine` already gives:
- planned and actual figures for material, machine, labour, overhead and scrap;
- variance;
- planned and actual unit cost;
- unknown-rate notes.

The FG receipt stores the **planned** `UnitCost` from the BOM copy.

**Missing**
- Rework cost (P4).
- Actual unit cost frozen at closure (P1).
- An actual-cost basis on the receipt, re-valued on closure.
- Cost variance split by price and quantity for material.
- A list report with filters by period and item: `production-cost` exists, but variance columns and drill-down are missing.

**Backend/API**
- `CostEngine` gains price and quantity variance.
- At closure, set `ActualUnitCost` on each receipt of the order. This is portal-only: no SAP revaluation.
- Extend the `production-cost` report columns.

**UI**
- The cost tab shows a variance breakdown.
- The receipt register shows planned and actual unit cost.

**Database:** `PpcFinishedGoodsReceipts.ActualUnitCost DECIMAL(19,6) NULL` (migration 037 or 040).

**Dependencies:** P1, P4.

**Acceptance criteria**
- The actual unit cost equals the closure snapshot total divided by good received.
- Unknown rates stay unknown rather than zero.

**Automated tests**
- Price and quantity variance with known numbers (`CalculationEngines` unit tests).
- Closure re-values receipts.
- Missing rates are reported as unknown.

---

## P6. Planned vs actual material

**Current status:**
- `ProgressAsync` gives per-component required, transferred, consumed, returned and scrapped figures.
- Reports `material-variance`, `wo-consumed-materials` and `stock-in-wip` exist.
- Job card mode keeps batch rows per card.

**Missing**
- A variance reason when consumption differs from the BOM beyond a tolerance.
- One per-work-order "Planned vs Actual" view combining cards, batches and substitutions (material amendments).
- Variance included in the closure snapshot.

**Backend/API**
- `GET …/material-variance`: per component and batch, with amendment references.
- Optional `VarianceReason` on consumption lines above the tolerance.

**UI:** a "Planned vs actual" tab on the work order.

**Database:** `PpcMaterialMovements.VarianceReason NVARCHAR(400) NULL`.

**Dependencies:** P1.

**Acceptance criteria**
- Over-consumption above the tolerance needs a reason.
- The tab totals equal the report.

**Automated tests**
- Consumption over the tolerance without a reason → 400.
- The view totals match the report for job card mode and for work order transfer mode.

---

## P7. Finished goods receipt

**Current status:** complete for single receipts (see the baseline). The FG setting was added in this phase.

**Missing**
- Receive directly from the Finish dialog's blocking item (today it is a link to the Production Entries tab).
- "Receive all pending" in one request.
- The actual-cost update (P5) and the quality hold (P3).

**Backend/API:** `POST …/receipts/bulk`. It is idempotent per report: one request key per line.

**UI:** a "Receive all pending" button in the Finish dialog and on the Production Entries tab.

**Database:** none.

**Dependencies:** P3, P5.

**Acceptance criteria**
- Bulk receipt creates exactly one receipt per pending report.
- A retried request creates nothing new.

**Automated tests**
- Bulk receipt, then retry with the same keys gives no duplicates.
- With the setting ON, Finish passes right after a bulk receipt.

---

## P8. Production Entry

**Current status:**
- Production entry is complete: readiness per step, hand-over limits, job card reporting, reversal, shift and operator.

**Missing (minor)**
- The operator is validated against the operator master and workstation.
- Bulk entry for several orders per shift.
- Rejected quantity with reason codes, shared with P4.

**Backend, UI, DB:** small changes: `ReportInput.RejectReasonCode`, and an operator check against `PpcOperators`.

**Acceptance criteria:** an unknown operator is rejected when the operator master is enabled.

**Tests:** an unknown operator → 400; a rejected quantity carries its reason.

---

## P9. End-to-end scenarios (backend and browser)

Each scenario runs on synthetic data in the isolated test database, from sales order or plan to Closed:

1. **Job card mode, batch-managed:**
   - release → cards → transfer by batch (FEFO) → consume part → return the rest (Store Manager) → report → final QC pass → receive FG batch → Finish (setting ON) → Close;
   - trace the component batch forward to the FG batch.
2. **Work order transfer mode:** transfer → issue → report with rejects → rework (recover some, scrap the rest) → receive report and rework → Close with balanced reconciliation.
3. **No transfer (direct):** report → receive → Close; costing shows no machine actuals.
4. **Close short:** partial production → close with reason and Approve; the variance snapshot is checked.
5. **Failure paths:**
   - a failed final inspection blocks the receipt;
   - a failed incoming batch blocks the transfer;
   - WIP left over blocks closure;
   - a Store Manager cannot close.
6. **Reversal paths:** reverse a receipt, scrap or report after Finish but before Close; closure then blocks until balanced again.

---

## Proposed migrations (all with rollback; 037 written and applied, the rest not written)

| No. | Content |
|---|---|
| 037 ✅ | **Done:** `PpcWorkOrderClosureRequests`, `PpcWorkOrderClosures`, and 11 closure settings on `PpcManufacturingSettings`, with `037_PpcWorkOrderClosure_rollback.sql` |
| 038 | **Done:** batch genealogy, inspection batch lines, batch quality events, `BatchNo` on scrap and rework |
| 039 | Quality template sampling and hold columns; `RejectedQty` on inspections |
| 040 | Rework material and time, scrap reasons, `VarianceReason` |
