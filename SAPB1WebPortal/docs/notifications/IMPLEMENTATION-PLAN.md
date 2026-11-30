# Email notification rules and automation: implementation plan

Prepared 28 November 2026. For: the project owner and developers. Extends the existing portal; no second application, no second SMTP configuration.

## 1. What exists today (from the code and a read-only check of SAP)

| Area | Today | Used how |
|---|---|---|
| Frontend | React + Vite + Tailwind, routes in `App.tsx`, menu and permission modules from `layouts/navigation.ts` | New pages under Administration → Email Notifications |
| API | ASP.NET Core 8, Dapper, controllers + services, hosted in IIS in-process | New `Services/Notifications`, `Controllers/Admin` |
| Portal database | `SAPB1PortalAdmin`; scripts in `db/` run by hand in SSMS; the application login cannot create tables | `db/011_Notifications.sql` |
| SAP data | `ICompanyConnectionFactory`, company taken from the signed-in user's token; salesperson scoping rewrites queries | Background jobs have **no user**, so they need an explicit, read-only, per-company connection |
| Permissions | `Module.Action` keys, `[RequirePermission]`; only trusted roles may hold administration modules | New module `Notification` |
| Email | `EmailConfiguration` (encrypted password), `ISmtpSender` (MailKit, plain text only), salesperson mapping, customer emails blocked by a database constraint | Reused; sender gains HTML, CC and BCC |
| Audit and logs | Serilog files, `dbo.AuditLog`, server-configuration audit | Notification log and audit tables |
| Tests | xUnit in `SAPB1.Api.Tests`, fake SMTP server, SQL on temporary tables in `tempdb` | Same |
| Deployment | `Release-*` package with backup, `Deploy.ps1`, `Verify.ps1`, rollback | Same process, new release |

### What the SAP data allows (counts only)

| Finding | Consequence |
|---|---|
| **No employee is linked to a salesperson, and no manager or employee email is set** | "Salesperson manager", "department manager" and "assigned employee" cannot come from SAP. A portal-managed manager mapping is needed |
| Approval procedures are in regular use | Approval events are worth building (`OWDD`/`WDD1`) |
| Sales, payment and purchase documents are in regular use and carry create and change times | Events can be detected by reading SAP periodically |
| Only a few items have a minimum stock | Stock events apply only to those items |
| **No customer has a credit limit** | Credit-limit events are unsupported until limits are maintained |

## 2. Design decisions

1. **Event detection by reading, not by hooking SAP.** A server job reads documents changed since the last position (date, time and key). No SAP triggers, stored procedures or writes. Delay equals the polling interval (proposed 5 minutes). The first run records the current position and sends nothing for history.
2. **Event catalog in code.** Each event lists its fields, allowed recipients, template variables and status: *Implemented*, *Pending integration* or *Unsupported*. A rule can be activated only for an *Implemented* event. A new event is a new catalog entry and detector; the engine does not change.
3. **Conditions are data, never code.** A small tree of AND/OR groups over catalogued fields with typed operators, validated by the server. No SQL, scripts or expressions.
4. **Templates are substitution only.** `{{Name}}` from the event's variable list; values are HTML-encoded; the result is sanitised with a maintained library.
5. **One queue, one email per event.** The email carries its To, Cc and Bcc together. A unique key per rule + event + document + occurrence (plus salesperson for summaries) makes a second copy impossible at database level. The recipients are not part of the key, so a changed mapping cannot cause a second email; a fingerprint of the recipient set is stored and a difference is logged. Finished rows are the history.
6. **Scheduler inside the API, safe to restart.** Schedules are stored in the database; each occurrence is claimed by a unique row. After downtime only the latest missed occurrence runs. **IIS must be told to keep the application running** (application pool *AlwaysRunning*, idle time-out 0, site preload); that is a production IIS change for you to approve. Without it nothing runs while nobody uses the portal.
7. **External recipients off.** Customer and supplier sending are separate settings, off by default, behind their own permission and a confirmation. An address found on a SAP customer or supplier is external whatever its domain. The optional approved-domain list narrows further; it never authorises by itself.
8. **Nothing sends until all of these are on:** email service enabled, notification engine enabled, rule active, recipient allowed.

## 3. Database (`db/011_Notifications.sql`)

