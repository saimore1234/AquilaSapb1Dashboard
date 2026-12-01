# Project context and handover

For: any AI or human developer picking up this project. **Last verified: 1 December 2026.**
This is a current-state document, not a history log. When facts change, rewrite the affected section.

> **This repository may be public.** Never add passwords, keys, tokens, connection strings, server names or addresses, login names, or business data to this file or any other tracked file.

> **Read section 18 first for where things stand.** The most important fact: **some features that are live in production are not in Git** (section 13).

---

## 1. Project identity

| | |
|---|---|
| Name | Aquila SAP B1 Business Hub (SAP Business One web portal) |
| Purpose | Web portal over SAP Business One (SQL Server): business partners, items, inventory, sales, purchase, production, finance, reports, planning, administration |
| Location | `SAPB1WebPortal/` inside the repository root |
| Remote | `origin` = https://github.com/saimore1234/AquilaSapb1Dashboard.git |
| Branches | `main` (older, at `fff21bd`), `feature/notification-engine` (at `e61b5a0`, pushed), `feature/ppc-mrp-module` (current), `feature/capacitor-mobile-app` (local; all its commits are already in the current branch) |
| Backend | ASP.NET Core 8, Dapper, Microsoft.Data.SqlClient, JWT, Serilog, MailKit, HtmlSanitizer, Swagger |
| Frontend | React 18, TypeScript, Vite, Tailwind, React Router, Axios, Recharts, framer-motion, lucide-react, jsPDF |
| Mobile | Capacitor 8 (Android and iOS folders in the web app) |
| Printing | `SAPB1.PrintWorker` (.NET Framework 4.8, SAP Crystal Reports runtime) |
| Hosting | Windows Server with IIS (`deployment/windows-server/`). `vercel.json` also exists for a Vercel-hosted front end |

`SAPB1WebPortal/README.md` describes only the first read-only phase and is **out of date**.

---

## 2. Architecture

**Backend.** Controllers in `Controllers/` return `ApiResponse<T> { success, data, message, errors }`; lists use `PagedResult<T>`. Business logic and SQL are in `Services/` (mostly `Sql*Service.cs`). `Middleware/ExceptionMiddleware` maps `ArgumentException` to 400, `KeyNotFoundException` to 404, `UnauthorizedAccessException` to 401, anything else to a generic 500. The error body is serialized **PascalCase** (`Message`), unlike normal responses.

**Frontend.** `src/api/` calls the API through one Axios instance (`client.ts`). Pages are lazy-loaded routes in `App.tsx`. `layouts/navigation.ts` is the registry that drives the sidebar, route guard, button permissions and the Roles screen; `layouts/shell/catalog.ts` drives the top menu bar. New planning code lives in `src/features/ppc/`.

**SAP integration.**
- Reads: parameterized SQL straight against the SAP company database.
- The only write path is purchase requests (`POST api/purchase/requests`), through the SAP Service Layer.
- User sign-in does **not** use SAP credentials (see below).

**Databases.** One SQL Server holds the SAP company database(s) and a separate **portal database** (users, roles, permissions, settings, targets, email, planning, notifications). Portal changes are numbered scripts in `backend/SAPB1.Api/db/`, run by hand. `PortalSchemaBootstrapper` also applies the page-permission and sales-target statements at start-up.

**Authentication.** `AuthService` checks a company code against a server allow-list and a **portal-managed** credential, then issues a JWT (60 minutes). Portal users and roles live in the portal database. Passwords are hashed (PBKDF2). There is login lockout, token revocation, forced change of temporary passwords and rate limiting. `SapServiceLayerAuthenticator` exists but is not used for sign-in.

**Company isolation.** The company comes only from the signed token (`ICompanyContext`). `CompanyConnectionFactory` picks that company's connection; portal tables carry `CompanyCode`. Never take a company from the request.

