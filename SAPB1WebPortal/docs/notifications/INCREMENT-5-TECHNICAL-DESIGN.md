# Increment 5 technical design: SAP Business One event detection

For: the project owner and developers. Prepared 28 November 2026 against commit `db55b5e`. Sections 1 to 13 are the analysis as written then. **Phase 5A has since been built; section 14 says what was built and where it differs. Phase 5B is described in [its own document](INCREMENT-5B-TECHNICAL-DESIGN.md), which replaces sections 5.1 and 6.3 for sales orders.** Nothing was run against SAP.

Companion documents: [DBA read-only access](INCREMENT-5-DBA-READONLY-ACCESS.md), [test plan](INCREMENT-5-TEST-PLAN.md), [short plan](INCREMENT-5-PLAN.md).

## 0. Labels

| Label | Meaning |
|---|---|
| **VERIFIED** | Read in the committed code, or returned by the earlier read-only SAP check of November 2026 (table counts and column presence only). "Used by the portal" means committed queries use it; they were not re-run for this analysis |
| **PROPOSED** | A design choice that is not built |
| **UNVERIFIED** | An assumption about SAP behaviour or schema that nothing here proves |
| **REQUIRES DBA APPROVAL** | Changes SQL Server security or needs someone with database rights |

Every SQL statement in this document was syntax-checked offline with Microsoft's T-SQL parser (17 of 17 parsed). Parsing does not check table or column names.

## 1. Summary

- The queue, safeguards and delivery from increments 1 to 4 can be reused. **No detector, scheduler or position-handling code exists.**
- Reading the code found **gaps that must be closed before any detector queues a message** (section 3). The most serious: reminders are not rechecked before sending, enqueueing ignores the engine switch, and nothing stops an old backlog being sent once delivery is opened.
- Sales order and invoice creation, cancellation and due/overdue reminders look feasible. Payment and status-change events are feasible with stated limits.
- **There is no rule-builder screen.** Rules, templates and schedules can only be created through the API (VERIFIED: the web client has no `rules` or `templates` calls). The screens are increment 6.
- Delivery stays closed throughout (`ClosedDeliveryGate`).

## 2. Existing architecture (VERIFIED)

| Part | What the committed code does |
|---|---|
| Event catalog (`EventCatalog`) | Events are code entries: id, category, trigger type (`Event` or `Scheduled`), document type, typed fields, allowed recipients, status. All are `PendingIntegration` or `Unsupported`, so no rule can be activated outside tests |
| Conditions (`Conditions`) | AND/OR tree, at most 3 deep and 50 tests, over catalogued fields. Date operators include `DaysBefore n` and `DaysAfter n`, which match **one exact day** relative to a supplied "today" |
| Rules (`NotificationService`, `NotificationStore`) | Draft, Active, Disabled. Any edit returns a rule to Draft. `Scheduled` events need a schedule; others must not have one |
| Schedules (`ScheduleCalculator`) | Daily, Weekly, Monthly, Interval (15 minutes to 7 days), time zone, start and end. `NextRunAtUtc` is set at activation and **nothing reads or advances it** |
| Tables from 011 | `NotificationEventPosition` (key: company + event) and `NotificationScheduleRun` (unique rule + occurrence) exist. **No code uses either** |
| Enqueue (`NotificationEnqueuer`) | Only way into the queue. Needs an active rule and template, checks conditions, resolves recipients, renders, inserts. One email per event |
| Duplicate key | Event path: company + rule + event + document reference + occurrence (+ salesperson for summaries). Schedule path (`OccurrenceAtUtc` set): company + rule + **run time to the minute** + document |
| Recipients (`RecipientResolver`) | All safeguards; re-run at send time; an inactive salesperson never receives |
| Worker and delivery | `NotificationWorker` (sending off by default), `DeliveryProcessor` (claim, recheck, reserve, send, record), lease recovery, 100 per hour, unknown outcomes held |
| Background SAP | `BackgroundSapDirectory` builds the **same connection the application uses**, wrapped by `ReadOnlySql`, which accepts exactly two statements (salespersons, partner addresses) |
| SAP credentials | Database server configuration (password encrypted with Data Protection) or `CompanyConnectionStrings:{Code}` from secrets or environment |
| Permissions | `Notification.*`, administrators only; data-restricted roles refused |
| Audit and log | `NotificationAudit` (never deleted), `NotificationLog` (90 days, addresses masked) |
| Screens | Manager mapping, user emails, safeguards, preview and test, queue, history, delivery logs |

## 3. Gaps found in the code

These are findings, not yet fixes. "5A" means the fix belongs in the first phase.

