# Work order closure, reconciliation, approval and reopening (Phase 3, P1)

Branch `feature/production-masters`, migration 037. Everything described here is stored in the Aquila portal database. Nothing is written to SAP Business One or ERPNext, and SAP posting stays disabled.

Main code:

| Part | File |
|---|---|
| Reconciliation, approval, close, snapshot, reopen | `backend/SAPB1.Api/Services/Ppc/Execution/WorkOrderClosure.cs` |
| Closure settings (with the receipt setting) | `backend/SAPB1.Api/Services/Ppc/Execution/WorkOrderFinish.cs` (`ManufacturingConfig`, `SaveConfigAsync`) |
| API | `backend/SAPB1.Api/Controllers/PpcWorkOrderClosureController.cs` |
| Migration and rollback | `backend/SAPB1.Api/db/037_PpcWorkOrderClosure.sql`, `037_PpcWorkOrderClosure_rollback.sql` |
| Screens | `frontend/.../features/ppc/execution/WorkOrderClosure.tsx`, `pages/PpcClosureApprovals.tsx`, `pages/PpcManufacturingSettings.tsx`, `pages/PpcWorkOrderDetail.tsx` |
| Tests | `backend/SAPB1.Api.Tests/PpcWorkOrderClosureTests.cs`, `e2e/tests/workorder-closure.spec.ts` |

## 1. Lifecycle

```
Draft → Released → InProgress → Completed ──(closure review)──► Closed
                                   ▲                              │
                                   └──── reopen (approved) ───────┘
```

- **Finish and Close are separate.** Finish (unchanged) completes production execution and sets the order to Completed. Close is a second action that reconciles everything and freezes the result.
- Only **Completed → Closed** is possible. Draft, Released, InProgress and OnHold are refused with 409.
- `PUT /work-orders/{id}/status` with `to = Closed` goes through the same close logic, so no screen can skip the checks. The `reason` field is used as the closure remarks.
- A reopened order goes back to **Completed**, the status it was closed from. No new status was added.
- A Closed order refuses all of the following with 409:
  - material consumption, transfers and returns;
  - movement reversal;
  - job card start, edits and reports;
  - production report reversal;
  - finished goods receipt reversal;
  - scrap and rework creation, and changes to them;
  - inspections;
  - material amendments;
  - scheduling and machine changes.

## 2. Reconciliation (all calculated on the server)

The calculation version is `1`, stored in every snapshot. Rules for what counts:

- Only **Posted** movements and receipts count.
- Reversed production reports are left out, and their ids are listed separately in `sources.reversedReports`.
- Cancelled rework does not count.
- Nothing the screen sends is used in the calculation.

### Production

```
Planned = Good + Rejected + Remaining − OverProduced
```

| Term | Meaning |
|---|---|
| Good | Good units of the last step from reports that are not reversed, plus units recovered by rework |
| Rejected (net) | ProductScrapped + ReworkScrapped + InRework + OpenRejected: what stays rejected after rework |
| Remaining | max(0, Planned − Good − Rejected) |
| OverProduced | max(0, Good + Rejected − Planned) |

Finished goods receipt is reconciled separately, because completing production and receiving it into the warehouse are different events:

```
Good = Received + ProcessLoss + PendingReceipt
```

```
Accepted = Good − ProcessLoss
Production variance % = (Accepted − Planned) / Planned × 100
```

**Process loss is not accepted finished goods.** Units written off as process loss are good production that never reached stock. They are not received, so they do not count as accepted, and they show as a production variance: 10 good with 2 lost in process is 8 accepted of 10 planned, −20%. A surplus (over-production) is a variance as well: 12 good for a plan of 10 is +20% and needs approval (or a tolerance) just like a shortfall. Pending receipt units are not accepted yet, and they block closing until received.

### Material

One line per component, with these terms:

| Term | Meaning |
|---|---|
| BOM required | Per-unit quantity × order quantity |
| Planned required | The work order's requirement after any approved amendments |
| Transferred, Issued, Consumed, Returned, Scrapped | Posted movements of the component |

```
Actual use   = Consumed + Scrapped
Variance qty = Actual use − Planned required
Variance %   = Variance qty / Planned required × 100
```

The work order's material variance is the **line with the largest absolute %**.

WIP is calculated per transfer mode, and all three manufacturing methods are kept:

| Mode | WIP |
|---|---|
| Job card transfer | Transferred − Returned − Consumed − Scrapped, also per job card, batch and warehouse |
| Work order transfer | Transferred − Returned − Consumed − Scrapped |
| No transfer (skip transfer) | Issued − Consumed − Scrapped (issued from the source warehouse) |

Batch lines group movements by (job card, item, batch) and show the source warehouse and the WIP warehouse. Material scrap is not tracked by batch, so it appears only on the item line, and a note says so.

### WIP

- Every remaining balance is listed with:
  - its job card, batch and warehouse;
  - its origin, such as "Transferred to WIP and not consumed or returned";
  - a link to Material Consumption.
- With **zero WIP required** (the default), any WIP blocks closing.
- With zero WIP switched off, WIP is never dropped: carrying it becomes an approval reason.

### Quality

Each of these blocks closing:

- a QC step whose latest inspection has not passed;
- a final inspection whose latest result is Failed;
- a receipt on quality hold;
- rejected units with no disposition (neither scrapped nor in rework);
- an open rework order (Draft or InProgress).

### Operations

Each of these also blocks closing:

- the status is not Completed;
- a job card that is neither Completed nor Cancelled;
- good units waiting for a finished goods receipt;
- a transfer whose SAP posting state is Pending or Failed;
- an open material request.

Every blocker carries a link to the screen that fixes it:

| Blocker | Link |
|---|---|
| Job card | The job card |
| Finished goods | Finished Goods Receipt, work order preselected (`/ppc/finished-goods?workOrder={id}`) |
| WIP | Material Consumption (`?consume=1`) |
| Quality | Quality Inspection |
| Rejected units | Scrap & Rework |
| Rework | The rework order |
| Transfer | The transfer document |
| Material request | The material request |

### Cost

Cost comes from the existing costing engine (`MaterialService.CostingCoreAsync`, `CostEngine`), with these categories:

- material;
- machine (the operation's hour rate);
- labour and overhead (the workstation's rates);
- scrap and rework.

Actual minutes come from job card time logs. When a rate or a time log is missing, the figure is **null and shown as UNKNOWN, never as zero**.

```
Cost variance % = (Actual total − Planned total) / Planned total × 100   (only when the cost is complete)
```

## 3. Settings (Manufacturing Settings, company-wide)

| Setting | Default |
|---|---|
| Require zero WIP before closing | On |
| Allow closure with production quantity variance | Off |
| Production variance tolerance % | 0 |
| Allow closure with material variance | Off |
| Material variance tolerance % | 0 |
| Approval for production quantity variance | On |
| Approval for material variance | On |
| Approval for cost variance | On |
| Cost variance tolerance % | 0 |
| Allow reopening | On |
| Approval for reopening | On |
| *Require finished goods receipt before finish (existing)* | *Off (unchanged)* |

How settings are saved:

- Tolerances must be between 0 and 100, with at most four decimals. Anything else returns 400.
- Saving needs the current settings version; a stale version returns 409.
- Saving needs Edit on the manufacturing settings page; a Store Manager gets 403.
- A null field keeps its saved value.
- Each changed setting writes its own audit entry, for example `Production quantity variance tolerance: 0% -> 2.5%`.

### Variance outcomes

**Production and material variance:**

| Condition | Outcome |
|---|---|
| 0 | None |
| Allowed, and \|variance\| ≤ tolerance | WithinTolerance |
| Otherwise, approval on | NeedsApproval |
| Otherwise, approval off | Blocked |

**Cost variance:**

| Condition | Outcome |
|---|---|
| Unknown, approval on | NeedsApproval |
| Unknown, approval off | Noted |
| 0 | None |
| ≤ tolerance | WithinTolerance |
| Beyond tolerance, approval on | NeedsApproval |
| Beyond tolerance, approval off | Noted |

A tolerance never hides a variance. Every variance is shown, and any outcome other than None makes **closure remarks required**. No approval is ever created or granted automatically.

### Readiness states

| State | Meaning |
|---|---|
| Blocked | At least one blocker |
| ApprovalRequired | Nothing blocks, but something needs approval |
| PendingApproval | A request is waiting for an approver |
| ApprovedWithVariance | An approved request exists for exactly the current figures |
| Ready | Nothing blocks and nothing needs approval |
| Closed | The order is closed |

## 4. Approval workflow

Requests are stored in `PpcWorkOrderClosureRequests` (Kind `Close` or `Reopen`), numbered `WOC-000001`. The workflow reuses the portal's existing pattern: document status, the Approve permission on the page, and the `PpcMasterAudit` log.

Request statuses: `PendingApproval`, `Approved`, `Rejected`, `Cancelled`, `Stale`, `Closed` (an approved request that was used by a closing), `Reopened`. "Not requested" means there is no row.

**Requesting:**

- Needs Edit on work orders and an explanation.
- The request is tied to the reconciliation **fingerprint**: a SHA-256 of the calculation plus the ids of every source document.
- It stores:
  - the production, material and cost variance %;
  - the WIP quantity;
  - the approval reasons;
  - a summary of the reconciliation.
- Sending the same request key again returns the same request.
- At most one open request per work order and kind is allowed (a unique filtered index); a second one returns 409.

**Deciding:**

- Approve and Reject need the Approve permission on work orders and a comment.
- The requester can never decide their own request (403).
- The requester or an approver can cancel a request.
- A Rejected request is final: a new request is needed.

**Going stale:**

- When any underlying document changes, the fingerprint changes.
- The open request is then shown as stale.
- Approving it is refused (409) and it is marked Stale.
- An Approved request that no longer matches cannot be used to close.
- After a reopening, every open closure request becomes Stale.

Every request, decision, closing and reopening is written to the work order's audit history.

## 5. Close and the snapshot

`POST /work-orders/{id}/close` takes `{ requestKey, fingerprint, remarks, version }`. It runs in one transaction under the company lock, in this order:

1. If the request key was already used, it returns the earlier result.
2. If the order is already Closed, it returns 409. A stale version also returns 409.
3. The reconciliation is recalculated. Any blocker returns 409 with every blocker in `errors`.
4. If the fingerprint does not match the one the user reviewed, it returns 409 ("changed after you opened it").
5. If approval is needed, there must be an Approved, non-stale request; otherwise 409.
6. If remarks are needed and missing, it returns 400.
7. It saves the closure:
   - inserts `PpcWorkOrderClosures` with ClosureNo = previous + 1;
   - links `ReopenedFromRequestId` to the reopening, if any;
   - stores `SnapshotJson` and its SHA-256 `SnapshotHash`;
   - marks the approval Closed;
   - sets the order to Closed and writes the audit entry.

Unique indexes guarantee that each work order has one closure number per closing, one **Active** closure, and one closure per request key. Concurrent closings therefore produce exactly one snapshot; the others get 409.

The **snapshot** contains:

- the full reconciliation: header, production, material lines, batch and warehouse lines, WIP, quality, cost, variances, settings in force, and source document ids;
- the remarks;
- who closed it and when;
- the calculation version and fingerprint;
- the approval history.

The snapshot is never updated. Later changes to masters, rates or the BOM do not affect it. When it is read back, it is checked against its hash: a changed snapshot is reported as `intact: false`, and the screen warns not to trust it. Database triggers could not be used because the test fixture uses temporary tables, so immutability is enforced in code and verified with the hash.

## 6. Reopening

`POST /work-orders/{id}/reopen` takes `{ requestKey, reason, explanation }` and needs Edit on work orders.

It is refused (409) when any of these holds:

- reopening is switched off;
- the order is not Closed;
- a reopening is already waiting;
- any movement, receipt, scrap or transfer of the order has an SAP posting state other than `NotPosted`. This is the SAP guard, kept for when posting is switched on.

What happens next depends on the approval setting:

- **Approval on:** a `PendingApproval` Reopen request is created and the order stays Closed. An approver (not the requester) approves or rejects it with a comment.
- **Approval off:** the order is reopened at once; the request is stored as `Reopened` and audited.

On reopening:

- the active closure becomes `Reopened`, recording who reopened it, when and why;
- the original snapshot is kept and is still readable;
- open closure requests become Stale;
- the order returns to Completed.

The next closing creates closure n + 1, linked to that reopening.

## 7. Permissions

All routes are under page `work-orders`, so the global page filter applies:

| Action | Needs |
|---|---|
| View review, readiness, history, snapshot, approvals list | View |
| Request approval, cancel, close, reopen | Edit |
| Approve or reject | Approve, and not the requester |

- Store Managers are refused Edit and Approve on work orders. They can view, but not close, request or reopen.
- MRP viewers can only view.

## 8. API

All routes are under `/api/ppc/work-orders`. Responses use the usual `{ success, data, message, errors }` envelope.

| Method | Route | Purpose |
|---|---|---|
| GET | `{id}/closure/readiness` | State, blockers, approval reasons, variances, request |
| GET | `{id}/closure` | Full reconciliation (the review) |
| POST | `{id}/closure/requests` | Request approval `{ requestKey, fingerprint, explanation }` |
| POST | `{id}/closure/requests/{rid}/approve` | Approve `{ comment, version }`. For a reopen request, this reopens the order |
| POST | `{id}/closure/requests/{rid}/reject` | Reject `{ comment, version }` |
| POST | `{id}/closure/requests/{rid}/cancel` | Cancel `{ comment, version }` |
| POST | `{id}/close` | Close `{ requestKey, fingerprint, remarks, version }` |
| GET | `{id}/closures` | Closure versions and all requests |
| GET | `{id}/closures/{closureNo}` | One snapshot, read only, with `intact` |
| POST | `{id}/reopen` | Reopen or request reopening `{ requestKey, reason, explanation }` |
| GET | `closure-approvals?status=&kind=` | The approvers' list |

Status codes:

| Code | When |
|---|---|
| 200 | Success |
| 400 | Invalid input: missing comment, explanation, reason or remarks; bad tolerance |
| 401 | Not signed in |
| 403 | No permission, or deciding your own request |
| 404 | Work order or closure not found |
| 409 | Blocked (all blockers in `errors`), stale calculation, duplicate, version conflict, wrong status |

## 9. Screens

**Work order page:**

| Status | Actions |
|---|---|
| Completed | **Closure Review / Close** (it replaces the old Close status button), **Closure History** |
| Closed | **Closure History**, **Reopen** (Edit only), and a note saying the order is closed |

**Closure review dialog**, with eight sections:

1. **Readiness:** a state banner; KPI cards for planned, good, received and WIP; the header facts; blockers with links; the variance table; approval reasons.
2. **Production:** both formulas and the quantity table.
3. **Material:** the item table, and the job card / batch / warehouse table.
4. **WIP:** each balance with its origin and a link.
5. **Quality:** inspection KPIs and pending items.
6. **Cost:** planned and actual by category; UNKNOWN where a figure is missing.
7. **Approval:** the timeline of closure requests.
8. **Notes.**

Below the sections are: request approval (with an explanation), approve / reject / cancel (with a comment), the remarks field, and Close. Wide tables scroll horizontally inside the dialog. The layout was checked at 1280×720, 1440×900 and 1920×1080.

Other screens:

- **Closure History:** every closure version with its variances, approval status and reopening; any snapshot opens read only with its integrity result.
- **Closure Approvals** (`/ppc/work-orders/closure-approvals`, in the Production Execution menu): filter by status and kind; approve or reject with a comment; your own requests show "another approver decides".
- **Manufacturing Settings:** the eleven closure controls; switches save at once, tolerances through Save.

## 10. Migration 037 and rollback

- **037** adds 11 columns to `PpcManufacturingSettings`, with defaults as above and CHECK 0–100 on the tolerances. It also adds two tables:
  - `PpcWorkOrderClosureRequests`;
  - `PpcWorkOrderClosures`.

  Both have foreign keys to work orders and to each other, status CHECK constraints, and unique indexes for request key, one open request per kind, closure number, one active closure, and closure request key. The migration is additive and safe to re-run.
- **Rollback** drops both tables, then drops the 11 columns together with their default and check constraints. It is safe to re-run.
  - Work orders keep their status: a Closed order stays Closed.
  - The finished goods receipt setting is not touched.
- **Tested on a disposable database** (migrations 015–036, then 037 twice):
  - constraint violations were refused as expected;
  - the rollback was run twice;
  - 037 was re-applied;
  - the database was dropped.

  The Dev database was backed up before 037 was applied.

## 11. Tests

Backend tests live in `PpcWorkOrderClosureTests` (16 tests) and an updated `PpcWorkOrderLifecycleTests`. They cover:

- **Normal closure:** the finished goods blocker and its link; the 400, 409 and stale-fingerprint checks; idempotency; duplicate close and the status route; history and an intact snapshot; a Closed order refusing receipt reversal, scrap, rework, consumption, returns, transfers, reports, status changes and amendments; the snapshot unchanged after a rate change; tampering detected; Store Manager and MRP viewer get 403; nothing posted to SAP.
- **WIP:** a per-batch and per-card WIP blocker; zero WIP off turns it into an approval reason; returns clear it; the material tolerance boundary (9.9999% needs approval, 10% is within tolerance); allow and approve both off → Blocked.
- **Quality:** rejected units without a disposition; open rework; recovered units still to be received; a failed QC step; a failed final inspection; a Closed order refusing inspections.
- **Approval:** a −20% production variance; explanation required; idempotent request; duplicate request → 409; Planner and Store Manager approve → 403; comment required; reject is final; three concurrent requests store one; cancel; self-approval → 403; a stale request after a receipt reversal; approval by another user; three concurrent closes give one closure; the snapshot carries the approvals; audit entries.
- **Cost:** unknown cost → NeedsApproval and never zero; exact rates and times → 0% and no remarks needed; double time on one card → NeedsApproval; tolerance 100% → WithinTolerance with remarks; close without remarks once the cost matches.
- **Reopening:** permissions; reason required; a pending reopen blocks a second one; reject; approve; snapshot 1 unchanged and still intact; closure 2 linked to the reopening; reopening switched off; immediate reopening with approval off; the SAP guard.
- **Material modes:** work order transfer (transfer, issue, consume, a reversed report, a reversed return, WIP origin) and no transfer (issue from the source warehouse, a reversed issue).
- **Settings:** defaults, validation (400), 403, version (409), partial update, audit.
- **Over-production:** a report above the previous step is refused (409); a surplus in the records (an import) is reconciled with the formula intact and needs approval, and the tolerance boundary (19.9999% against 20%).
- **Process loss:** 8 received + 2 lost of 10 good gives 8 accepted and −20%; nothing is received for the lost units.
- **Reversed and cancelled documents:** a reversed scrap, a cancelled rework, a reversed receipt and a reversed report no longer count and are not sources of the calculation; what they had cleared blocks again.
- **Quality hold:** a receipt with any quality status other than NotRequired or Passed blocks closing until it is released.
- **Cost variance by category:** machine, labour and overhead variances each come from their own rate and the extra time of one slow step; the total is their sum; the tolerance decides the outcome.
- **Multiple warehouses:** the same item from two source warehouses is one item line, one batch-table row naming both source warehouses, and both transfer documents are sources.
- **Concurrency:** five simultaneous consumptions of 6 against 20 in WIP store exactly three; the same request key sent three times is stored once; the review agrees with the stored movements.
- **Batch scrap:** a material scrap is never allocated to a batch; the batch rows keep their own quantities (batch WIP − item scrap = item WIP) and a note explains it.

Browser tests live in `workorder-closure.spec.ts`:

| Scenario | Covers |
|---|---|
| H1, H8 | Normal closure in eight sections, the three viewport sizes, a Closed order refusing actions, the read-only snapshot |
| H2 | WIP blocker, link to Material Consumption, return, then Ready |
| H3 | A failed final inspection blocks closing, with a link to Quality Inspection |
| H4, H7 | Production variance approval through the approvals page; Planner, Store Manager and viewer refused |
| H5, H6 | Unknown cost needs approval with the defaults; reopen request and approval; closure version 2; snapshot 1 still readable |
| Settings | The closure settings screen |

## 12. Known limitations

- Immutability is enforced in code and by the hash. There are no database triggers: the test fixture uses temporary tables, which cannot have them.
- Material scrap is not tracked by batch (that is P2), so batch rows can differ from the item line by the scrapped quantity: batch WIP − item scrap = item WIP. The closure never invents a batch allocation: it shows the note, and a batch row whose item has no remaining WIP after scrap is not listed as WIP to clear.
- Quality holds on finished goods receipts cannot be created through the screens until Phase 3 quality; the closure already blocks on any receipt status other than NotRequired or Passed, and this is tested by setting the status in the test database.
- Over-production cannot be reported through the screens (a report is capped at what the previous step handed over); the closure handles it if the records contain it.
- Scheduling: the Gantt browser test used to fail because it grabbed a bar before the board had reloaded; this was a test race, present on the Phase 2 baseline too, and not a calendar defect.
- "Pending approval" is not a separate blocker link: the request is shown in the Approval section and on the approvals page.
- The cost check depends on rates and time logs being maintained. Without them the cost is UNKNOWN, which needs approval when cost approval is on.
- The SAP guard only matters once SAP posting is enabled. Today every document is `NotPosted`.
- The approvals list does not recalculate staleness for every row. Staleness is checked when a request is approved, and it is shown in the work order's review.