**Permissions** (`Auth/`).
- Keys are `Module.Action` plus page rules `Module.Page.Action`. Actions: View, Create, Edit, Delete, Export, Approve, and module-specific ones for email and notifications.
- `[RequirePermission]` on controllers; the global `PageAccessFilter` maps `/api/{module}/{page}` and the HTTP verb to page rules.
- Administrator (full access) passes everything. A new module appears in Administration > Roles automatically once it is in `navigation.ts`.
- `src/permissions/evaluate.ts` mirrors the rules for hiding UI. The server is what enforces them.

**Salesperson scoping.** Roles not listed as exempt see only their linked SAP salespersons (`dbo.UserSalespersonMap`). `ScopedDbConnection` + `SqlScopeRewriter` rewrite sales-document queries for such logins. `[BlockRestricted]` refuses them where scoping is impossible (e.g. PPC, administration of email and notifications).

---

## 3. Structure

| Path (under `SAPB1WebPortal/`) | What it is |
|---|---|
| `backend/SAPB1.Api/` | The API. `Auth`, `Controllers`, `Data`, `DTOs`, `Interfaces`, `Services`, `db` |
| `backend/SAPB1.Api/Services/Notifications/` | Notification engine |
| `backend/SAPB1.Api/Services/Ppc/` | Planning and MRP (**uncommitted**) |
| `backend/SAPB1.Api/db/checks/reconciliation-checks.sql` | SQL that reconciles report totals with SAP |
| `backend/SAPB1.Api.Tests/` | xUnit tests |
| `backend/SAPB1.DemoHost/` | Local simulation of the notification engine. Never deployed |
| `backend/SAPB1.PpcDemoHost/` | Local planning preview (**uncommitted**). Never deployed |
| `backend/SAPB1.PrintWorker/` | Crystal layout to PDF |
| `frontend/sap-b1-web/src/` | Web app |
| `deployment/windows-server/` | IIS guides and scripts |
| `docs/notifications/`, `docs/ppc/` | Design and status documents (`docs/ppc` is **uncommitted**) |
| `Start-Demo.ps1`, `Start-PpcDemo.ps1` | Local demo starters |

---

## 4. Modules at a glance

"Verified" means checked in code or tests; it does not mean a client signed it off.

| Module | API | State |
|---|---|---|
| Authentication, users, roles, permissions | `api/auth`, `api/admin/{users,roles,permissions,access-copy}` | Live |
| Server / company configuration | `api/admin/server-configurations` | Live |
| Email configuration | `api/admin/email-configuration` | Live (script 010 applied) |
| Dashboard | `api/dashboard` | Live |
| Business partners | `api/customers`, `api/suppliers` | Live |
| Items, inventory, warehouses | `api/items`, `api/inventory`, `api/warehouses` | Live; item export is incomplete (section 9) |
| Sales, sales reports, targets | `api/sales`, `api/sales/reports`, `api/sales/targets` | Live |
| Purchase | `api/purchase` | Live, including creating purchase requests |
| Production (SAP read-only) | `api/production` | Live |
| Finance, report center | `api/finance`, `api/reports` | Live |
| Document printing | `api/print` | In code; needs the Crystal runtime |
| Planning / MRP | `api/ppc` | **Live, not in Git** |
| Notification engine | `api/admin/notifications` | In Git on the feature branches; **not live** |
| CRM | none | Menu placeholder only |

---

## 5. Notification engine

Detailed documents: [ENGINE-STATUS-AND-DEMO.md](SAPB1WebPortal/docs/notifications/ENGINE-STATUS-AND-DEMO.md) and the `INCREMENT-*` files beside it.

