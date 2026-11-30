# Notification engine: current state and demonstration

For: the project owner, developers and whoever gives the demonstration. Written 29 November 2026.

**In one line:** the engine runs end to end on made-up data. It has never read SAP or sent a real email, and the application as it would be deployed has no event switched on.

## 1. State

| Part | State |
|---|---|
| Increments 1 to 4, phases 5A and 5B | Committed |
| 5C: A/R invoice created and cancelled, payment received, partial payment | Built on mock data. |
| 5D: invoice due, due today, overdue reminders | Built on mock data. |
| 5E: delivery created and cancelled | Built on mock data. Other status events not built |
| 5F: end-to-end validation | 19 scenarios, run as a test and from the demo |
| Increment 6: rule builder, dashboard | Built. |
| SQL readers for SAP | Sales orders only (5B, not connected). **None for invoices, payments or deliveries** |
| SAP connection | None. Never tested against SAP |
| Email | Production delivery closed (`ClosedDeliveryGate`) |
| Database | Migrations 010 to 014 not applied to the live portal database. No new migration since 5A |
| Deployment | None |

The application registers no detector. The registration methods (`AddSalesOrderDetection`, `AddInvoiceDetection`, `AddDeliveryDetection`, `AddPaymentDetection`, `AddInvoiceReminders`) are called only by tests and the demo.

## 2. Events added

| Event | Identifier | Reference | Checked before sending |
|---|---|---|---|
| Invoice created, cancelled | `sales.invoice.created`, `.cancelled` | `OINV:{DocEntry}` | Same number and customer; cancelled state |
| Delivery created, cancelled | `sales.delivery.created`, `.cancelled` | `ODLN:{DocEntry}` | Same |
| Payment received, partial | `payment.received`, `payment.partial` | `ORCT:{DocEntry}` | Payment exists and is not cancelled |
| Invoice due, due today, overdue | `payment.invoice.due`, `.duetoday`, `.overdue` | `REMINDER:{salesperson}:{hash}` | Every listed invoice still open |

Invoices and deliveries are detected as sales orders are (see [phase 5B design](INCREMENT-5B-TECHNICAL-DESIGN.md)): new ones by `DocEntry`, cancelled ones by update date, everything already cancelled recorded at the start.

A payment is one message listing its invoices. It has a salesperson only when all those invoices share one; otherwise a salesperson recipient receives nothing and the reason is logged.

## 3. Reminders

