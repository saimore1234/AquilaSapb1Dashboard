# Batch genealogy and traceability (Phase 3 P2)

Migration **038** (`SAPB1.Api/db/038_PpcBatchGenealogy.sql`, rollback `038_PpcBatchGenealogy_rollback.sql`). Everything here lives in the **portal database**. SAP item, warehouse, batch and stock data are only read; nothing is posted to SAP (posting stays disabled and goes through the existing stock posting adapter, which returns *NotPosted*).

## What it adds

| Area | Behaviour |
|---|---|
| Genealogy | One row per recorded contribution of an **input batch** to an **output batch**: item, batch, warehouse, quantity, UOM, work order, job card, operation, production entry, finished goods receipt or rework, who and when. |
| Input → output allocation | After a finished goods receipt into a batch, the operator opens **Batch origin** on the receipt (Work order → Finished goods) and chooses which consumed input batches, and how much of each, went into that batch. Nothing is split proportionally, one-to-one or otherwise assumed. |
| Quality by batch | An inspection can name one or more batches (one line per batch, with inspected / accepted / rejected quantity). A batch's quality status is the newest of its inspection result and its Hold / Release / Reject events. |
| Blocking | A batch that is **Failed, On hold or Rejected** cannot be selected, transferred, issued or consumed. The check is on the server (the batch list also shows it unselectable, with the reason). Returns are not blocked. |
| Scrap | Material scrap may name the batch it came out of; the batch's WIP is reduced. Scrap with no batch is stored with `BatchAllocation = 'Unallocated'` and shown as an exception; it is never assigned to a batch. |
| Rework | A rework order may name the batch it is for. When the recovered units are received into a different batch, the parent → child link is recorded in the genealogy (type *Rework*) and the result batch is stored on the rework order. |
| Trace page | `/ppc/batch-trace`: search, summary, **Overview**, **Forward**, **Backward** (interactive trees), and the **Movement register**. |
| Reports | Batch Genealogy, Batch Consumption, Finished Goods Batch Origin, Quality Batch History, Batch Scrap and Rework (Reports → Traceability), with search, date range, paging and CSV. |

## Data model

* `PpcBatchGenealogy` — `EventType` Production / Rework / Reversal; `Status` Active / Reversed; `Quantity > 0`; `EventKey` unique per company (idempotency); `ReversalOfId` points to the reversed row. A unique filtered index prevents two active lines for the same (receipt or rework, input item, input batch). Indexes on input batch, output batch and work order serve the trace queries.
* `PpcQualityInspectionBatches` — unique (inspection, item, batch).
* `PpcBatchQualityEvents` — Hold / Release / Reject with mandatory reason, `RequestKey` unique.
* `PpcScrapEntries` gains `BatchNo`, `JobCardId`, `OperationRowId`, `BatchAllocation` (`NotApplicable` / `Allocated` / `Unallocated`).
* `PpcReworkOrders` gains `BatchNo`, `ResultBatchNo`.

History is never edited or deleted. A correction marks the original row *Reversed* and writes a *Reversal* row with the reason and user; every action is also written to the master audit log.

## Rules enforced on the server

* An allocation line must be a batch **this work order actually consumed**; the quantity may not exceed *consumed − already allocated* to other outputs; no duplicate active line per receipt; a batch cannot be made from itself; a loop (an input that is already a descendant of the output) is refused (*circular lineage*).
* The same request key sent twice is stored once; reusing a key for a different allocation is a conflict (409).
* A closed work order's genealogy cannot change (reopen it first); a reversed receipt cannot be allocated to, and reversing a receipt reverses its genealogy lines.
* Hold needs *PPC Edit*; Release and Reject need *PPC Approve* on work orders; allocation needs *PPC Create*; reversing an allocation needs *Approve*. Unauthenticated calls get 401, missing permission 403, unknown records 404.
* Quantities must be above zero with at most six decimals; batch numbers must exist in SAP or in the portal (for hold, release, reject and inspection lines).

## API

| Method and route | Purpose |
|---|---|
| `GET /api/ppc/batch-trace?batchNo&itemCode` | Overview: stock, SAP documents, portal movements, quality, inspections, scrap, rework, genealogy, origin, warnings |
| `GET /api/ppc/batch-genealogy?batchNo&itemCode&direction=Forward\|Backward&depth&maxNodes` | Graph (nodes + edges), bounded: depth 1–12 (default 6), nodes 10–1000 (default 200); `truncated` and `warnings` say when it was cut or lineage is missing |
| `GET /api/ppc/batch-movements?…&page&pageSize&sort&desc` | Movement register, filtered / sorted / paged on the server (page size ≤ 500) |
| `GET /api/ppc/batch-quality`, `GET …/events`, `POST /api/ppc/batch-quality` | Status, history, Hold / Release / Reject |
| `GET /api/ppc/work-orders/{id}/receipts/{receiptId}/genealogy` | Links and the candidate batches (consumed, allocated, available) |
| `POST …/receipts/{receiptId}/genealogy` | Record input batches and quantities |
| `POST /api/ppc/work-orders/{id}/genealogy/{linkId}/reverse` | Reverse one link |
| `POST …/scrap`, `…/rework`, `…/inspections` | Accept the optional batch fields described above |

## The trace views

* **Forward** from a batch follows recorded allocations to the output batches that used it, then onward (multi-level BOM and semi-finished goods), up to the depth and node limits.
* **Backward** from an output batch follows them to the input batches, and further back through semi-finished batches.
* A batch reached by two paths is drawn once; later references show *shown above*. Each batch links to its own trace, each edge to its work order, job card, receipt or rework. Quality markers (Failed / On hold / Rejected / Passed / Released) are shown on the nodes.
* The *work order level* block on the Overview is the older coarse view (every consumed batch of the work orders that received the output). It is labelled as **not an allocation** and is never used to draw the trees.

## Movement register

Columns: date, batch, item, movement (Transfer, Issue, Consumption, Return, Receipt, Scrap), from / to warehouse, quantity and UOM, work order, job card, operation, source document (linked), user, status (Posted / Reversed) and origin (SAP posted vs *portal only*). Original and reversal rows are both listed. With a single batch and item chosen, SAP's own documents for it are merged in (read only). CSV exports the filtered rows (at most 500 per export, stated in the file).

## Limitations (stated, not hidden)

* **Genealogy exists only where an operator recorded it.** Existing history has none; batches with no allocation show "no recorded input batch" and a warning, never an inferred link.
* A portal-received finished goods / semi-finished batch can be chosen as a *component* of another work order only after it exists in SAP, because batch selection reads SAP stock and posting to SAP is disabled. Until then the multi-level link can only be recorded where the batch is consumed by the second order.
* Rejected finished units carry no batch (a rejected unit is not yet in any batch); only material scrap and rework take a batch.
* Batch status is derived from portal inspections and Hold / Release / Reject events; SAP's own batch status is shown for stock selection (locked / expired) and is not changed.
* No attachments or source-document header fields beyond the batch lines.
* Cross-company traceability is not provided; every query is scoped to the company.

## Operating notes

1. Back up `SapB1Portal_Dev`, verify the backup (`RESTORE VERIFYONLY … WITH CHECKSUM`).
2. Test 038, 038 rollback and 038 again on a disposable database.
3. Apply 038 to the target database; it is additive (new tables, nullable or defaulted columns, filtered indexes) and safe to re-run.
4. Rollback (`038_PpcBatchGenealogy_rollback.sql`) drops the three new tables and the added columns; recorded genealogy is lost when it is run.