| Part | Where / how |
|---|---|
| Event catalogue and conditions | `EventCatalog.cs`, `Conditions.cs` |
| Rules, templates | `NotificationService/Store`, `Templates.cs`, `DefaultTemplates.cs`; rule builder screen under Administration |
| Recipients | `RecipientResolver/Service/Store`: salesperson, manager, administrators, customer (only if a rule explicitly allows it). Inactive salespersons never receive anything |
| Queue and delivery | `QueueService/Store`, `DeliveryProcessor.cs`, `NotificationWorker.cs`; send attempts recorded; messages are re-checked before sending |
| Detection | `Detection/`: `DetectionRunner`, ledger and positions; sales order source has SQL; invoices, deliveries, payments and reminders run on stand-in data only |
| History and dashboard | In the Administration notification screens |

**Completed:** increments 1–4, phases 5A, 5B, 5C–5F on made-up data, increment 6 (rule builder, dashboard).

**Activation: off.**
- `ClosedDeliveryGate` is registered, so nothing is delivered.
- No event detector is registered; the registration methods are called only by tests and the demo.
- Scripts 011–014 are **not** applied to the live portal database (verified).
- The engine code is **not** in the deployed build.

**Remaining:** SAP readers for invoices, payments and deliveries; confirm SAP assumptions (payment-to-invoice join is unconfirmed); a read-only login for background reads ([script](SAPB1WebPortal/docs/notifications/INCREMENT-5-DBA-READONLY-ACCESS.md)); SMTP set-up with SPF/DKIM and a reviewed delivery gate; migrations on a copy first. Rules cannot be edited on screen.

**Tested:** unit and database tests on temporary tables and a fake SMTP server. Never against real SAP or a real mail server.

---

## 6. PPC (production planning) — live, not in Git

Full detail: `SAPB1WebPortal/docs/ppc/README.md` (uncommitted, like the code, so it is not on the remote).

**Screens** (`/ppc...`): Dashboard, Sales Order Planning (`demand`), Production Plans and plan detail, MRP, Item Master, BOM Explorer, Inventory by Warehouse, Open Supply, Work Orders (`orders`), Gantt.

**Code:** `Controllers/PpcController.cs`; `Services/Ppc/` (`PpcEngine` pure calculation, `PpcService` rules, `PpcSapData` and `PpcExplorer` SAP queries, `PpcPlanStore` portal tables, `PpcReadOnlyGuard`); `frontend/.../features/ppc/`.

**API** (all need `PPC.View`, refused for salesperson-limited logins):
`GET dashboard, orders, demand, plans, plans/{id}, gantt, items, item-groups, warehouses, boms, boms/tree?code=, inventory, supply/purchase, supply/production` ·
`POST plans, mrp/run` (Create) · `PUT plans/{id}, plans/{id}/status, gantt/{planId}/lines/{lineId}` (Edit; approve/reopen also Approve) · `DELETE plans/{id}?version=` (Delete, drafts only)

**Data flow:** SAP is only read. Plans, lines and history are stored in the portal database (`PpcPlans`, `PpcPlanLines`, `PpcPlanHistory`, script `015_Ppc.sql`). Saves carry a `version`; a stale one gets 409.

| Topic | State |
|---|---|
| Plan workflow Draft → Planning → Review → Approved | Implemented. Approval is inside the portal only |
| Sales order demand | Implemented (open lines, inventory units). Manual demand lines also allowed. Forecast and backlog: not built |
| BOM | Production BOMs, all levels, by-products, phantom, circular and missing-BOM handling |
| Work orders | Read-only view of SAP production orders. **Creating them is not built** |
| Job cards | **Not built** (SAP B1 has no job card document) |
| Capacity, resources, routing | **Not built**; no figures are estimated |
| Gantt | Day/week/month, grouping, drag/resize/keyboard on draft plan lines with confirm and undo; SAP orders locked. No dependencies or conflict/overlap checks |

**Status:** in the live build; plan tables exist. **Not yet confirmed by a user on the live portal.** Real figures were checked through the local preview only, not through the live portal's SAP connection.