| # | Finding (VERIFIED by reading) | Effect | Proposed change | Phase |
|---|---|---|---|---|
| G1 | The send-time check covers the rule and recipients, **not the business fact** | An invoice paid after queueing still gets an "overdue" email | Per-event "still true" check just before sending; cancel if not | 5D |
| G2 | `EnqueueAsync` does not read the engine switch | A detector could queue while the engine is off | Detector checks the switch and also resets its baseline (section 6.5) | 5A |
| G3 | A queued message waits up to 90 days | Opening delivery later releases an old backlog | Add `ExpiresAtUtc` per message (default 24 hours for event mail, end of business day for reminders) | 5A |
| G4 | Enqueue always judges conditions as of "now" | A recovery run cannot evaluate a missed day | Add an as-of date to the request and the stored context; recipient conditions at send time use it too | 5A |
| G5 | The schedule-path key contains the run time | A 15-minute rule would repeat the same reminder every 15 minutes | Detectors use the event-path key with occurrence `asof:yyyy-MM-dd`; do not set `OccurrenceAtUtc` for reminders | 5D |
| G6 | Duplicates and "nobody eligible" are discovered only after recipients are resolved and lines logged | Every overlap or rerun repeats SAP queries and log lines | A detection ledger consulted before enqueue | 5A |
| G7 | Each enqueue reads salespersons twice and runs two partner queries per address | Hundreds of reminders mean thousands of queries | Cache the directory for one detection run | 5A |
| G8 | No limit on messages per run | A wrong rule can fill the queue | Per-rule run limit (proposed 200); stop and record | 5A |
| G9 | No separate background connection; falls back to the application's login | The read-only account cannot be used | New setting; **no fallback** when detection is on | 5A |
| G10 | The allow-list holds two statements and only normalises `@cardTypes` | Detector queries would be refused | Detectors register their statements; generalise the list-parameter normalisation | 5A |
| G11 | `NotificationEventPosition` is keyed per event; schedule runs have no lease | Cannot give each rule its own starting point or recover a dead run | New tables in `db/014` (section 6.2) | 5A |
| G12 | Catalog gaps: no currency field; payment events carry invoice fields; several requested events are missing | Amounts without currency; some rules impossible | Section 8 | 5B–5E |
| G13 | `DocumentOwner` and `DocumentCreator` have no data source, and the earlier check found **no employee with an email** | These recipients resolve to nothing | Do not offer them for increment 5 events | 5B |
| G14 | A message whose pre-send checks keep failing is retried without end | One bad record recurs until expiry | Fail after a number of check failures | 5A |

### Existing issues noticed outside the notification engine

- **Possible defect in payment screens (UNVERIFIED against data).** `SqlSalesService.cs:483` joins `RCT2.DocNum = ORCT.DocEntry` and `RCT2.DocEntry = OINV.DocEntry`. `SqlSalesService.cs:646`, `SqlFinanceService.cs:589` and `:623` instead treat `RCT2.DocEntry` as the payment and `RCT2.InvoiceId` as the invoice. The two contradict each other. Community posts support the first form for the invoice side. If so, the "applied invoices" shown on incoming-payment screens may be wrong. Worth a read-only check; not changed here.
- Connection strings for database-configured companies are built by joining text (`BuildSqlConnectionString`), so a password containing `;` would be misread. Use `SqlConnectionStringBuilder` for the new setting.

## 4. SAP data

### 4.1 Evidence

| Table | Purpose | Columns | Status |
|---|---|---|---|
| `ORDR` | Sales order header | `DocEntry, DocNum, DocDate, DocDueDate, DocStatus, CANCELED, DocTotal, DocCur, CardCode, CardName, SlpCode, BPLId, UpdateDate, UpdateTS, CreateDate` | VERIFIED (used by the portal) |
| `ORDR` | | `CreateTS, UpdateTS` present | VERIFIED (earlier check) |
| `RDR1` | Order lines | `DocEntry, LineNum, ItemCode, Dscription, Quantity, OpenQty, LineStatus, ShipDate, LineTotal, WhsCode` | VERIFIED (used) |
| `OINV` | A/R invoice header | as `ORDR` plus `PaidToDate` | VERIFIED (used), except `CreateTS`: UNVERIFIED |
| `INV1` | Invoice lines | `DocEntry, LineNum, ItemCode, Dscription, Quantity, LineTotal, WhsCode` | VERIFIED (used) |
| `INV6` | Installments | `DocEntry, InstlmntID, DueDate, InsTotal, PaidToDate` | **UNVERIFIED**: the portal never reads this table |
| `ORCT` | Incoming payment | `DocEntry, DocNum, DocDate, CardCode, DocTotal, DocCurr, Canceled, CreateDate` | VERIFIED (used / earlier check) |
| `ORCT` | | `DocType` value for customer payments | UNVERIFIED |
| `RCT2` | Payment applications | `DocNum` = payment entry, `DocEntry` = invoice entry, `InvType` 13 = A/R invoice, `SumApplied` | **UNVERIFIED** (code is inconsistent, see section 3) |
| `ITR1`, `OITR` | Internal reconciliations | used by the ageing report | Not needed for the first events |
| `OCRD, OCRG, OTER, OSLP, OBPL, OWHS, OCPR, OHEM` | Customer, group, territory, salesperson, branch, warehouse, contacts, employees | as in section 5 | VERIFIED (used) |

