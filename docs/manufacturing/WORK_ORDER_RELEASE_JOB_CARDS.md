# Work order release, job cards, job card material and Finish

Manufacturing phase 2, plus the correction to job card material handling. Everything here lives in the portal database. SAP B1 is only read; nothing is posted to it.

## 1. Release → job cards

- Lifecycle: Draft → Released → InProgress → Completed → Closed (OnHold and Cancelled as before).
- **Release** (`PUT /api/ppc/work-orders/{id}/status`, `to = Released`) checks the following first and reports every problem in one 409:
  - quantity is above zero;
  - materials are present;
  - job card mode has operations, and each operation has an active workstation;
  - the Portal BOM version is Active, or the SAP BOM still exists;
  - the finished goods warehouse is set; a WIP warehouse is set when transferring against job cards;
  - every warehouse exists in SAP (OWHS);
  - the sales order line is still open and is not over-planned.
- The same transaction makes **one job card per operation**, in sequence. `generateCards` defaults to `true`.
  - "Release without job cards" sends `false`.
  - A Direct order makes no cards.
  - A second release is refused with a 409, so nothing is ever made twice.
- **Sequence:** a card starts only when every job card of the previous mandatory step is Completed.
  - The exception is a BOM or routing operation marked **Allow overlap**. That step may start on the good units already handed over.
  - The server enforces the rule (`SequenceBlock`), and the card shows it in the panel "Previous / this / next".
- Job card endpoints: `GET /api/ppc/job-cards/{id}/sequence` and `GET /api/ppc/job-cards/{id}/connections`.

### Migration 035 (`035_PpcOperationOverlap.sql`)

- Adds `AllowOverlap BIT NOT NULL DEFAULT 0` to `PpcBomOperations`, `PpcRoutingOperations` and `PpcWorkOrderOperations`.
- Operations of orders that were already Released, InProgress or OnHold get `1`, so they keep the rule they were released under.
- The script is additive and safe to re-run.
- Rollback: `035_PpcOperationOverlap_rollback.sql`. It finds each default constraint by column, then drops the constraint and the column. It was verified on a throwaway LocalDB database.
- Back up the database first.

## 2. Material when "Transfer Material Against = Job Card"

| Mode | Transfer | Before consumption | Consumption |
|---|---|---|---|
| Work Order | On the work order | Issue to the operation (WO level), as before | On the work order |
| No transfer (skip) | — | Issue straight from the source warehouse, as before | On the work order |
| **Job Card** | **To each job card** | **Nothing.** The transfer is the WIP availability. | On the job card, or from the work order's **Material Consumption**, always stored against the card and batch |

- In job card mode, consumption room = transferred − returned − consumed, per card and per batch (`MaterialService.MoveAsync`, `WipBucketsAsync`).
- `MoveAsync` records the card's portal-only assignment (an `Issue` row, reason "Assigned to the job card with its consumption") inside the consumption's own locked transaction.
  - The assignment is never a separate step and never posts anything.
  - Because of it, the existing WIP, scrap, backflush and report figures keep counting each unit once.
- Validations:
  - nothing above the card's WIP, per batch;
  - nothing from another card's or another work order's material;
  - no expired batch, and no batch the card does not hold;
  - one storage per request key;
  - the per-company `PpcLock` serializes concurrent requests;
  - every movement is in the audit trail of the card and of the work order.
- Consumption is allowed once the card has started, **including after the card is Completed**. A card no longer needs 100% consumption to complete. Using less than the BOM is allowed; the rest stays in WIP or is returned.
- The job card's Material tab shows, per component: Required, Transferred, Consumed, Returned, Available in WIP, Remaining, Pending transfer and Batches in WIP. There is no Issued column and no "Issue all".

### Work order Material Consumption (job card mode)

- `GET  /api/ppc/work-orders/{id}/card-consumption`: every card's components, with batch rows.
- `POST /api/ppc/work-orders/{id}/card-consumption` (PPC Create): `{ requestKey (≤20), lines: [{ jobCardId, itemCode, batchNo, quantity }], reason }`.
- `GET  /api/ppc/work-orders/{id}/card-consumption` also returns `returns`: the return history, one row per return movement (job card, step, item, batch, quantity, WIP → source warehouse, date, reason, user), newest first.
- `POST /api/ppc/material-transfers/work-orders/{id}/card-returns`: same body, reason required. Each line goes through the job card return, so every quantity, batch and warehouse rule applies: a line cannot return more than the card's batch still holds in WIP (transferred − returned − consumed). The old route `POST /api/ppc/work-orders/{id}/card-returns` was removed.

