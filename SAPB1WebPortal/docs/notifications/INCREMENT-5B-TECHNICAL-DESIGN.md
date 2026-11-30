# Phase 5B: sales order created and cancelled

For: the project owner and developers. Written 29 November 2026 against commit `bf8aef6`. This records what was built.

Companion documents: [queries and SAP schema notes](INCREMENT-5B-SALES-ORDER-QUERIES.md), [test plan](INCREMENT-5B-TEST-PLAN.md), [DBA read-only access](INCREMENT-5-DBA-READONLY-ACCESS.md).

## 1. Status

| | |
|---|---|
| Detector, delivery check, SQL reader, rules screen | Built |
| Tested with | Simulated orders, and the real SQL statements against made-up temporary tables |
| Connected to SAP | **No.** The application does not register the detector |
| Tested against SAP | **No** |
| Email | Delivery stays closed (`ClosedDeliveryGate`) |
| Database migration | **None needed**. 011 to 014 are unchanged |

## 2. How it is switched off

The application registers no detector, delivery check or sales order reader. In the running application the two events stay *Pending integration*: rules can be saved as drafts and cannot be activated.

Connecting it is one line in `Program.cs`, in a later approved release:

```csharp
builder.Services.AddSalesOrderDetection(SalesOrderRegistration.ReadOnlySqlSource);
```

That one call registers the detector and delivery check and makes the two events activatable. Even then nothing is read until all of these are also true: `Notifications:Detector:Enabled=true`, the engine switched on by SQL, an active rule, and `Notifications:SapReadConnectionStrings:{Code}` set to a separate read-only login.

## 3. Event identifiers

The catalog already had these events, and rules and templates are keyed on them, so they are used rather than duplicated.

| Requested name | Identifier | Reference | Occurrence |
|---|---|---|---|
| SalesOrder.Created | `sales.order.created` | `ORDR:{DocEntry}` | `created` |
| SalesOrder.Cancelled | `sales.order.cancelled` | `ORDR:{DocEntry}` | `cancelled` |

## 4. Parts

| Part | Where (`Services/Notifications/`) |
|---|---|
| Reader contract and SQL reader | `Detection/SalesOrders/SalesOrderSource.cs` |
| Detector and delivery check | `Detection/SalesOrders/SalesOrderDetector.cs` |
| Registration | `Detection/SalesOrders/SalesOrderRegistration.cs` |
| Reading changed documents | `Detection/DetectionRunner.cs`, `IChangeEventDetector` in `EventRegistry.cs` |
| Availability | `ConnectedEvents` and `DefaultNotificationCatalog` in `NotificationService.cs` |
| Starting texts | `DefaultTemplates.cs` |
| Simulated orders | `MockSalesOrderSource`, in the test project only, so made-up orders can never reach a real queue |

## 5. Created

Read forward by `DocEntry`, as built in 5A. Cancelled orders are not read. The last 100 numbers are read again each time for late commits. The first run, a changed or re-activated rule, a new engine period, numbers going backwards, or no success for more than 24 hours restart from the present.

An order created and cancelled between two checks gets no "created" message, only the cancellation.

## 6. Cancelled

A cancellation can happen to any old order, so numbers cannot find it. A second reading method, `Changed`, was added:

- The stored position is a **date**, not a document number.
- Each run reads every cancelled order whose `UpdateDate` is on or after the day before the position, in pages by `DocEntry`.
- The ledger decides what is new. These ledger rows are never cleaned up.
- **Starting or restarting records every order that is already cancelled, whatever its date** (outcome `Baseline`), and announces none of it. So an old cancellation that SAP later touches is not announced, whatever SAP does with update dates. This reads only `DocEntry` (500 per page, at most 200,000; more is an error). The position is set only after all of it was recorded.
- The date moves only after everything was read. More than 25 pages (5,000 cancelled orders changed since the day before) is an error, never a partial success.

The day-before margin allows for the SAP server's clock or time zone differing from India Standard Time.

## 7. Fingerprint

SHA-256 over company code, rule id, event id, reference (`ORDR:{DocEntry}`) and occurrence, each part prefixed by its length (`IdempotencyKey.ForEvent`, unchanged). It holds no names or amounts, so editing an order does not repeat a message. Two layers use it: the detection ledger (unique per company and rule) and the queue's unique key. Two rules for one event are two messages, by design.

`DocEntry` is used because document numbers can repeat across series.

## 8. Leases, limits and failure

Unchanged from 5A for both reading methods: one lease per company, rule and detector, renewed around every page and item; position changes only by the lease owner; 60 seconds per source call (30 seconds per SQL command); at most 200 messages per rule per run, then the rule halts. A source or directory failure moves nothing and backs off. Only the kind of error is recorded.

Rules run one after another. A source that hangs costs each rule up to 60 seconds.

**New:** if the application starts with `Notifications:Detector:Enabled` set to `false`, stored positions are forgotten, so switching it on again starts from the present. Set it to `false`; removing the setting does not do this.

## 9. Before sending

The delivery check reads the order again:

| Message | Cancelled instead of sent when |
|---|---|
| Created | The order is now cancelled |
| Cancelled | The order is not cancelled |
| Both | The order no longer exists, or that `DocEntry` now has another document number or customer |