Volumes (VERIFIED, earlier check, 30 days): about 170 sales orders, 230 A/R invoices, 200 incoming payments. Approval requests are common (about 1,270 in 90 days). The number of **open** invoices and orders is unknown.

### 4.2 SAP behaviour that must be confirmed (all UNVERIFIED)

| # | Assumption | Why it matters | How to confirm |
|---|---|---|---|
| U1 | `DocEntry` only increases and is never reused | Basis of "new document" detection | DBA / consultant |
| U2 | `CANCELED` is `N`, `Y` (cancelled original) or `C` (cancellation document). Sources disagree about `C` | Cancel events; avoiding a "new invoice" mail for a cancellation document | Read-only trial: count by value |
| U3 | Cancelling, closing, delivering and paying all update `UpdateDate` on the header | Change detection | Test company: perform each action and compare |
| U4 | `CreateTS`/`UpdateTS` are integers in `HHMMSS`. SAP states `CreateTS`, not `DocTime`, is the maintained field | Only if time-of-day is ever compared; the design avoids it | Read-only trial |
| U5 | `PaidToDate` includes payments, credit memos and reconciliations (the portal's code comment says so) | Outstanding and "paid" events | Compare with SAP ageing |
| U6 | Whether the company uses payment installments | If so, header due date and balance are wrong per installment | Count invoices with more than one `INV6` row |
| U7 | `DocTotal` and `PaidToDate` are local currency; foreign invoices also have `DocTotalFC`/`PaidFC` | Amount and currency shown in mail | Consultant; test company |
| U8 | Documents awaiting approval are drafts and do not appear in `ORDR`/`OINV` | "Created" then means approved and added | Test company |

## 5. Proposed read-only queries (PROPOSED)

All values are parameters. `@Batch` limits each page. Nothing is built from user input. `IN @x` is expanded by Dapper.

### 5.1 Sales orders

```sql
-- Q1 high-water mark
SELECT ISNULL(MAX(h.DocEntry), 0) FROM ORDR h

-- Q2 new orders (header)
SELECT TOP (@Batch) h.DocEntry, h.DocNum, h.DocDate, h.DocDueDate, h.DocStatus, h.CANCELED, h.DocTotal, h.DocCur,
       h.CardCode, h.CardName, c.E_Mail AS CustomerEmail, g.GroupName AS CustomerGroup, t.descript AS Territory,
       h.SlpCode, s.SlpName, h.BPLId, b.BPLName, h.CreateDate, h.CreateTS, h.UpdateDate, h.UpdateTS
FROM ORDR h
LEFT JOIN OCRD c ON c.CardCode = h.CardCode
LEFT JOIN OCRG g ON g.GroupCode = c.GroupCode
LEFT JOIN OTER t ON t.territryID = c.Territory
LEFT JOIN OSLP s ON s.SlpCode = h.SlpCode
LEFT JOIN OBPL b ON b.BPLId = h.BPLId
WHERE h.DocEntry > @AfterDocEntry AND h.DocEntry <= @UpToDocEntry
ORDER BY h.DocEntry

-- Q3 changed since a date (state comparison decides what changed)
SELECT TOP (@Batch) h.DocEntry, h.DocStatus, h.CANCELED, h.UpdateDate, h.UpdateTS
FROM ORDR h
WHERE h.UpdateDate >= @SinceDate AND h.DocEntry > @AfterDocEntry
ORDER BY h.DocEntry

-- Q4 delivery state from the lines
SELECT l.DocEntry, COUNT(*) AS LineCount, SUM(CASE WHEN l.LineStatus = 'O' THEN 1 ELSE 0 END) AS OpenLines,
       SUM(l.Quantity) AS Quantity, SUM(l.OpenQty) AS OpenQuantity, MIN(CASE WHEN l.LineStatus = 'O' THEN l.ShipDate END) AS NextShipDate
FROM RDR1 l
WHERE l.DocEntry IN @DocEntries
GROUP BY l.DocEntry

-- Q5 lines for the items table (one more than the 200 shown, to know there are more)
SELECT TOP (201) l.LineNum, l.ItemCode, l.Dscription, l.Quantity, l.LineTotal, l.WhsCode, w.WhsName
FROM RDR1 l
LEFT JOIN OWHS w ON w.WhsCode = l.WhsCode
WHERE l.DocEntry = @DocEntry
ORDER BY l.LineNum

-- Q6 open orders past their delivery date
SELECT TOP (@Batch) h.DocEntry, h.DocNum, h.DocDate, h.DocDueDate, h.DocTotal, h.DocCur, h.CardCode, h.CardName,
       c.E_Mail AS CustomerEmail, h.SlpCode, s.SlpName, h.BPLId, b.BPLName
FROM ORDR h
LEFT JOIN OCRD c ON c.CardCode = h.CardCode
LEFT JOIN OSLP s ON s.SlpCode = h.SlpCode
LEFT JOIN OBPL b ON b.BPLId = h.BPLId
WHERE h.CANCELED = 'N' AND h.DocStatus = 'O' AND h.DocDueDate < @AsOf AND h.DocDueDate >= @OldestDueDate AND h.DocEntry > @AfterDocEntry
ORDER BY h.DocEntry
```

### 5.2 A/R invoices

```sql
-- Q7
SELECT ISNULL(MAX(h.DocEntry), 0) FROM OINV h

-- Q8 new invoices (header)
SELECT TOP (@Batch) h.DocEntry, h.DocNum, h.DocDate, h.DocDueDate, h.DocStatus, h.CANCELED, h.DocTotal, h.PaidToDate, h.DocCur,
       h.CardCode, h.CardName, c.E_Mail AS CustomerEmail, g.GroupName AS CustomerGroup, t.descript AS Territory,
       h.SlpCode, s.SlpName, h.BPLId, b.BPLName, h.CreateDate, h.CreateTS, h.UpdateDate, h.UpdateTS
FROM OINV h
LEFT JOIN OCRD c ON c.CardCode = h.CardCode
LEFT JOIN OCRG g ON g.GroupCode = c.GroupCode
LEFT JOIN OTER t ON t.territryID = c.Territory
LEFT JOIN OSLP s ON s.SlpCode = h.SlpCode
LEFT JOIN OBPL b ON b.BPLId = h.BPLId
WHERE h.DocEntry > @AfterDocEntry AND h.DocEntry <= @UpToDocEntry
ORDER BY h.DocEntry

-- Q9
SELECT TOP (@Batch) h.DocEntry, h.DocStatus, h.CANCELED, h.DocTotal, h.PaidToDate, h.UpdateDate, h.UpdateTS
FROM OINV h
WHERE h.UpdateDate >= @SinceDate AND h.DocEntry > @AfterDocEntry
ORDER BY h.DocEntry

-- Q10 invoice lines
SELECT TOP (201) l.LineNum, l.ItemCode, l.Dscription, l.Quantity, l.LineTotal, l.WhsCode, w.WhsName
FROM INV1 l
LEFT JOIN OWHS w ON w.WhsCode = l.WhsCode
WHERE l.DocEntry = @DocEntry
ORDER BY l.LineNum

-- Q11 open invoices due in a window (due soon and overdue)
SELECT TOP (@Batch) h.DocEntry, h.DocNum, h.DocDate, h.DocDueDate, h.DocStatus, h.DocTotal, h.PaidToDate, h.DocCur,
       h.CardCode, h.CardName, c.E_Mail AS CustomerEmail, g.GroupName AS CustomerGroup, t.descript AS Territory,
       h.SlpCode, s.SlpName, h.BPLId, b.BPLName
FROM OINV h
LEFT JOIN OCRD c ON c.CardCode = h.CardCode
LEFT JOIN OCRG g ON g.GroupCode = c.GroupCode
LEFT JOIN OTER t ON t.territryID = c.Territory
LEFT JOIN OSLP s ON s.SlpCode = h.SlpCode
LEFT JOIN OBPL b ON b.BPLId = h.BPLId
WHERE h.CANCELED = 'N' AND h.DocStatus = 'O' AND h.DocTotal - h.PaidToDate > 0.005
  AND h.DocDueDate >= @DueFrom AND h.DocDueDate < DATEADD(DAY, 1, @DueTo) AND h.DocEntry > @AfterDocEntry
ORDER BY h.DocEntry

-- Q12 "still outstanding?" just before sending (G1)
SELECT h.DocEntry, h.DocStatus, h.CANCELED, h.DocDueDate, h.DocTotal, h.PaidToDate
FROM OINV h
WHERE h.DocEntry = @DocEntry

-- Q13 installments (only if U6 shows they are used; columns UNVERIFIED)
SELECT i.DocEntry, i.InstlmntID, i.DueDate, i.InsTotal, i.PaidToDate
FROM INV6 i
WHERE i.DocEntry IN @DocEntries
ORDER BY i.DocEntry, i.InstlmntID
```

### 5.3 Payments (join columns UNVERIFIED)

```sql
-- Q14
SELECT ISNULL(MAX(p.DocEntry), 0) FROM ORCT p

-- Q15
SELECT TOP (@Batch) p.DocEntry, p.DocNum, p.DocDate, p.DocType, p.Canceled, p.CardCode, p.DocTotal, p.DocCurr, p.CreateDate
FROM ORCT p
WHERE p.DocEntry > @AfterDocEntry AND p.DocEntry <= @UpToDocEntry
ORDER BY p.DocEntry

-- Q16
SELECT a.DocNum AS PaymentDocEntry, a.DocEntry AS InvoiceDocEntry, a.InvType, a.SumApplied
FROM RCT2 a
WHERE a.DocNum IN @PaymentEntries AND a.InvType = 13

-- Q17
SELECT h.DocEntry, h.DocNum, h.DocDate, h.DocDueDate, h.DocStatus, h.CANCELED, h.DocTotal, h.PaidToDate, h.DocCur,
       h.CardCode, h.CardName, h.SlpCode, h.BPLId
FROM OINV h
WHERE h.DocEntry IN @DocEntries
```

### 5.4 Compatibility and company notes

- `TOP (@Batch)` and the other constructs run on SQL Server 2012 and later. The version of the company server is UNVERIFIED.
- No `NOLOCK`: a dirty read could announce a document that is then rolled back.
- Several branches: filter or condition on `BPLName`. Warehouse is per line, so the header field `WarehouseName` is the single warehouse or "Multiple".
- Salesperson is taken from the header. The client's reports also use a line-level salesperson (VERIFIED in the open-order check script); confirm which should receive.
- Intercompany customers are excluded from some reports (`DeliveryRules`). Ask whether notifications should exclude them (decision D7).
- Document numbers can repeat across series; the reference is always `DocEntry` (`ORDR:123`).

## 6. Detection architecture (PROPOSED)

```
NotificationWorker ─► DetectionRunner (per company, per active rule, under a lease)
                        │ 1. engine on? SAP read connection present?
                        │ 2. read high-water mark, then pages (SAP, read-only, no transaction)
                        │ 3. skip entries already in the ledger
                        │ 4. NotificationEnqueuer.EnqueueAsync (existing)
                        │ 5. record outcome in the ledger (portal)
                        └ 6. advance the position only after the page is recorded
DeliveryProcessor (existing) ─► expiry + "still true" check ─► delivery gate (closed)
```

### 6.1 Polling

| Item | Proposal |
|---|---|
| Interval | 5 minutes for event rules; scheduled rules at their own times |
| Page size | 200 rows; at most 5 pages per rule per cycle |
| Overlap | Re-read the last 100 `DocEntry` values each cycle (late commits) |
| Timeouts | Connect 15 seconds, command 30 seconds |
| Switch | `Notifications:Detector:Enabled`, default **false**, separate from the sender |

### 6.2 State, in `db/014` (portal database only)

| Table | Key | Holds |
|---|---|---|
| `NotificationDetectorState` | company + rule | floor and high-water `DocEntry`, last successful run, lease owner and expiry, last error |
| `NotificationDetectionLedger` | company + rule + document + occurrence (unique) | outcome (queued, not eligible, conditions not met, skipped), queue id, time |
| Changes | | `NotificationScheduleRun` gains a lease; `NotificationQueue` gains `ExpiresAtUtc` |

Phase 5E adds, in `db/015`, `NotificationDocumentState` (company + document type + `DocEntry`: last seen status, open quantity, paid amount). The unused `NotificationEventPosition` table is left alone.

### 6.3 Watermarks

- **Created events:** `DocEntry`, not dates or clocks. Query `DocEntry > max(floor, high - overlap)` up to the high-water mark read at the start of the cycle.
- **Cancellations:** documents changed since `last success date - 1 day` (Q3, Q9) that are now cancelled; the ledger stops repeats. When detection starts, documents already cancelled that day are recorded as skipped. Headers for the message come from Q2/Q8 with a one-document range.
- **Status changes (5E):** the same date window, then compare with the stored state.
- The floor applies to "created" events only: cancelling an older document after the start is still announced.
- **Floor:** the highest `DocEntry` at the moment detection starts or restarts for a rule. Nothing at or below it is ever announced. This gives "no history" without comparing clocks.

### 6.4 Idempotency

Two layers: the ledger (cheap, before any work) and the queue's unique key (final guarantee, already built and tested). Occurrence values:

| Event kind | Occurrence |
|---|---|
| Created | `created` |
| Cancelled | `cancelled` |
| Status change | `status:{old}>{new}` (a repeat of the same transition is announced once; decision D8) |
| Payment applied | `payment:{ORCT.DocEntry}` |
| Reminder | `asof:yyyy-MM-dd` |

Disabling, editing or reactivating a rule resets its floor. Deleting and recreating a rule gives it a new id and a new floor, so old documents are still not announced.

### 6.5 Engine off, restart and downtime

| Situation | Behaviour |
|---|---|
| Engine off when the detector runs | Nothing is queued; the rule's state is cleared, so switching on starts from "now" |
| Portal restart | Continue from the stored position; the ledger absorbs the overlap |
| Worker down, engine on | Catch up, but only if the last success is within the maximum age (proposed 24 hours). Older: reset the floor, record how much was skipped, show it on the screen |
| Engine switched off and on while the process was down | Cannot be seen. The maximum age limits the effect (known limit) |
| Rule recovery policy | Off by default. A rule may ask to catch up further (a later option, not in the first phases) |
| SAP unreachable or permission denied | Position unchanged; error recorded; try next cycle; after repeated failures set the rule's `LastError` |

### 6.6 Overlap, several instances, transactions

- One lease per company and rule, taken by a single `UPDATE ... WHERE lease expired`. A second instance (IIS recycle overlap) skips the rule.
- A long cycle cannot overlap itself: the next cycle finds the lease held.
- SAP and the portal are separate databases: **no distributed transaction**. Order: read SAP, enqueue, record ledger, then advance. A crash anywhere repeats work that the ledger and unique key absorb.
- One failing document is recorded as failed in the ledger and does not block the others.

### 6.7 Time zones and companies

- Business date for reminders: the rule schedule's time zone (default India Standard Time, as the portal's `BusinessToday`). SAP date columns are treated as local business dates (UNVERIFIED that the SAP server is in the same zone).
- All state, keys and connections are per company code. The unique key includes the company. One company's failure does not stop another.

