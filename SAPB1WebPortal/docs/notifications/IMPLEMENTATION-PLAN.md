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
5. **One queue.** A unique key per rule + event + document + occurrence + recipient makes duplicates impossible at database level. Sent rows are the history.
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

## 4. Permissions

The portal's keys have two parts, so the suggested names map as follows. Module `Notification`: `View`, `Create`, `Edit`, `Activate` (also disable), `Delete`, `Test`, `QueueView`, `QueueRetry`, `HistoryView`, `LogsView`, `SettingsManage`, `ExternalEnable`. Granted to Administrator only. `Notification` is an administration module: data-restricted roles cannot hold it. A salesperson's view of their own notifications is a later, separate feature.

## 5. API (under `api/admin/notifications`)

`events`, `events/{id}/fields`, `rules` (list, create, edit, activate, disable, delete), `rules/validate-conditions`, `templates` (list, create, edit, preview), `preview` (recipients and message), `test-send`, `sample-options`, `settings`, `managers` (and `managers/audit`), `user-emails`, `logs`. Later increments add `queue` (list, detail, retry, cancel), `history` and `dashboard`.

## 6. Increments

Each ends buildable, tested and reviewable. None is deployed without approval.

| # | Content | Done when |
|---|---|---|
| 1 | Plan; migration and rollback; permissions; event catalog; condition engine; template engine; duplicate key; schedule calculator | Unit tests and migration tests pass |
| 2 | Rule and template storage, API, audit | API and permission tests |
| 3 | Recipient resolver, manager mapping, external safeguards, preview and test send | Safeguard tests with mock SMTP |
| 4 | Queue, sender (HTML/CC/BCC), retry, locking, history, logs | Concurrency and duplicate tests |
| 5 | Company-scoped background connection; detectors for sales order and invoice events, invoice due and overdue; scheduler and summaries | Detector tests; read-only trial against SAP with sending off |
| 6 | Screens: dashboard, rule builder, templates, queue, history, logs, settings | Browser tests, phone width |
| 7 | Further detectors (approvals, payments, inventory, purchasing, management) | One at a time, each marked Implemented only when tested |
| 8 | Regression, release package, deployment and rollback instructions | Same release process as before |

First events to implement: sales order created, A/R invoice created, invoice due today, invoice overdue (these cover the original requirement).

### Progress

| Increment | State |
|---|---|
| 1 | Complete, committed |
| 2 | Complete, committed |
| 3 | Complete and tested with mock data: recipient resolver, manager mapping, portal user emails, safeguards, preview, test send, and their screens under Administration → Email Notifications. Committed |
| 4 to 8 | Not started |

Migrations 011 and 012 have not been applied to the live database, and the engine is not deployed. No detector exists yet, so no catalogued event can be activated.

### How increment 3 decides who receives

- An inactive salesperson never receives anything, whichever way their address enters (salesperson, user link, manager entry or typed). No rule or setting overrides this.
- Customer and supplier addresses are recognised from SAP, whatever their domain, and need their own switch.
- A typed or document address that no portal directory knows is external. The approved-domain list only narrows.
- Switching any external category on needs the `ExternalEnable` permission and a confirmation.
- A data-restricted portal user receives only messages about their own salesperson.
- Test sending is off until switched on with a confirmation, sends one message, only to a listed test address, marked as a test, at most 5 a minute.
- Logs hold masked addresses. Rule audit and manager audit keep the addresses themselves and are limited to `LogsView` and `SettingsManage`.

### Known limits

- Preview uses sample values; real document values, owner and creator addresses come with the detectors.
- The test send has been tried only against a fake mail server.
- Logs have an API but no screen yet (increment 6, with the rule builder).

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
| Application recycles mid-send | Locks expire; a message accepted by SMTP but not yet marked sent could be sent twice, so it is marked "check before retry" instead of retried automatically |
| Mailbox limits | Batch size and per-hour limit |