**Local preview:** `Start-PpcDemo.ps1` shows real SAP data read-only (refuses to run unless the SQL login has SELECT permission only), behind an access key, loopback only. `-Demo` uses made-up data. Never falls back from real to made-up data.

**Reference:** an earlier Frappe/ERPNext app (`saimore1234/Prodcution-Plan-Control`) was used for ideas only; no code reused.

---

## 7. MRP

`PpcEngine.Run`, per item and warehouse (or one pool of chosen warehouses), earliest requirement first:

```
other committed = max(0, OITW.IsCommited - the sales order quantity being planned)
free stock      = OnHand - other committed - MinStock
from stock      = taken from max(0, free stock)
open supply     = counted purchase lines + counted production orders, less any negative free stock
net requirement = gross demand - from stock - from open supply
order date      = required date - item lead time
```

- Only the **net** quantity of a made item is exploded, parents before children. Make/Buy from `OITM.PrcrmntMtd` (assumed and reported if blank).
- A shortfall belonging to **other** demand is not added to this run.
- **Supply rules** (defaults): count open purchase and production orders no more than **30 days** overdue; include Planned production orders; keep SAP's committed figure (option to drop commitments of overdue orders); no pooling.
- **Outputs:** material lines with Sufficient / Make / Buy / Review, shortages and timeline, purchase recommendations, BOM tree, CSV. Suggested quantity = net requirement.
- **Draft creation in SAP: none.** No purchase request, purchase order or production order is created. Nothing is saved from a run.
- **Not covered:** minimum order and multiple quantities, scrap, alternatives, capacity, bin locations, automatic runs.
- **Data quality:** results depend on SAP open-document dates, lead times and preferred vendors. A planner must validate them before acting.

**Validated read-only against the real company (30 November 2026):** item and BOM counts, stock for sample items, sample sales orders, open supply counts, one 11-level BOM explosion, and net requirement of five materials for one sales order line against hand calculation. This is a spot check, not an acceptance test.

---

## 8. Business partners

- **Screens:** Customers, Suppliers (list with search and active filter, 20 per page) and detail pages.
- **API:** `GET api/customers`, `api/customers/{code}`, `api/customers/export`; same for `api/suppliers`.
- **Code:** `SqlSapB1Service` (shared SELECT/WHERE/ORDER so list and export agree), `CsvExport.cs`, `BusinessPartnerExportButton.tsx`, `api/businessPartnerExport.ts`.
- **Permissions:** `Customers.View/Export`, `Suppliers.View/Export`; salesperson-limited logins get only their own customers.
- **Export:** server-side, **all** matching rows, UTF-8 BOM, quoted, spreadsheet-formula protection, `X-Record-Count` header, refuses above the Excel row limit.
- **Status:** live and tested (`BusinessPartnerExportTests`). No open defect recorded.

## 9. Items

- **Screens:** Items list (search, Aroma Code column, 20 per page), item detail. Planning has its own read-only Item Master with filters.
- **API:** `GET api/items` (search, group, paging), `GET api/items/{itemCode}`. Read-only; there is no item editing.
- **Known defect (verified in `pages/Items.tsx`):** **Export writes only the current page.** Fix it the way the business partner export was fixed.
- **Pending:** that export fix.

## 10. Other modules

- **Sales:** quotations, orders, deliveries, A/R invoices, credit memos, incoming payments (lists and details), dashboard, overview, about two dozen report endpoints, salesperson targets with approval.
  - **Sales by Item** (live, uncommitted): for company `AOPL`, selecting Unit - 4 (location name `Unit -4`) lists only item codes beginning `FG01` (`UnitItemSeries.cs`). Unit, salesperson, customer group and category come only from the top filter bar; changes reset paging. It is **invoiced value**: credit memos are not deducted even with "Net of credit notes" ticked (open question for the client). The footer's invoice total adds per-item counts, so an invoice with two items counts twice.
  - Monthly Sales, Sales by Salesperson and Sales by Customer ignore the unit/salesperson/group/category filters.
  - The Sales Overview item chart ignores those filters too.