#### Store Manager permissions

The return endpoint is under the `material-transfers` page, so the global page filter checks **Create on PPC / material-transfers**, not Create on work-orders. The seeded StoreManager role (PPC View, Create and Approve, with Create, Edit and Approve denied on work-orders) gets:

| Action | Store Manager |
|---|---|
| Open the work order, its Material Consumption screen, quantities and return history | allowed (View) |
| Return unused job card material (`…/material-transfers/work-orders/{id}/card-returns`) | allowed |
| Record consumption on the work order (`…/card-consumption` POST) | 403 (work-orders Create denied) |
| Release, start, hold, complete, close, Finish (`…/status`, `…/finish`) | 403 |
| Material amendments (BOM snapshot changes) | 403 |
| Start or complete job cards | 403 |
| Change manufacturing settings | 403 (needs PPC Edit) |

In the UI, the Material Consumption button appears for job card mode orders when the user can consume, or can return (Create on material-transfers). A user who can only return sees only the Return tab.
- Each card's lines go through the job card movement (`CardMovesAsync` → `MaterialService.MoveAsync`). There is no second consumption engine.

## 3. Finish (job card mode)

- `GET /api/ppc/work-orders/{id}/finish-check` returns three lists, each item with a link:
  - **blocking**:
    - a mandatory job card is not completed, or a card is still running;
    - nothing has been produced;
    - an open rework order;
    - a quality step without a passed inspection, or a failed final inspection;
    - material issued and not used;
    - a transfer whose SAP posting is pending or failed;
    - with manual consumption, a card that produced but recorded no consumption of a component it received;
  - **needReason**: closing short, which needs a reason and the approve permission;
  - **notes**: material left in WIP, good units not yet received into the FG warehouse (still possible after finishing; see section 4), optional cards that will be cancelled.
- The check also returns `requireFgReceipt` and `pendingReceiptQty`.
- `POST /api/ppc/work-orders/{id}/finish` (PPC Edit) completes the order through the normal status move.
- In job card mode the same check also guards `PUT …/status` to Completed, so no page can bypass it.
- The work order page shows **Material Consumption** and **Finish** in its action bar for job card mode. Finish replaces the plain Complete action.

## 4. Manufacturing setting: require finished goods receipt before finish

- Table `dbo.PpcManufacturingSettings`, one row per company: `RequireFgReceiptBeforeFinish` (BIT, default 0), plus `Version`, `UpdatedBy` and `UpdatedAt`. When there is no row, the defaults apply.
- Migration `036_PpcManufacturingSettings.sql`, with rollback `036_PpcManufacturingSettings_rollback.sql` (drops the table). Both are re-runnable, and the rollback was verified on a throwaway LocalDB database.
- `GET /api/ppc/manufacturing-settings` (PPC View) and `PUT /api/ppc/manufacturing-settings` (PPC Edit; body `{ requireFgReceiptBeforeFinish, version }`, 409 on a stale version). Every change is written to the audit log.
- UI: **PPC → Masters → Manufacturing Settings** (`/ppc/manufacturing-settings`). Users without the edit permission see the setting read-only.
- **Pending receipt quantity** = good units of the last step's production reports (not reversed) with no posted receipt, plus recovered units of completed rework orders with no posted receipt. A receipt clears its whole report; any process loss on it counts as accounted for.
- **OFF (default):** behaviour is unchanged. Finish lists the pending quantity as a note.
- **ON:**
  - Finish lists a blocking item: "{n} good units are not yet received into {warehouse}…", with a "Receive finished goods" link that opens **Finished Goods Receipt** (`/ppc/finished-goods?workOrder={id}`) with the work order already chosen.
  - `POST …/finish` and `PUT …/status` to Completed both return 409 until nothing is pending. This applies in every execution mode (job card, work order transfer, no transfer).
  - With a partial receipt, the remaining quantity is shown and Finish stays blocked until it is received.
