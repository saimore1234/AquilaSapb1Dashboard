# Batch selection and batch traceability (PPC)

Status: implemented 2026-12-03, uncommitted on `feature/production-masters`. SAP posting stays disabled. SAP batch tables are read only; every movement is written to the portal database.

## Why

On the work order transfer page the batch was a free-text box. Users typed the item code into it, and the server refused the transfer: "batch 06331516300 has only 0 in 02-PLANT". The real SAP batches of that item in 02-PLANT are `47` (598,900), and for item 04315180021000420267 `01/10/2026` (100,000). Users now pick batches from a list, so this mistake can no longer be typed.

## Where it applies

**Screens with a batch selector**

| Screen | Source of the batches | Partial allowed |
|---|---|---|
| Work order Material Transfer (`/ppc/work-orders/:id/transfer`) | source warehouse stock (the list can switch warehouse) | yes, it lowers the line |
| Job card "Transfer material" dialog | source warehouse stock | yes |
| Job card Material Balance: consume and return | what the card holds in WIP, per batch | yes |
| Work order movement form (Transfer, Issue, Consumption, Return), also on Material Issue / Consumption / Return pages | Transfer and direct issue: store. Otherwise: what the order or card holds in WIP | yes |
| Finished goods receipt | new batch (number, manufacturing date, expiry date) or existing batch | n/a |
| Bulk "Issue all / Consume all" | automatic, from WIP holdings | n/a |
| Backflush | automatic: split over the batches held in WIP, first transferred first | n/a |

**Not covered, and why.** The portal has no purchase receipt, delivery or stock adjustment entry screens. Purchasing, sales and inventory pages are read-only SAP views. Batch selection for those needs new transaction modules first.

## Shared component

`frontend/sap-b1-web/src/features/ppc/kit/BatchSelection.tsx` is the one shared component:

- `BatchSelectionDialog` shows the batch list:
  - columns: select, batch, item, description, warehouse, available, reserved, expiry, manufactured, admitted, status, quantity
  - search, warehouse filter, an "expiring on or before" filter and an "only batches with stock" toggle
  - sort by expiry or batch number, Refresh availability, and "Earliest expiry first" auto-allocation
  - totals for required, selected and still to allocate (or over by), plus a shortage warning
  - Confirm needs the exact quantity, or less where the transaction allows a partial quantity.
- `BatchCell` is the batch column of a transaction line:
  - shows "—" for items that are not batch managed
  - proposes the earliest-expiring batches as soon as a quantity is entered, and opens the list
- `ReceiptBatchFields` holds the batch fields of a finished goods receipt (New or Existing, with dates and a duplicate warning).

## Server rules (`Services/Ppc/Execution/BatchSelection.cs`)

**Store availability** for a batch is SAP `OBTQ.Quantity` − `OBTQ.CommitQty` − what portal documents already moved out of that warehouse and batch. Portal documents are not posted to SAP, so the server subtracts them itself.

A batch cannot be selected when:
- it is expired
- SAP status is not released (`OBTN.Status` 1 = not accessible, 2 = locked)
- it has nothing available

**WIP holdings** are per batch and per work order, or per job card in job card mode, from posted portal movements:
- Issue takes from transferred − returned − issued.
- Consumption takes from issued − consumed. In work-order mode, where nothing is issued separately, it takes from transferred − returned − consumed.
- Return takes from what is held and not yet issued (job card mode) or not yet consumed (work-order mode).

**Every movement is checked again on the server**, under a per-item application lock (`sp_getapplock`, transaction-owned), so two users cannot take the same stock. The checks are:
- the batch quantities add up exactly to the line quantity
- no batch is listed twice
- the batch belongs to the item and is in that warehouse
- the batch has enough available
- the batch is not expired. Returns may still move an expired batch back to the store.
- items that are not batch managed carry no batch
- a batch-managed item without batches is refused. The exception is automatic flows (bulk moves, backflush), which split the quantity over the batches held.

**Storage.** Each batch is stored as its own movement row in `PpcMaterialMovements.BatchNo`. Request keys are `key`, `key#2`, `key#3`…, so a repeated submission is still recognised.

**Finished goods receipt.** A new batch number must not exist for the item in SAP, nor on another work order's receipt. Its dates are checked:
- manufactured on or before the receipt date
- expiry after both the receipt date and the manufacturing date

An existing batch keeps its dates and may not be expired. The receipt is recorded in the portal only: the SAP batch is created only by the authorised posting workflow.

## Traceability

The page is `/ppc/batch-trace` (menu: Production Execution → Batch Traceability), backed by the API `GET /api/ppc/batch-trace?batchNo=&itemCode=`. Batch numbers in the movement and receipt tables link to it.

The page shows:
- **SAP stock per warehouse.**
- **SAP documents** from the batch log `OITL`/`ITL1`: GRPO, goods issue, transfers and others.
- **Portal movements**, with work order, job card, transfer document and SAP status.
- **Totals.**
- **Forward:** the finished goods made by the work orders that consumed the batch.
- **Backward:** the component batches consumed by the work orders that produced a finished goods batch.

## APIs

| Endpoint | Purpose |
|---|---|
| `GET /api/ppc/batches?itemCode&warehouse` | store batches with availability and rule text |
| `GET /api/ppc/work-orders/{id}/wip-batches?itemCode&kind=Issue\|Consumption\|Return&jobCardId` | WIP holdings per batch |
| `GET /api/ppc/batch-trace?batchNo&itemCode` | traceability |

Movement bodies accept `batches: [{ batchNo, quantity }]` on:
- transfer lines (work order and job card)
- the movement endpoint
- job card consumption and return lines

The receipt body accepts `batchNo`, `batchMode` (`New` or `Existing`), `batchManufacturingDate` and `batchExpiryDate`.

## Database

Migration `031_PpcBatchSelection.sql` (rollback alongside) is additive:
- adds `PpcFinishedGoodsReceipts.BatchManufacturingDate`, `BatchExpiryDate` and `BatchIsNew`
- adds a filtered index `IX_PpcMaterialMovements_Batch`

It was applied to `SapB1Portal_Dev` after a verified backup.

## Tests

- **Backend.** `PpcBatchSelectionTests` has 7 tests covering:
  - list rules
  - a multi-batch transfer and every refusal
  - concurrency
  - job card consume and return by batch
  - backflush split first transferred first
  - finished goods new and existing batches
  - traceability

  `PpcJobCardExecutionTests` also checks the batch list endpoint.
- **Browser.** `e2e/tests/batch-selection.spec.ts` runs the acceptance flow:
  - a job card transfer split over two batches through the list (the expired batch shown but not selectable)
  - server refusals: an expired batch, a typed item code, a short allocation
  - consumption in earliest-expiry order
  - a return of the batch still held
  - after a refresh, every movement keeps its batch
  - the traceability page, reached from the movement's batch link

  The demo host seeds the batch-managed `DEMO-RESIN` with batches `RES-A`, `RES-B` and `RES-OLD` (expired).

## Known limits

- Batches of finished goods received only in the portal, and not yet posted to SAP, are not offered by the store list, because they are not in SAP's batch tables.
- Items managed by both serial number and batch take serial numbers as before. There is no combined serial-in-batch selection.
- Backflush on a skip-transfer work order issues straight from the store, so nothing is held in WIP to split by. It records the issue and consumption without a batch. Use the movement form, which offers batches, for those orders.
- The portal's movements reduce availability only in the portal. SAP itself does not see them until posting is enabled.
