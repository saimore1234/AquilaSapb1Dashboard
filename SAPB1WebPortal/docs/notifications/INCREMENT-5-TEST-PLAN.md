# Increment 5 test plan

For: developers and reviewers. Prepared 28 November 2026. Status: group A and the infrastructure parts of "Failures" **implemented in Phase 5A** (`NotificationDetectionTests`) against a fake detector; group B is covered by [phase 5B's tests](INCREMENT-5B-TEST-PLAN.md); groups C to E are **PROPOSED**.

| Planned | Implemented in 5A as |
|---|---|
| T-A1 to T-A10, T-A13 to T-A16, T-A18 | Yes |
| T-A11 expiry, T-A12 run limit | Yes |
| T-A17 statement and grant list consistency | Existing statements only; detector statements arrive with 5B |
| T-A19 repeated check failure | Bounded by expiry, not by a count |
| T-F1, T-F3, T-F4, T-F9 | Yes, with the fake detector |
| T-F2, T-F5 to T-F8 | With the SAP detectors (5B onward) |

## Rules

- Mock SAP data and the in-process fake mail server only. No live SAP, no real mail.
- The delivery gate stays closed in the application; only tests register their own.
- Portal tables as temporary tables in `tempdb`, as today.
- Mock SAP tables as temporary tables in `tempdb`, with the real query texts redirected to them (the method used by the current read-only test). Dates are built relative to a supplied business date, never the machine clock.
- A mock proves the portal's logic, **not** SAP behaviour. Section 4.2 of the [design](INCREMENT-5-TECHNICAL-DESIGN.md) needs separate confirmation in a test company.

## Baseline to keep

270 backend tests pass and 4 opt-in tests are skipped at commit `db55b5e`; 67 browser checks pass. Every phase keeps them passing.

## Mock dataset

Two companies. In each: active and inactive salespersons with mapped addresses; customers with and without email, one intercompany; orders (open, part-delivered, delivered, closed, cancelled); invoices (unpaid, partly paid, paid, cancelled with its cancellation document, foreign currency, one with installments); payments (one invoice, several invoices, on account, cancelled); two documents with the same number in different series.

## A. Infrastructure (phase 5A)

| ID | Test | Expected |
|---|---|---|
| T-A1 | First run for a new rule | Floor recorded, nothing queued |
| T-A2 | Same page processed twice | One queue row, one ledger row, no second recipient lookup |
| T-A3 | Stop between enqueue and ledger write, then restart | No duplicate; ledger completed |
| T-A4 | Stop between ledger write and position advance | No duplicate |
| T-A5 | Two runners at once | One holds the lease; each document once |
| T-A6 | Lease expires during a long run | Second runner continues; still no duplicate |
| T-A7 | Engine off while documents are added, then on | None of them queued |
| T-A8 | Worker down within the maximum age | Missed documents queued once |
| T-A9 | Worker down beyond the maximum age | Nothing old queued; skipped count recorded |
| T-A10 | Rule edited, disabled, reactivated | Floor reset; nothing from the gap |
| T-A11 | Message past its expiry | Cancelled, never sent |
| T-A12 | Run exceeds the per-rule limit | Stops, records, no partial silent loss |
| T-A13 | Companies A and B with equal `DocEntry` | Both queued, each with its own data; one failing does not stop the other |
| T-A14 | No read connection configured, detector on | Nothing read; no fallback to the application login; error recorded |
| T-A15 | Invalid setting values, unknown company, rule without template | Nothing queued; application keeps running |
| T-A16 | Statement not on the allow-list; changed by one character | Refused |
| T-A17 | Every registered statement | Only listed tables and columns; no write words; matches the grant list |
| T-A18 | `db/014` and rollback: twice, reverse order, with rows present | Clean; unrelated tables untouched |
| T-A19 | Check keeps failing for one message | Ends as failed after the limit |

## B. Sales orders (5B)

| ID | Test | Expected |
|---|---|---|
| T-B1 | New order | Queued once with correct fields, items table and recipients |
| T-B2 | Order added with a lower `DocEntry` after a higher one was read (late commit) | Found through the overlap |
| T-B3 | Order created and cancelled before the first poll | No "created" mail |
| T-B4 | Order cancelled | One "cancelled" mail |
| T-B5 | Order edited without cancellation | Nothing |
| T-B10 | Order cancelled earlier on the day detection starts | Recorded as skipped, not announced |
| T-B11 | Order created before the floor, cancelled after the start | Cancellation announced |
| T-B6 | Conditions on amount, branch, customer group, territory | Only matching orders |
| T-B7 | Inactive salesperson | Never a recipient; manager of an inactive salesperson excluded |
| T-B8 | Same document number in two series | Two separate events |
| T-B9 | More than 200 lines | First 200 and a note |

## C. Invoices and payments (5C)

| ID | Test | Expected |
|---|---|---|
| T-C1 | New invoice | Queued once; paid and outstanding correct |
| T-C2 | Cancellation document appears | No "created" mail for it; one "cancelled" for the original |
| T-C3 | Payment covering one invoice partly | "applied" and "partial" once each, right amounts |
| T-C4 | Payment settling an invoice | "paid" once |
| T-C5 | One payment across three invoices | Three events |
| T-C6 | Two payments for one invoice | Two distinct occurrences |
| T-C7 | Payment on account (no application) | No invoice event |
| T-C8 | Cancelled payment, before and after detection | Before: nothing. After: no further event (known limit recorded) |
| T-C9 | Foreign-currency invoice | Amount and currency consistent |
| T-C10 | Credit memo settles an invoice | No payment event (documented limit) |

## D. Scheduled reminders (5D)

| ID | Test | Expected |
|---|---|---|
| T-D1 | Due in 5, due today, overdue 1, 7, 30 | Each fires on its day only |
| T-D2 | Day before and day after each offset | Nothing |
| T-D3 | Same rule runs every 15 minutes for a day | One reminder per invoice |
| T-D4 | Daily `DaysOverdue > 0` | One per day |
| T-D5 | Month end, leap day, year end | Correct day counts |
| T-D6 | Schedule time zone around midnight | Business date of the zone, not UTC |
| T-D7 | Invoice paid after queueing, before sending | Message cancelled |
| T-D8 | Invoice partly paid after queueing | Amount rule applied: cancelled or sent as decided, recorded |
| T-D9 | Invoice cancelled after queueing | Cancelled |
| T-D10 | Missed runs: one, several | Only the latest, evaluated for its own date |
| T-D11 | Two schedulers claim one occurrence | One runs |
| T-D12 | Run dies half way | Resumes; no duplicates |
| T-D13 | Installments (if used) | Each installment by its own date and balance |
| T-D14 | Digest (if chosen) | One email per salesperson listing exactly their invoices; nobody sees another's |
| T-D15 | 500 qualifying invoices | Run limit and hourly limit hold; other mail not starved beyond the agreed share |
| T-D16 | Intercompany customer | Excluded if that is decided |
| T-D17 | Overdue sales order | One per day per order while open |

## E. State changes (5E)

| ID | Test | Expected |
|---|---|---|
| T-E1 | First snapshot of many open orders | Nothing announced |
| T-E2 | Open to closed; not to partly to fully delivered | One per transition |
| T-E3 | Two changes between polls | Only the net change (documented limit) |
| T-E4 | Reopened and closed again | As decided in D8 |
| T-E5 | Unchanged document with a new update date | Nothing |

## Failures (all phases)

| ID | Test | Expected |
|---|---|---|
| T-F1 | SAP unreachable | Position unchanged; nothing queued; later success catches up |
| T-F2 | Permission denied on one table | Same; error type logged without server details |
| T-F3 | Command timeout in the middle of paging | Completed pages kept; no skip |
| T-F4 | Empty salesperson list | Nothing queued or sent |
| T-F5 | Empty document tables | High-water 0; no error |
| T-F6 | Missing column (schema difference) | Rule shows an error; other rules run |
| T-F7 | Null salesperson, customer, due date, e-mail | No crash; no wrong recipient |
| T-F8 | Very long names, characters such as `;` `'` `<` in SAP data | Escaped in mail; no header injection; limits respected |
| T-F9 | Logs after every failure test | No connection string, password or full address |

## Screens and browser

Detector state and last error per rule (if shown), skipped-run notice, reminder texts, phone width, permissions: a login without the permission sees none of it.

## Not testable without approval

A live read-only trial (phase 5F): effective permissions of the account, counts for one chosen day compared with SAP, query timings, and the SAP assumptions U1 to U8. **Each needs your approval at that time.**