- **Purchase:** requests (view and create), quotations, orders, goods receipts, A/P invoices, credit memos, payments, analytics.
- **Production:** dashboard, BOMs, production orders, material requirements, consumption, receipts, analytics (all read-only).
- **Finance:** chart of accounts, ledgers, journal entries, receivables, payables, trial balance, P&L, balance sheet, tax, bank/cash.
- **Mobile:** Capacitor wrapper; see `MOBILE_APP_SETUP.md`. Not verified in this review.

---

## 11. Development decisions

| Decision | Why | Notes |
|---|---|---|
| SAP read through parameterized SQL; writes only through the Service Layer | Direct table writes are unsupported and unsafe | |
| Portal-managed sign-in instead of SAP credentials | The Service Layer sits behind SAP's SSO layer, which password sign-in could not use | Rejected: SAP Service Layer authentication |
| Company from the token only | Isolation | |
| Server enforces permissions and salesperson scope | UI hiding is not security | |
| Exports are server-side | A browser export only had the visible page | |
| Notification delivery closed in code until approved | No accidental email | |
| PPC reads SAP, keeps plans in the portal database | No SAP writes until validated | Rejected: separate application or database |
| MRP counts only recent open supply by default | Long-overdue open documents should not count as supply | Adjustable per run |
| Unit - 4 FG01 rule held in code, not settings | An old settings file must not silently drop it | |
| Gantt written in-house; Recharts reused | No new libraries | |
| No invented capacity, job cards or SAP statuses | Show only what data supports | |

---

## 12. Development environment

**Seen on the development machine:** Windows Server 2019; .NET SDK 9.0.101 (projects target .NET 8); Node 24, npm 11; SQL Server 2019. `README.md` states Node 18+ and .NET 8 SDK as the minimum.

**Settings** (names only; set with `dotnet user-secrets` in development, environment variables with `__` in production):
`PortalDb:ConnectionString`, `CompanyConnectionStrings:{Code}` (use a read-only login), `Jwt:Key`, `Auth:PortalUsername`, `Auth:PortalPasswordHash`. Server and company settings can also be kept, encrypted, in the portal database. Web app: `VITE_API_BASE_URL`.

**Run** (from `SAPB1WebPortal/`):

```powershell
dotnet run --project backend/SAPB1.Api            # API
cd frontend/sap-b1-web; npm install; npm run dev  # web on port 5173, proxying /api to https://localhost:7010
```

```powershell
powershell -ExecutionPolicy Bypass -File .\Start-Demo.ps1       # notification simulation, made-up data
powershell -ExecutionPolicy Bypass -File .\Start-PpcDemo.ps1    # planning preview (add -Demo for made-up data)
```

**Build:** `dotnet build backend/SAPB1.Api -c Release`; `npm run build` (type check then Vite).

**Traps**
- The **working copy of the web app does not build** because of the local `platform.ts` edit (section 14). Build from a temporary copy using the committed `platform.ts` (the demo scripts do this).
- A build without `VITE_API_BASE_URL=/api` can pick up `.env.production` and call a remote API. Check before running a local browser test.
- **Never link** (junction/symlink) a temporary folder to the project's `node_modules`; temp cleanup once emptied the real folder. Copy it.

**Production releases**
- Production is **not** the branch tip. It is commit `a1ca608` + the business partner export fix (`6210c1e`) + the Sales by Item fix + PPC. The last two are uncommitted.
- The branch tip also contains the unfinished notification engine: **do not deploy it as it stands.**
- Release method used: rebuild that baseline, prove it matches the live files, add only the intended change, test that source, back up, and let the owner run an install script (with rollback) as administrator. Scripts and backups are kept on the server, outside Git.

---

## 13. Git

State on 1 December 2026, before this document was committed:

- Current branch `feature/ppc-mrp-module`, code at `e61b5a0`.
- `e61b5a0` is also `origin/feature/notification-engine`. `origin/main` is `fff21bd`.
- Recent history: `e61b5a0` notification detection, reminders, rule builder, demo · `6210c1e` business partner export fix · `9630774`, `bf8aef6` detection 5B, 5A · `db55b5e` queue and delivery · `5d4a52c`, `e1a3121`, `086df64` increments 3, 2, 1 · `a1ca608` security fixes, item-wise reports, email configuration.
- The documentation commit that adds this file contains **only** `CLAUDE_CONTEXT.md` and `AI_START_HERE.md`.

**Uncommitted and live in production (at risk: only on the development machine):**
- Sales by Item: `Services/UnitItemSeries.cs`, `Services/SqlSalesDetailReportsService.cs`, `components/sales/DetailReport.tsx`, `DetailReports.tsx`, `SAPB1.Api.Tests/SalesByItemTests.cs`
- PPC: `Controllers/PpcController.cs`, `Services/Ppc/`, `db/015_Ppc*.sql`, `Program.cs`, `App.tsx`, `layouts/navigation.ts`, `layouts/shell/catalog.ts`, `features/ppc/`, `SAPB1.Api.Tests/Ppc*Tests.cs`, `backend/SAPB1.PpcDemoHost/`, `Start-PpcDemo.ps1`, `docs/ppc/`

**Consequence:** a fresh clone does **not** contain PPC or the FG01 fix, even though production has them and this document describes them. If those files are missing, stop and ask the owner for the original working folder. Do not rebuild them from scratch.

**Uncommitted and not to be committed:** `platform.ts`, `.claude/settings.local.json`, `tsconfig.tsbuildinfo`, `SAPB1.PrintWorker/obj/**`, `logs/`, `backend/logs/`.

---

## 14. Protected files and safety rules

- **`SAPB1WebPortal/frontend/sap-b1-web/src/native/platform.ts`** holds an uncommitted edit by the owner that comments out `export const isNative` (still used later in the file). **Do not modify, stage, revert or "fix" it** without being asked.
- Preserve every other uncommitted change.
- **Never** `git reset --hard`, `git clean`, stash, force-push, bulk-delete, or overwrite unrelated work.
- No commit, push, deploy or production change without explicit instruction. Approval for one action does not carry to the next.
- No connection to production SAP and no SAP transactions without explicit authorization. Read-only SAP queries were authorized for the PPC validation task.
- Standing product rules: never return or log passwords or tokens; never keep credentials in browser local storage; never email customers unless a rule explicitly enables it; never claim an email was sent unless it was; inactive salespersons never receive notifications; no unrestricted SQL in the rule builder. If an AI feature is added: key on the backend only, never shown again after saving, no unrestricted SQL, no bypass of a backend query registry.
- Do not delete tests or weaken assertions to get a pass. Do not use real customer data in test emails.

---

## 15. Testing

| | |
|---|---|
| Framework | xUnit (`backend/SAPB1.Api.Tests`). **No frontend test framework and no lint configuration** |
| Command | `dotnet test backend/SAPB1.Api.Tests` with `PORTAL_TEST_SQL` set to a SQL Server connection string |
| Database tests | Create only temporary tables in `tempdb`; no portal or SAP table is written |
| Last full run | 30 November 2026, current working tree: **566 passed, 0 failed, 4 skipped** (570). No source changed since. Takes about 11 minutes |
| Skipped | Opt-in live-data tests (`LiveDataSecurityTests`, one SAP directory test) |
| Release source | 237 passed, 4 skipped (live baseline + export, FG01, PPC), 1 December |
| Type check and web build | Passed in a temporary copy with the committed `platform.ts` |
| Browser checks | Done with temporary headless-Chrome scripts that are **not in the repository** |