| Table | Holds |
|---|---|
| `NotificationSetting` | Per company: engine on/off, external sending, domains, retry and retention |
| `NotificationTemplate` | Subject, HTML, text, category, status |
| `NotificationRule` | Event, trigger, priority, status, condition tree (validated JSON), template |
| `NotificationRuleRecipient` | TO/CC/BCC, recipient type, value, recipient condition |
| `NotificationSchedule` | Frequency, time, time zone, days, start and end |
| `NotificationScheduleRun` | One row per occurrence (unique) |
| `NotificationEventPosition` | How far each detector has read |
| `NotificationQueue` | Message, status, retries, lock, unique idempotency key |
| `NotificationLog` | Evaluation, resolution, rendering, SMTP, manual actions |
| `NotificationAudit` | Who changed which rule, template or setting |
| `NotificationManager` | Salesperson → manager name, email, optional portal user, active flag |
| `NotificationUserEmail` | Email address of a portal user (the portal's user table has none) |

`db/012_NotificationRecipients.sql` (increment 3, after 011) adds `NotificationUserEmail`, the manager columns, the settings for typed external addresses, test sending, test and administrator addresses, and one log index. It has its own rollback script.

Differences from the suggested list: conditions are stored as one validated tree on the rule (nested groups do not map cleanly to rows); history is the queue itself; events live in code.

`db/013_NotificationDelivery.sql` (increment 4, after 012) adds the queue's delivery columns, the `NotificationSendAttempt` ledger (history of attempts and the hourly limit), the hourly limit (1 to 100) and queue pause settings, and two indexes. It has its own rollback script.

`db/014_NotificationDetection.sql` (Phase 5A, after 013) adds the engine activation time (and switches the engine off), message expiry and cancel reason, `NotificationDetectorState` and `NotificationDetectionLedger`. It has its own rollback script.

## 4. Permissions

The portal's keys have two parts, so the suggested names map as follows. Module `Notification`: `View`, `Create`, `Edit`, `Activate` (also disable), `Delete`, `Test`, `QueueView`, `QueueRetry`, `HistoryView`, `LogsView`, `SettingsManage`, `ExternalEnable`. Granted to Administrator only. `Notification` is an administration module: data-restricted roles cannot hold it. A salesperson's view of their own notifications is a later, separate feature.

## 5. API (under `api/admin/notifications`)

`events`, `events/{id}/fields`, `rules` (list, create, edit, activate, disable, delete; a response carries `versionTag`, the version as text, for browsers), `rules/validate-conditions`, `templates` (list, create, edit, preview), `preview` (recipients and message), `test-send`, `sample-options`, `settings`, `managers` (and `managers/audit`), `user-emails`, `logs`, `queue` (list, detail, retry, cancel, resolve), `history` (list, detail), `detection` (read-only status, `QueueView`). There is no endpoint that queues or sends a message. A later increment adds `dashboard`.

## 6. Increments

Each ends buildable, tested and reviewable. None is deployed without approval.

| # | Content | Done when |
|---|---|---|
| 1 | Plan; migration and rollback; permissions; event catalog; condition engine; template engine; duplicate key; schedule calculator | Unit tests and migration tests pass |
| 2 | Rule and template storage, API, audit | API and permission tests |
| 3 | Recipient resolver, manager mapping, external safeguards, preview and test send | Safeguard tests with mock SMTP |
| 4 | Queue, sender (HTML/CC/BCC), retry, locking, history, logs | Concurrency and duplicate tests |
| 5 | Company-scoped background connection; detectors for sales order and invoice events, invoice due and overdue; scheduler and summaries | Detector tests; read-only trial against SAP with sending off |
| 6 | Screens: dashboard, rule builder, templates (queue, history, logs and safeguard settings exist already) | Browser tests, phone width |
| 7 | Further detectors (approvals, payments, inventory, purchasing, management) | One at a time, each marked Implemented only when tested |
| 8 | Regression, release package, deployment and rollback instructions | Same release process as before |

First events to implement: sales order created, A/R invoice created, invoice due today, invoice overdue (these cover the original requirement).

### Progress

| Increment | State |
|---|---|
| 1 | Complete, committed |
| 2 | Complete, committed |
| 3 | Complete and tested with mock data: recipient resolver, manager mapping, portal user emails, safeguards, preview, test send, and their screens under Administration → Email Notifications. Committed |
| 4 | Complete and tested with mock data and a fake mail server: queue, sender, retry, locking, hourly limit, unknown-outcome review, retention, background read-only SAP lookups, Queue, History and Delivery Logs screens. Committed |
| 5A | Complete and tested with mock data: engine switch enforcement, expiry, delivery-check framework, event registry, detection runner, positions, ledger, leases, separate SAP read connection, Detection screen. Committed |
| 5B | Complete and tested with mock data: sales order created and cancelled detector and delivery check, reading changed documents, SQL reader (not connected), standard texts, minimal rule screen. Committed. No SAP data is read |
| 5C | Built on mock data: A/R invoice created and cancelled; payment received and partial payment. No SQL reader. Not committed |
| 5D | Built on mock data: invoice due, due today and overdue reminders, one summary per salesperson. Not committed |
| 5E | Built on mock data: delivery created and cancelled only. Other status events not built |
| 5F | Built: end-to-end scenarios on mock sources and simulated delivery (`IntegrationValidationTests`), and the local demo |
| 6 | Built: general rule builder and dashboard. Rules cannot be edited on screen. Not committed |
| 7, 8 | Not started |

Current state, demo guide and limits: [ENGINE-STATUS-AND-DEMO.md](ENGINE-STATUS-AND-DEMO.md).

Migrations 011 to 014 have not been applied to the live database, and the engine is not deployed. Phases 5B to 6 added no migration. The application registers no detector, so no catalogued event can be activated.

### How increment 3 decides who receives

- An inactive salesperson never receives anything, whichever way their address enters (salesperson, user link, manager entry or typed). No rule or setting overrides this.
- Customer and supplier addresses are recognised from SAP, whatever their domain, and need their own switch.
- A typed or document address that no portal directory knows is external. The approved-domain list only narrows.
- Switching any external category on needs the `ExternalEnable` permission and a confirmation.
- A data-restricted portal user receives only messages about their own salesperson.
- Test sending is off until switched on with a confirmation, sends one message, only to a listed test address, marked as a test, at most 5 a minute.
- Logs hold masked addresses. Rule audit and manager audit keep the addresses themselves and are limited to `LogsView` and `SettingsManage`.

### How increment 4 delivers

- Only the internal enqueue service puts messages in the queue; detectors will call it.
- A worker claims one message under a database lock with a 5 minute lease, resolves the recipients again, reserves the attempt (hourly limit and "sending started" in one transaction), sends, and records the outcome.
- An address is only ever removed at send time, never added. No To address left, or the rule no longer active, cancels the message. SAP or the portal database unreadable: nothing is sent.
- Not sent for certain: retried with 5, 10, 20, 40 minute delays, or failed. Account or connection refused: the queue pauses for 15 minutes. Outcome unknown: held until a person records what happened; never resent automatically.
- At most 100 emails in any 60 minutes, queued and test together, across companies, processes and restarts.
- Message bodies are removed after 90 days; the record of what was sent to whom stays.

### The engine switch, expiry and detection (Phase 5A)

- The switch is turned only by SQL, and both columns together (the database refuses otherwise):
  `UPDATE dbo.NotificationSetting SET EngineEnabled = 1, EngineActivatedAtUtc = SYSUTCDATETIME() WHERE CompanyCode = N'...'` and, off, `SET EngineEnabled = 0, EngineActivatedAtUtc = NULL`.
- With the engine off nothing can be inserted into the queue. A message or detector position from an earlier "on" period is never used again.
- An event message expires 24 hours after queueing; a scheduled reminder at the end of its business day in the rule's time zone. Expired messages are cancelled, audited and never sent.
- An event is queued and sent only if a detector registers it. If it declares a delivery check that is missing or cannot answer, the message is held until it expires. The application registers **no** detector and no check. The sales order detector (phase 5B) exists but is not registered.
- Background SAP reads use only `Notifications:SapReadConnectionStrings:{Code}`, which must be a separate SQL login on the company's database. No fallback.

### Settings in server configuration

| Key | Default | Meaning |
|---|---|---|
| `Notifications:Worker:Enabled` | false | Run the background sender |
| `Notifications:Worker:PollSeconds` | 30 | How often it looks (5 to 3600) |
| `Notifications:Retention:Enabled` | true | Clean up every 12 hours |
| `Notifications:PortalLink` | empty | The `{{PortalLink}}` value in messages |
| `Notifications:Detector:Enabled` | false | Run the detection loop |
| `Notifications:Detector:PollSeconds` | 300 | Interval per rule (30 to 3600) |
| `Notifications:Detector:CatchUpHours` | 24 | Longest gap that is caught up (1 to 24) |
| `Notifications:Detector:Overlap` | 100 | Numbers re-read for late commits (0 to 1000) |
| `Notifications:Detector:RunLimit` | 200 | Messages per rule per run before it halts (1 to 200) |
| `Notifications:Detector:PageSize` | 200 | Items per read (1 to 200) |
| `Notifications:SapReadConnectionStrings:{Code}` | none | Read-only SAP login, from secrets or environment |

A detector value that cannot be read or is out of range keeps detection off.

Production sending is blocked in code: the application registers `ClosedDeliveryGate`, which allows no mail server, local ones included (a local relay can forward to the internet). No setting, screen, configuration value or SQL change opens it; that needs another implementation in a later release. Only the automated tests use their own gate, for the in-process fake server.

Two other paths can send real mail and are not queued notifications: the test email on Email Configuration (existing), and the notification test send (increment 3, off by default, only to the listed test addresses).

### SAP account for background reads

Background connections accept only the statements listed in `SapEmailDirectory.Statements` and `SqlSalesOrderSource.Statements`. That is a guard in the application, not a permission. For the two directory lookups a dedicated account needs `CONNECT` on the company database and exactly this, with no database roles, no `EXECUTE` and no write rights (not run anywhere; for the database administrator):

```sql
GRANT SELECT ON dbo.OSLP (SlpCode, SlpName, Active, Email) TO [portal_notify_read];
GRANT SELECT ON dbo.OHEM (empID, salesPrson, email) TO [portal_notify_read];
GRANT SELECT ON dbo.OCRD (CardCode, CardType, E_Mail) TO [portal_notify_read];
GRANT SELECT ON dbo.OCPR (CardCode, E_MailL) TO [portal_notify_read];
```

The separate connection setting exists since phase 5A. The current column list for a login is in [INCREMENT-5-DBA-READONLY-ACCESS.md](INCREMENT-5-DBA-READONLY-ACCESS.md).

### Known limits

- Preview uses sample values; real document values, owner and creator addresses come with the detectors.
- The test send has been tried only against a fake mail server.
- Delivery has been tried only against a fake mail server, and the background SAP connection not against a live SAP database.
- "Sent" means the mail server accepted the message, not that it arrived. Bounces are not processed.
- The hourly limit counts emails, not recipients (one email may have up to the per-run limit of recipients), and does not count the test buttons on the Email Configuration screen.
- Retention removes bodies and the stored context. Subjects, recipient addresses, the send ledger and audit entries are kept without limit.
- The test recipient list refuses SAP customers, suppliers and inactive salespersons, but does not require a company domain.
- The Email Configuration screen's existing audit entry for its test email records the address in full.
- Editing or disabling a rule cancels its waiting messages when the worker reaches them.
- A queued message expires within 24 hours; switching the engine off and on cancels what was waiting.
- Scripts 011 to 014 have run only on temporary tables, which do not enforce foreign keys. Run them first on a copy of the portal database.
- With the new application and without script 014, delivery, queue screens, detection status and rule deletion do not work.

## 7. Decisions and what is still needed

Decided:

1. Inactive salespersons never receive notifications.
2. Managers are mapped in the portal; no SAP table is changed.
3. A dedicated company mailbox, set up in the existing Email Configuration; credentials come later. Personal Gmail is not for production.
4. Reminder intervals are set per rule, not fixed in code.

Still needed:

1. The salesperson → manager list (entered or imported on the Manager Mapping screen).
2. The company mailbox and its credentials.
3. Approval to change IIS so the application keeps running (before increment 5 goes live).

## 8. Risks

| Risk | Handling |
|---|---|
| A wrong rule mails many people | Preview with counts, per-run recipient limit, test mode, engine off by default, cancel pending |
| Polling misses or repeats a change | Position with overlap window; the unique key absorbs repeats |
| Load on SAP | Indexed date/time filters, batch limits, configurable interval, read-only login recommended |
| Application recycles mid-send | Locks expire; an interrupted message that may have been sent is held for a person, not retried |
| Mailbox limits | Batch size and per-hour limit |