- **When:** a daily schedule per rule (India time). A missed time is made up within 24 hours, once. Nothing runs for a time before the rule or engine was switched on.
- **Which invoices:** open, not cancelled, with money owing. *Due* means within the next 7 days; *due today*; *overdue* means due before today.
- **Conditions** are applied to each invoice before grouping.
- **One message per salesperson** (at most 200 invoices; the rest follow next time), with customer, invoice, dates, currency, amount, outstanding, status, and a total **per currency**.
- **Repeat:** the same rule does not list an invoice again for 1 to 7 days (stored in the schedule's interval column). A cancelled or failed message does not count.
- **Expiry:** end of the business day.
- **Paid before sending:** the whole summary is cancelled; the others go in the next run.
- **Failure:** nothing is marked as reminded, and the run is tried again.

## 4. Rules screen and dashboard

- **Rules:** list with filter and search; create (offering only connected events, or all of them as drafts while none is connected) with name, description, event, any supported condition (all or any), recipients (salesperson, manager, administrators, customer), message text with preview, and schedule for reminders; check conditions; activate, disable, delete. **No editing on screen** (the API can).
- **Activation** now re-checks conditions, recipients and text against the event, and refuses a rule identical to an active one.
- **Dashboard:** counts by outcome, detection health, warnings, totals by rule, recent activity with filter, search and pages. It shows no addresses or content.
- **Company** is the one signed into.

## 5. Running the demonstration

From the `SAPB1WebPortal` folder, in PowerShell:

```powershell
powershell -ExecutionPolicy Bypass -File .\Start-Demo.ps1
```

It builds (about a minute; the first run also copies the web dependencies, which takes several minutes) and opens `http://127.0.0.1:5099/demo`. No password: the demo page signs you in. `-NoBuild` restarts quickly. Ctrl+C stops it and removes all demo data. **Restart before presenting**, so the numbers start clean.

- Needs a SQL Server. It uses only temporary tables in `tempdb`, taking the server from user secrets (`PortalDb:ConnectionString`) unless `DEMO_SQL` is set. On this machine that is the same server instance that holds the live databases; no database or table in them is touched.
- Listens on this machine only. Anyone signed into this machine could open it; it holds only made-up data.
- Mail goes to a pretend server inside the program. The delivery gate accepts that one port only. Test sending and mail settings are not available.

## 6. Demonstration script (about 8 minutes)

Do this on a freshly started demo. "Run" means the button beside the scenario on the demo page; after each, read the ticked lines on the right.

| Time | Do | Say |
|---|---|---|
| 0:00 | Demo page. Point at the orange banner | Everything here is made up. No SAP, no real email |
| 0:30 | Run **1 Sales order created**. Click the new message in the mailbox | A new order is detected, matched to a rule and sent to the salesperson and manager. The small order did not qualify |
| 1:30 | **Open portal: Demo Company A** → Dashboard | Counts, detection health, recent activity |
| 2:15 | **Rules** tab → **New rule**: event *Sales Order Created*, name "Large orders", add condition *Total amount is at least 100000*, **Check conditions**, show recipients and preview, **Save as draft**, **Activate** | A business user builds a rule without code. Only supported fields are offered |
| 3:45 | Banner link **demo controls**. Run **10 Duplicate protection**, then **2 Sales order cancelled** | Edits and re-checks never send twice |
| 4:30 | Run **3 Invoice created** | The same engine handles invoices |
| 5:00 | Run **8 Overdue summary**. Open the "Overdue invoices" message for Asha | One summary per salesperson; rupees and dollars totalled separately; paid and cancelled invoices left out |
| 6:00 | Run **14 Detection failure and recovery** | If SAP cannot be read, nothing is lost |
| 6:30 | Run **17 Check before sending**, then **12 Inactive salesperson** | A message that is no longer true is not sent; inactive staff never receive anything |
| 7:15 | Portal → **Detection**, then **History** | What is being watched, and what happened to every message |
| 7:45 | Close | What is needed to go live: section 8 |

The scenario numbers are as listed on the demo page. **Run all** shows all 19 in about half a minute.

If asked: do not demonstrate editing a rule, SAP connectivity or real sending; they do not exist.

## 7. Known limits

1. No SAP behaviour is verified. Assumed: `DocEntry` only increases; a cancelled invoice or delivery shows `CANCELED = 'Y'` and SAP's cancellation document `'C'`; cancelling changes the update date; the outstanding amount is `DocTotal - PaidToDate`.
2. The payment-to-invoice join (`RCT2`) is **not confirmed**: existing portal queries disagree with each other ([technical design](INCREMENT-5-TECHNICAL-DESIGN.md), section 3). Payment events use a model of the relationship, not SAP's.
3. No sales order "status changed", approval, quotation, inventory, purchasing or management events.
4. Rules cannot be edited on screen. Recipients needing a typed value (named user, role, address) are not offered there.
5. A recipient-level condition on a reminder rule is judged against the summary, not each invoice, so it normally excludes that recipient. The screen does not offer recipient conditions.
6. A reminder run reads at most 5,000 open invoices; more is reported as an error.
7. Invoices without a salesperson form their own group, which reaches only recipients that do not depend on one.
8. The limits in the [phase 5B design](INCREMENT-5B-TECHNICAL-DESIGN.md), section 13, apply to invoices and deliveries too.
9. An uncommitted local edit to `frontend/sap-b1-web/src/native/platform.ts` removes `isNative`, so the web app does not build from the working copy. The demo script builds with the committed file.

## 8. Before anything goes live

**SAP**
1. Confirm in a SAP test company the assumptions in section 7, items 1 and 2.
2. Write and review SQL readers for invoices, payments and deliveries, add them to the read-only statement list, and extend the [DBA script](INCREMENT-5-DBA-READONLY-ACCESS.md).
3. The DBA creates the read-only login and checks its effective rights.
4. Run the readers against real data with sending closed, and compare with SAP reports.

**Email (SMTP)**
1. A company sending mailbox and its server settings, entered under Email Configuration.
2. SPF and DKIM for the sending domain.
3. A reviewed delivery gate to replace `ClosedDeliveryGate`, and an agreed hourly limit.
4. Salesperson and manager addresses mapped; customer sending left off unless decided.

**Database and release**
1. Back up, then run migrations 010 to 014 on a copy of the portal database first.
2. Register the detectors in `Program.cs`, set `Notifications:Detector:Enabled`, and switch the engine on by SQL.
3. Release by the normal process. The `SAPB1.DemoHost` project and the tests are never deployed.

## 9. Test results

Run 29 November 2026 on the working tree, before it was committed.

| Check | Result |
|---|---|
| All backend tests | 436 passed, 0 failed, 4 skipped (opt-in live-data tests), 440 in total |
| Of which new | 15: 14 in `RemindersAndEventsTests`, 1 in `IntegrationValidationTests` (all 19 scenarios, twice) |
| Browser check of the running demo (headless Chrome, desktop and phone width) | 44 passed, 0 failed |
| Web type check, with the committed `platform.ts` | Passed |
| Web build for the demo (vite) | Passed |
| Demo script's scenario order on a fresh start | 8 of 8 passed |

Not tested: anything against SAP or a real mail server, load with large volumes of invoices or reminders, and the migrations on a copy of the live portal database.