**Not done:** load testing; penetration testing; real mail server; notification readers against real SAP; user acceptance of PPC; credit-memo handling decision; PPC through the live portal's own SAP connection.

---

## 16. Known issues

1. PPC and the Sales by Item fix are live but not committed.
2. Working copy of the web app does not build (`platform.ts`).
3. Items export writes only the current page.
4. Monthly / Salesperson / Customer sales analyses and the Sales Overview item chart ignore the shared filters.
5. Sales by Item does not deduct credit memos; invoice total counts per item.
6. Sales reports apply a Unit - 4 item-series rule only in Sales by Item (not in Sales Register or Item-wise Sales Summary).
7. MRP: depends on SAP data quality; other demand's shortfall not added; no minimum order quantities.
8. PPC searches read live SAP with normal locking and could briefly delay a saving SAP user.
9. Notification engine: not active; payment join unconfirmed; rules not editable on screen.
10. README describes only phase 1.

---

## 17. Roadmap

**Completed:** core portal modules; email configuration; business partner export; notification increments 1–4, 5A–5F (stand-in data), 6; Sales by Item FG01 fix; PPC planning, MRP, explorers, Gantt.

**In progress:** PPC acceptance on the live portal.

**Pending, in order**
1. Commit PPC and the Sales by Item fix (needs the owner's instruction).
2. Owner confirms plans work on live (create a draft, run MRP, delete it).
3. Fix the Items export.
4. Decide the `platform.ts` edit.
5. Merge to `main` when asked.
6. PPC: SAP work order creation, job cards, capacity (each needs SAP set-up information).
7. Notifications: remaining items in section 5.

**Blocked:** nothing technically; 1 and 5 wait for instruction.
**Requires client validation:** MRP results and supply rules; credit memos in Sales by Item; invoice counting; who gets PPC permissions.
**Requires SAP validation:** notification payment, invoice and delivery assumptions; review of open documents, lead times and preferred vendors.

---

## 18. Latest development status

- **Last completed (1 December 2026):** PPC deployed to production and its three portal tables created. Verified: live files equal the release package; planning API requires sign-in. **Not verified:** a signed-in user using plans on live.
- Before that: Sales by Item Unit - 4 / FG01 fix deployed (30 November); business partner export fix deployed (30 November).
- **Branch:** `feature/ppc-mrp-module`. **Code commit:** `e61b5a0`, plus the documentation commit that added this file (`git log -1` shows it).
- **Uncommitted:** see section 13.
- **Current module:** PPC (acceptance and follow-up).
- **Last tests:** section 15.
- **Immediate next step:** ask the owner whether plans work on live, then, **only with their instruction**, commit the PPC and Sales by Item files listed in section 13 (not the protected ones).

---

## 19. Instructions for a new Claude session

When starting a new Claude conversation:

1. Read CLAUDE_CONTEXT.md completely before making changes.
2. Inspect the actual repository and Git status.
3. Verify that the context file matches the repository.
4. Do not blindly trust outdated status information.
5. Identify the latest completed development work.
6. Continue from the latest verified state.
7. Do not rebuild completed functionality unnecessarily.
8. Preserve existing user modifications.
9. Never reset or clean the repository.
10. Never commit or push without explicit user authorization.
11. Never deploy without explicit user authorization.
12. Never connect to production SAP or execute production transactions without explicit authorization.
13. Update CLAUDE_CONTEXT.md after significant development.
14. Run relevant tests before declaring completion.
15. Report accurately what was actually verified.

## 20. Continuity update rule

Whenever significant development is completed, update this file in the same piece of work: completed functionality, modified files, new APIs, architectural and database changes, important decisions, tests performed and their results, known issues, remaining work, latest commit if any, and the immediate next step.

Rewrite the sections affected; do not append a conversation log. Keep it short enough to read in one sitting. Move long detail into `docs/` and link it. Change the "Last verified" date only for facts you actually re-checked. Updating the file does not authorize committing it.
