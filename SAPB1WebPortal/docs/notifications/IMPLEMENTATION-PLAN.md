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
| `NotificationManager` | Salesperson → manager name and email |

Differences from the suggested list: conditions are stored as one validated tree on the rule (nested groups do not map cleanly to rows); history is the queue itself; events live in code.

## 4. Permissions

The portal's keys have two parts, so the suggested names map as follows. Module `Notification`: `View`, `Create`, `Edit`, `Activate` (also disable), `Delete`, `Test`, `QueueView`, `QueueRetry`, `HistoryView`, `LogsView`, `SettingsManage`, `ExternalEnable`. Granted to Administrator only. `Notification` is an administration module: data-restricted roles cannot hold it. A salesperson's view of their own notifications is a later, separate feature.

## 5. API (under `api/admin/notifications`)

`events`, `events/{id}/fields`, `rules` (list, create, edit, activate, disable, delete), `rules/validate-conditions`, `rules/{id}/preview`, `rules/{id}/test`, `templates` (list, create, edit, preview, test), `recipients/preview`, `queue` (list, detail, retry, cancel), `history`, `logs`, `dashboard`, `settings`, `managers`.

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
| 2 | Complete: rules, templates, recipients and schedules stored; validation, lifecycle, version check, audit trail, permissions, template preview. Not committed |
| 3 to 8 | Not started |

Until increment 3 builds the safeguards, a rule with a customer, supplier or typed address cannot be activated. Until a detector exists, no catalogued event can be activated at all.

## 7. Needed from the owner (before increment 3 to 5)

1. Salesperson → manager list (to be entered in the portal).
2. A company sending mailbox (not a personal Gmail).
3. Approval to change IIS so the application keeps running (before increment 5 goes live).
4. Due and overdue reminders: how many days, how often, and when to stop.
5. Whether inactive salespersons must never receive mail (recommended: never).

## 8. Risks

| Risk | Handling |
|---|---|
| A wrong rule mails many people | Preview with counts, per-run recipient limit, test mode, engine off by default, cancel pending |
| Polling misses or repeats a change | Position with overlap window; the unique key absorbs repeats |
| Load on SAP | Indexed date/time filters, batch limits, configurable interval, read-only login recommended |
| Application recycles mid-send | Locks expire; a message accepted by SMTP but not yet marked sent could be sent twice, so it is marked "check before retry" instead of retried automatically |
| Mailbox limits | Batch size and per-hour limit |