## 7. Scheduled events

**Document-created events** ask "what is new". **Scheduled events** ask "what is true today", every time.

- The existing conditions already express offsets: `DaysOverdue In 1, 7, 30`, or `DueDate DaysBefore 5`. No rule-builder change is needed for that.
- The detector selects open invoices in a due-date window (Q11) wide enough for the rule (proposed: 400 days back, 60 ahead), then applies the conditions.
- `DaysOverdue GreaterThan 0` on a daily schedule means a reminder **every day**. That is legitimate but must be explicit in the screen text.
- One reminder per invoice, rule and business date, whatever the schedule frequency (G5).
- **Missed runs:** only the latest missed occurrence runs (the plan's existing decision). Because offsets match exact days, a missed day loses that reminder unless the run is given the missed date (G4). Proposed: catch up the latest missed business date only, within the maximum age.
- **Volume:** one email per invoice could mean a salesperson receiving dozens, and a large run would use the 100-per-hour limit for hours. Recommended: **one digest per salesperson per run** for reminders (decision D3). The catalog's items table can list the invoices.
- Sales order delayed: Q6 by delivery date, per document, same keys.
- Periodic summaries reuse the schedule path with an empty document reference. They are not part of the first phases.

## 8. Event catalog (PROPOSED)

Existing ids are kept. "New" marks an entry to add. An entry becomes `Implemented` only when its detector passes its tests.

| Event key | Description | Document | Trigger | Detection | Conditions on | Limitations | Phase |
|---|---|---|---|---|---|---|---|
| `sales.order.created` | Order added | SalesOrder | Event | Q1, Q2 | document, customer, salesperson fields | Drafts awaiting approval are not seen until added (U8) | 5B |
| `sales.order.cancelled` | Order cancelled | SalesOrder | Event | Q3 + ledger | same | U2, U3 | 5B |
| `sales.invoice.created` | A/R invoice added | Invoice | Event | Q7, Q8 | + paid, outstanding | Skip cancellation documents (U2) | 5C |
| `sales.invoice.cancelled` | Invoice cancelled | Invoice | Event | Q9 + ledger | same | U2 | 5C |
| `payment.applied` | Payment applied to an invoice | Invoice | Event | Q14–Q17 | invoice fields + payment amount | Only incoming payments: not credit memos or reconciliations. U-join | 5C |
| `payment.partial` | Applied and balance remains | Invoice | Event | as above | same | Balance read at detection time | 5C |
| `payment.invoice.paid` (new) | Applied and balance is zero | Invoice | Event | as above | same | Same; settlement without payment is missed until 5E | 5C |
| `payment.invoice.due` | Due in n days | Invoice | Scheduled | Q11 | `DaysBefore`, dates, amounts | U5, U6 | 5D |
| `payment.invoice.duetoday` | Due today | Invoice | Scheduled | Q11 | same | same | 5D |
| `payment.invoice.overdue` | Overdue | Invoice | Scheduled | Q11 | `DaysOverdue` | same | 5D |
| `sales.order.overdue` (new) | Open past delivery date | SalesOrder | Scheduled | Q6 | days past delivery | Header date, not line dates | 5D |
| `sales.order.statuschanged` (new) | Open/closed changed | SalesOrder | Event | Q3 + state | old and new status | Intermediate changes between polls are lost | 5E |
| `sales.order.deliverystatuschanged` (new) | Not / partly / fully delivered | SalesOrder | Event | Q3, Q4 + state | delivery state | Needs U3; closing lines manually looks like delivery | 5E |

Not proposed: `sales.order.updated` and `sales.invoice.updated` ("something changed" is noisy and unclear), `payment.received` and `payment.incoming.created` (duplicate each other; choose one later).

**Fields.** Existing document, customer and sales fields, plus new `Currency`, `PaymentAmount`, `PreviousStatus`, `DeliveryStatus`, `DaysUntilDue`. `SalespersonEmail` comes from the portal mapping.

**Recipients.** `AssignedSalesperson`, `SalespersonManager`, `Salesperson`, `PortalAdministrator`, `UsersWithRole`, `SelectedUser`, `SelectedAddress`; `Customer` only behind the existing switch. `DocumentOwner`/`DocumentCreator` are left out (G13).

**Other document types** (quotation `OQUT`, delivery `ODLN`, purchase order `OPOR`, goods receipt `OPDN`, purchase invoice `OPCH`) already have catalog entries and fit the same "created" detector. They are not recommended for increment 5; the tables are read by the portal today (VERIFIED), and each would need its own grants.

## 9. Security

| Topic | Today (VERIFIED) | Proposed |
|---|---|---|
| Credentials | Application SAP login; encrypted in the portal database or from secrets/environment | Separate `Notifications:SapReadConnectionStrings:{Code}` from secrets or environment; never in `appsettings.json`, logs or API responses; no fallback |
| Least privilege | Login rights unknown | Column-level `SELECT` only ([DBA document](INCREMENT-5-DBA-READONLY-ACCESS.md)) |
| Application guard | Exact-statement allow-list | Keep, extend per detector, test each statement |
| Injection | Parameters only in these paths | Parameters only; no table or column name from configuration or rules |
| Pooling | Default per connection string | Own pool; `Application Name=SAPB1Portal-Notify`; small `Max Pool Size` (e.g. 5) |
| Encryption in transit | Client library default; `SqlExtraOptions` can override | Require `Encrypt=True`; trust the server certificate only if the DBA says so |
| Timeouts | Library defaults | Connect 15 s, command 30 s, cancellation on shutdown |
| Errors and logs | Only the error type is logged for background SAP failures | Keep: no server names, connection strings, SQL text or customer data |
| Fail closed | SAP error or empty salesperson list blocks queueing and sending | Same for permission errors, partial pages and missing connection setting |
| Rotation | Manual | Second password window: DBA changes, update the setting, restart; failures show on the queue screen |
| Several companies | Allow-listed company codes | One connection string and one database user per company database |

**Why the application check is not enough.** The allow-list protects only code that goes through it. It does not limit the login: any other code path, a future mistake, a stolen connection string or someone using the same credentials in another tool can do whatever the account may do. Only SQL Server permissions bind every client.

## 10. Phases

Each phase ends buildable, tested with mock data, and reviewable. None enables delivery or touches production. Phases 5B to 5E depend on 5A.

### 5A Infrastructure and prerequisites
- **Scope:** `db/014`; detection runner, leases, ledger, floor; engine-off reset; maximum catch-up age; message expiry; as-of date; run limit; directory cache; separate read connection with no fallback; allow-list extension; G14. No event becomes available.
- **Files:** new `Services/Notifications/Detection/*`, `db/014` and rollback; `NotificationEnqueuer`, `StoredContext`, `DeliveryProcessor`, `NotificationWorker`, `QueueStore`, `BackgroundSapDirectory`, `Data/ReadOnlySql`, `Program.cs`.
- **Migration:** `014` (additive).
- **Risks:** changing delivery code that is tested today.
- **Tests:** T-A group.
- **Accept when:** with a fake detector nothing is duplicated or lost across restarts and two instances; engine off queues nothing; all earlier tests pass.

### 5B Sales order created and cancelled
- **Scope:** Q1–Q5; catalog entries; items table.
- **Files:** `Detection/SalesOrderDetector`, `EventCatalog`, allow-list. No further migration.
- **Risks:** U1, U2, U3, U8.
- **Tests:** T-B.
- **Accept when:** a mock order is queued once; a cancelled one once; nothing before the floor.

### 5C Invoices and payments
- **Scope:** Q7–Q10, Q14–Q17; created, cancelled, applied, partial, paid.
- **Files:** `Detection/InvoiceDetector`, `Detection/PaymentDetector`, `EventCatalog`.
- **Risks:** RCT2 columns (confirm first); currency (U7).
- **Tests:** T-C.
- **Accept when:** the RCT2 join is confirmed, and amounts match the mock expectations including partial and foreign cases.

### 5D Scheduled reminders
- **Scope:** scheduler (claim occurrences, advance `NextRunAtUtc`), Q6, Q11–Q13, "still true" check, digest if chosen.
- **Files:** `Detection/Scheduler`, `Detection/ReceivableDetector`, `DeliveryProcessor`, `NotificationStore`, templates.
- **Risks:** volume; installments (U6).
- **Tests:** T-D.
- **Accept when:** each reminder day fires once, a paid invoice cancels the message, missed runs behave as designed.

### 5E Status and delivery changes
- **Scope:** baseline snapshot of open documents, then transitions.
- **Files:** `Detection/StateDetector`, `EventCatalog`.
- **Migration:** `015` (document state).
- **Risks:** large first snapshot; U3.
- **Tests:** T-E.
- **Accept when:** the baseline announces nothing and each later transition once.

### 5F Controlled integration
- **Scope:** full mock end-to-end; **then, only with separate approval**, a live read-only trial with delivery closed, using the DBA account.
- **Accept when:** counts match SAP for a chosen day and no write permission exists for the account.

Rule-builder screens remain increment 6. Without them, rules for the trial are created through the API.

## 11. Decisions needed

| # | Question | Recommendation |
|---|---|---|
| D1 | Which events first? | 5A, 5B, invoice created, then due/overdue |
| D2 | Dedicated read-only account before any live trial? | Yes, required |
| D3 | Reminders: one email per invoice, or one digest per salesperson per run? | Digest |
| D4 | Maximum catch-up after downtime | 24 hours |
| D5 | Expiry of unsent messages | 24 hours (events), same day (reminders) |
| D6 | Reminder offsets | Per rule; suggested 5 days before, then 1, 7, 15, 30 after |
| D7 | Exclude intercompany customers? | Yes for customer-facing reminders |
| D8 | Announce a repeated status transition again? | No |
| D9 | Bring a minimal rule screen forward from increment 6? | Yes, before users are asked to test |
| D10 | Check the possible payment-screen defect separately? | Yes, soon |

## 12. Risks

| Risk | Handling |
|---|---|
| A wrong SAP assumption produces wrong mail | Confirm section 4.2 in a test company before the matching phase; delivery stays closed |
| Backlog released when delivery opens | Expiry (G3); review the queue before opening |
| Load on SAP | Primary-key range reads, pages, 5-minute interval; indexes on `UpdateDate` and `DocDueDate` are UNVERIFIED and must not be added without the SAP partner |
| Adding a database user to an SAP company database | REQUIRES DBA APPROVAL; ask the SAP partner about support policy; company copies or upgrades may drop it |
| Customer mail errors | Customer switch stays off; internal recipients first |

## 13. Outside sources used

- [SAP KBA 3170647: DocTime and CreateTS](https://userapps.support.sap.com/sap/support/knowledge/en/3170647)
- [SAP Community: joining ORCT, RCT2 and OINV](https://community.sap.com/t5/enterprise-resource-planning-q-a/connection-between-ocrt-and-oinv-sap-b1/qaa-p/13934653) (posts disagree about the payment key)
- [SAP SDK: payment invoices object](https://help.sap.com/doc/089315d8d0f8475a9fc84fb919b501a3/10.0/en-US/SDKHelp/SAPbobsCOM~Payments_Invoices.html)
- [SAP SDK: document installments](https://help.sap.com/doc/089315d8d0f8475a9fc84fb919b501a3/10.0/en-US/SDKHelp/SAPbobsCOM~Document_Installments.html)

These were read as search summaries, not as full pages.

## 14. Phase 5A as built

All in `Services/Notifications/` unless stated. Tested with a fake detector, fake delivery check, mock SAP directory and fake mail server.

| Part | Implementation |
|---|---|
| Event registry | `Detection/EventRegistry`: `IEventDetector`, `IDeliveryRevalidator`, `EventRegistration` (event, document type, category, strategy, required data, revalidation, companies). Conditions come from the catalog's fields. Code only; no configuration table. Duplicates are refused |
| Runner | `Detection/DetectionRunner`, one company and rule at a time, only the `Position` strategy |
| Loop | `Detection/NotificationDetectionWorker`, off by default |
| State | `Detection/DetectionStore`; tables `NotificationDetectorState` (company, rule, detector) and `NotificationDetectionLedger` |
| Status | `GET api/admin/notifications/detection` (`Notification.QueueView`) and the Detection tab, both read only |

### Engine switch
The switch is part of the single `INSERT` into the queue. `NotificationSetting.EngineActivatedAtUtc` marks each "on" period, and a database check requires it to be set exactly while the engine is on. This replaces the analysis's reliance on noticing the switch: off-and-on while the portal was stopped is now detected. Messages and positions carry the period.

### Positions and recovery
- First run, rule edited or reactivated, new engine period, source numbers lower than the stored position (a restore), or no success within the catch-up window: the position restarts at the present and nothing is announced.
- Events between activation and the first run (up to one interval) are therefore not announced.
- Otherwise read `(max(floor, high - overlap), current]` in pages, asking for one item more than a page. Several items may share a position, but fewer than a page; their position is never split. For each item: skip if in the ledger; renew the lease; enqueue; confirm the engine period is unchanged; write the ledger. The position advances after each page.
- No transaction spans the source and the portal. A stop between steps repeats work that the ledger and the queue's unique key absorb.
- A source or directory failure moves nothing and backs off (doubling, at most an hour). A problem with one document is recorded as `Failed` and the others continue; it is not retried.
- More than the run limit halts the rule until it is activated again or the engine is switched.

### Leases
One row per company, rule and detector, taken by a single `UPDATE`; 120 seconds, renewed per item; every position change requires an unexpired lease owned by the caller, and positions move backwards only by such a restart. The lease is also renewed around every page read. Detector calls are limited to 60 seconds.

### Expiry and delivery checks
Cancel reasons: `Expired`, `EngineRestarted`, `Revalidation`, `Check`, `Manual`. Claim and the send reservation both require the message to be unexpired and from the current engine period. Retry and resend require the same.

### Gaps from section 3

| Gap | State after 5A |
|---|---|
| G1 | Framework built; real checks arrive with their detectors |
| G2, G3, G4, G6, G7, G8, G9 | Closed |
| G10 | List parameters of any name are recognised; each detector still adds its statements |
| G11 | Detector state, ledger and leases built. Schedule-run claiming belongs to 5D |
| G14 | Bounded by expiry; no separate failure count |
| G5, G12, G13 | Open (5B to 5D) |

### Not built in 5A
Any SAP detector or SAP delivery check; scheduled-rule execution; grouped reminders; per-rule expiry or recovery policy; a rule screen; automatic halt notification.