Other changes after detection are not re-read: the message keeps the status, total and salesperson it was written with, and goes to the recipients of that salesperson.

If the check cannot be made, the message is held until it expires (24 hours).

## 10. Rules, recipients and texts

- **Fields for conditions:** document number, SAP document entry, document date, due date, delivery date, total amount, currency, status, cancelled (Yes or No), event type, company code, branch, customer code, name, reference number, group, territory, salesperson code and name. Warehouse and salesperson email were removed from these two events because nothing supplies them.
- **Due date and delivery date** are the same SAP column (`DocDueDate`), which SAP labels "Delivery Date" on a sales order.
- **Recipients:** assigned salesperson, manager, a named salesperson, portal administrators, roles, users, a typed address, and the customer behind the existing switch. Document owner and creator are not offered: no SAP data is read for them.
- **Safeguards:** the existing resolver, unchanged. No salesperson, no mapping, an inactive or unknown salesperson: nothing is queued, and the reason is logged. It is not retried.
- **Texts:** a standard text per event is offered through `GET events/{id}` and saved only when someone saves it. It goes through the existing validation and sanitising.

## 11. Screens

*Since replaced: the Sales Order Rules tab is now the general **Rules** tab. See [ENGINE-STATUS-AND-DEMO.md](ENGINE-STATUS-AND-DEMO.md).*

- **Sales Order Rules** (new tab, needs `Notification.View`): list, create (`Create`), activate and disable (`Activate`), delete (`Delete`). Conditions are limited to a smallest total and one currency; recipients to salesperson, manager and administrators; no typed addresses, scripts or SQL. **It cannot edit a rule.** Rules with other settings, made through the API, are listed.
- **Detection** (existing tab, read only): company, whether the sales order detector is registered, and per rule the counts of queued, not queued and failed, with the last result.

## 12. Changes to earlier behaviour

| Change | Why |
|---|---|
| Rule and template screens can now send the version as text; `versionTag` added to the rule response | **Defect found:** the numeric `version` is too large for a JavaScript number, so a browser could not activate, disable or delete a rule. The numeric field is unchanged |
| Detector start-up with `Enabled=false` forgets positions | Section 8 |
| A run writes one "Checked" log line per rule that dealt with anything | Audit |
| A view-only login now sees the Sales Order Rules tab | It previously saw no tab |
| A 5A test that asserted "no detector class exists" now asserts that the application registers none | A detector class now exists on purpose |
| Pages that only re-read the overlap no longer count towards a run's 25-page limit | **Defect found in 5A code:** with a small page size, detection stopped advancing for ever while reporting success |
| Starting change detection records everything already cancelled | **Defect found:** old cancellations touched later were announced |
| The ledger lookup sends the fingerprint as the column's own type | Lets SQL Server use the index as the ledger grows |

## 13. Known limits

### A message that should have been sent is not (false negatives)

1. Events between activating a rule and its first check (up to 5 minutes).
2. An order that commits more than 100 numbers behind the newest (`Overlap`).
3. After restoring or refreshing the company, a new or newly cancelled order that reuses an already-handled `DocEntry` is treated as handled. A restore is noticed only for "created", and only when the highest number goes down.
4. An order that could not be queued (no mapping, template switched off, too many recipients) is recorded and not retried.
5. A rule over 200 messages in one run halts; what it had not announced is dropped when it is activated again. A genuine bulk import does this too.
6. A gap of more than 24 hours: what happened in it is not announced.
7. "Created" means added to `ORDR`. Orders waiting for approval are drafts (U8). An order created and cancelled between two checks gets only the cancellation.
8. A cancellation that does not set `UpdateDate` (U3), or an update date more than a day behind India Standard Time, is not found.
9. More than 5,000 cancelled orders changed within the window (for example a bulk data fix): the check fails visibly, and after 24 hours restarts without announcing them.

### A message that may be unwanted or out of date (false positives)

10. If an older copy of the company is replaced with newer data, real cancellations in it that were never handled are announced.
11. A restored order that reuses the same internal number, document number and customer cannot be told apart before sending.
12. Two rules for one event send two messages.

### Other

13. The salesperson is the one on the header, not on the lines.
14. The customer address is the single current address on the customer; a field holding several is refused.
15. The total is SAP's `DocTotal`, shown as "SAP document total" beside the document currency (U7).
16. A currency condition must match SAP's own currency code; a wrong code matches nothing, silently.
17. Measured against the development SQL Server, with a simulated source: about 39 ms per order that matches no rule, 98 ms per queued order. SAP read time is not included.
18. Activating a rule does not re-check conditions saved under an older field list; a condition on a missing field never matches. No such rules exist while migrations are unapplied.

## 14. Before a live trial

1. Confirm in a SAP test company: U1 (`DocEntry` only increases), U2 (`CANCELED` values), U3 (cancelling updates `UpdateDate`), U7 (`DocTotal` currency), U8 (drafts).
2. The DBA creates the read-only login and checks its effective rights.
3. Run migrations 011 to 014 on a copy of the portal database.
4. Count the cancelled orders (the first start reads all of them) and compare the six queries' results with SAP for a chosen day, with sending closed.
5. Approve the one-line registration and the server settings.
