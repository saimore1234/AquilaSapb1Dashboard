# Manufacturing implementation status

Branch `feature/production-masters`, HEAD `5f0296e`. **Nothing is committed, pushed or deployed.** The 42 originally staged files are still staged (+5,347 / −50); everything done since is unstaged on top. Protected file `frontend/sap-b1-web/src/native/platform.ts`: untouched.

## Production plan screen (ERPNext-style): sales orders → finished goods → sub-assemblies → raw materials (2026-12-03, latest; uncommitted)

[PRODUCTION_PLAN.md](PRODUCTION_PLAN.md) covers the flow, the rules, the APIs, the hand-off and the limits.

- **Screens:** `/ppc/plans/new` and `/ppc/plans/:id/production`.
- **Migration:** `033_PpcProductionPlanning.sql`. It only adds things and was applied to Dev after a verified backup.
- **On approval:** the plan creates draft portal work orders and draft portal purchase requests. Nothing is sent to SAP.

| Check | Result |
|---|---|
| Backend tests (isolated LocalDB) | **742 passed, 0 failed, 4 skipped** (+5 `PpcProductionPlanTests`) |
| Browser tests `production-plan.spec.ts` (demo host) | **2 passed** |
| Frontend typecheck | **passed** |

## Machine recommendations: sales order → MRP preview → work order → Gantt (2026-12-03; uncommitted)

Rules, scoring formula, APIs, screens and limits: [MACHINE_RECOMMENDATIONS.md](MACHINE_RECOMMENDATIONS.md). Advisory only: nothing reserves capacity, creates a work order or writes to SAP.

| Check | Result |
|---|---|
| Backend tests (isolated LocalDB) | **737 passed, 0 failed, 4 skipped** (+11 `PpcMachineRecommendationTests`) |
| Frontend typecheck and production build | **passed / built** |
| Browser tests (demo host, made-up data) | **28 passed, 0 failed** (+ `machine-recommendations.spec.ts`: SO → preview → manual choice → incompatible refused → recalculate → approve → work order check → Gantt; layout at 1366/1920/390 px) |
| Migration `032_PpcMachineRecommendations.sql` on `SapB1Portal_Dev` | applied after a verified copy-only backup (`SapB1Portal_Dev_pre032_20261203_133101.bak`); run twice (re-run safe); existing row counts unchanged. Additive: 3 tables. Rollback script alongside. |
| Local API | republished and restarted on :5020 |

The work-order preview gained an `advisory` flag, used only by the recommender. With it, a BOM machine under maintenance no longer throws, so the alternatives can be ranked. Work order creation is unchanged.

## Batch selection and batch traceability (2026-12-03; uncommitted)

Rules, screens, APIs and limits: [BATCH_SELECTION.md](BATCH_SELECTION.md). The free-text batch box is replaced everywhere in PPC by one shared batch list, and the server checks every allocation again.

| Check | Result |
|---|---|
| Backend tests (isolated LocalDB) | **726 passed, 0 failed, 4 skipped** (+7 `PpcBatchSelectionTests`) |
| Frontend typecheck and production build | **passed / built** |
| Browser tests (demo host, made-up data) | **26 passed, 0 failed** (+ `batch-selection.spec.ts`: acceptance flow job card → multi-batch transfer → consumption → return → refresh → traceability) |
| Migration `031_PpcBatchSelection.sql` on `SapB1Portal_Dev` | applied after a verified copy-only backup (`SapB1Portal_Dev_pre031_20261203_121913.bak`). Additive: 3 columns and 1 filtered index. Rollback script alongside. |
| Local API | republished and restarted on :5020 |

Purchasing, sales and inventory have no entry screens in the portal (read-only SAP views), so batch selection there needs those modules first.

## MRP and PPC calculation engines (2026-12-03; uncommitted on top of `eedbe0c`)

Formulas, ERPNext sources (v15 commit `377d04a`) and gaps: [PPC_CALCULATION_ENGINES.md](PPC_CALCULATION_ENGINES.md).

| Check | Result |
|---|---|
| Backend tests (isolated LocalDB) | **719 passed, 0 failed, 4 skipped** (+11 `PpcCalculationTests` with fixed expected answers, +1 MRP process loss / maximum order / stored trace, +1 fixed-time operation, costing test extended to labour and overhead rates) |
| Frontend typecheck and production build | **passed / built** |
| Browser tests (demo host, made-up data) | **25 passed, 0 failed** (+ `calculations.spec.ts`: the MRP, costing and Gantt calculation panels show the server's recorded figures) |
| Migration `030_PpcCalculationEngines.sql` on `SapB1Portal_Dev` | applied after a verified copy-only backup (`SapB1Portal_Dev_pre030_20261203_104617.bak`). Additive: 8 columns. Rollback script alongside. |
| Local API | republished and restarted on :5020 |

Behaviour change: open supply due **after** a requirement's date no longer covers it. It is shown as late supply, with a warning.

## MRP Make / Buy / Both and Job Card based material (2026-12-02)

Details, rules, APIs and limitations: [MRP_ITEM_LEVEL_MAKE_BUY_WORKFLOW.md](MRP_ITEM_LEVEL_MAKE_BUY_WORKFLOW.md).

| Check | Result |
|---|---|
| Backend tests (`SAPB1.Api.Tests`, isolated LocalDB) | **701 passed, 0 failed, 4 skipped** (+4 `PpcMrpDecisionTests`, +4 `PpcJobCardMaterialTests`; method C test now transfers to the first card before starting it) |
| Frontend typecheck and production build | **passed / built** |
| Browser tests (demo host, made-up data) | **22 passed, 0 failed** (+ `mrp-makebuy.spec.ts`, `jobcard-material.spec.ts`) |
| Migration `028_PpcMrpItemDecisions.sql` on `SapB1Portal_Dev` | applied after a verified copy-only backup (`SapB1Portal_Dev_pre028_20261202_230049.bak` in the SQL Server backup folder). Additive only: 9 new tables. |
| Local API | republished and restarted; http://localhost:5174/ |

- **Make / Buy / Both per MRP requirement:**
  - The planner decides per requirement: make + buy = net, and only the make quantity is exploded.
  - Decisions go through draft → recalculate → submit → approve, and an approved version is immutable.
  - Every change is audited.
- **Approved Buy:** becomes a **draft Purchase Request**. A purchase manager approves it and converts it into **draft portal Purchase Orders**. No SAP purchase order is created.
- **Approved Make:** becomes a draft Work Order for the make quantity only.
- **Job Card transfer mode:**
  - Work-order-level Transfer, Issue, Consumption and Return are refused by the server (409, with the required message) and hidden on the pages.
  - Job cards transfer, consume and return their own material.
  - A card starts only with its material transferred to it, and a card with manual consumption completes only after consumption is recorded.
  - Backflush runs per card.
- **Demo host:** now also forwards `/api/purchase/portal/*`, so the browser test can run.

## ERPNext-style PPC functionality and UI redesign (2026-12-02)

The ERPNext mapping is in [ERPNext_PPC_FEATURE_MAPPING.md](ERPNext_PPC_FEATURE_MAPPING.md).

| Check | Result |
|---|---|
| Backend tests (`SAPB1.Api.Tests`, isolated LocalDB) | **693 passed, 0 failed, 4 skipped** (687 + 6 manufacturing-method tests; the reports test now also checks the new reports) |
| Frontend typecheck (`tsc -b`) | **passed** |
| Production build (`npm run build`) | **built** |
| Browser tests (Edge, demo host, made-up data) | **20 passed, 0 failed** (18 earlier + `erpnext-ppc.spec.ts` × 2) |
| Migration `027_PpcManufacturingMethods.sql` on `SapB1Portal_Dev` | applied after a verified copy-only backup (`SapB1Portal_Dev_before027_20261202_215221.bak` in the SQL Server backup folder). Re-run is a no-op. All 19 existing work orders keep their defaults. |

### Added in this phase

- **Manufacturing methods A/B/C** (`ManufacturingMethods.cs`, migration 027):
  - Transfer material against the work order or the job card.
  - Skip transfer to WIP.
  - Backflush: Manual, BOM or Transferred.
  - Semi-finished goods per operation.
  - Process loss on the finished goods receipt.
  - Rules are enforced on the server and changes are audited. Backflushed and semi-finished movements reverse with their report.
- **Document pages** for MR, MT, PE, FG, QI, SE and RW (`PpcDocumentPage.tsx`, `GET /api/ppc/documents/{kind}/{id}`), with fields, lines, related documents and activity. Sales order and BOM-code resolvers are included.
- **Shared UI kit** (`features/ppc/kit`):
  - One `StatusBadge`.
  - `DocTable`: document number first, Status second, sort, filter, totals and paging.
  - Clickable document links everywhere (`links.tsx`).
  - Document header, KPI cards, sections, related documents and activity.
  - `CostSummary` (planned / actual / variance; a missing rate is shown as a warning, never as 0).
  - Charts with a table view and click-through.
- **MRP Dashboard** rebuilt: 10 KPIs and 8 charts from `GET /api/ppc/mrp-dashboard`, with 8 filters. Sync and calculation are shown separately. The MRP Runs list reads its filters from the URL. MRP calculation and approval logic are unchanged; only list filters were added.
- **Production Dashboard** rebuilt: 19 KPIs, 9 charts and 8 attention lists, for a chosen period.
- **Work Order**:
  - ERPNext header fields.
  - Manufacturing configuration panel.
  - 12 tabs, with separate Material Transfer and Material Consumption tabs.
  - Semi-finished moves.
  - Process loss on receipt.
- **Job Card**: ERPNext fields and a Costing tab (material at BOM rate, operating cost at workstation hour rate).
- **Lists standardised**, with Status second: work orders, job cards, material requests, transfers, inspections, scrap, rework, receipts, BOMs and MRP runs.
- **Navigation** regrouped into Manufacturing / Masters / MRP / Planning / Production Execution / Quality / Reports. Every link was checked against the routes: 45 paths, 0 missing.
- **Reports**: 27 in the catalogue, covering all 20 named in the brief. Totals rows and CSV export are included. A backend test checks the new reports against the same transactions.
- **Demo host** runs on the real clock. Fixed: browser tests that complete a job card failed after 17:30 IST, because the demo server's clock was pinned to 12:00 UTC.

### Still open

- Subcontracting.
- Workstation groups.
- A company-wide manufacturing settings page.
- The stock movement register (not a document list) keeps its original column order.
- SAP posting remains disabled by design.

## What was run, and the results

| Check | Result |
|---|---|
| Whole backend test project (`SAPB1.Api.Tests`) on the isolated LocalDB instance | **687 passed, 0 failed, 4 skipped** (2026-12-02, after the job card execution phase; the 4 read live production data and are skipped on purpose) |
| PPC backend tests only | **188 passed** (175 earlier + 7 readiness + 6 work order lifecycle tests) |
| Frontend typecheck (`tsc --noEmit`) | **passed** |
| Frontend production build (`vite build`, to a temporary folder) | **built** |
| Browser tests (Playwright, real Microsoft Edge, real screens, real API) | **18 passed, 0 failed** from a clean build and start (2026-12-02: + job card execution and stores approval) |

What "browser tests" means here: the real web app is served by `SAPB1.PpcDemoHost` in **demo mode**: made-up SAP data and temporary tables in the LocalDB instance's `tempdb`, **no SAP connection, no ERPNext, no development or production database**. Playwright opens the app in Edge, signs in and clicks.

## Run it yourself

`SAPB1WebPortal/e2e/run-e2e.ps1` builds the web app (into a temp folder) and the host, starts the host, runs the browser tests and stops it:

```
cd SAPB1WebPortal\e2e
powershell -ExecutionPolicy Bypass -File .\run-e2e.ps1                 # build, start, test, stop
powershell -ExecutionPolicy Bypass -File .\run-e2e.ps1 -KeepRunning    # leave the app running and print the URL
```

The app is at `http://127.0.0.1:5098/preview?key=<key>`; the key is printed when it starts (a new one each start). Backend tests: `$env:PORTAL_TEST_SQL='Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true'; dotnet test SAPB1.Api.Tests`.

Pitfall found: in **Git Bash**, `VITE_API_BASE_URL=/api` is rewritten to `C:/Program Files/Git/api` and the built app then calls a bogus address and shows "Access Denied" everywhere. The script builds from PowerShell, which does not do that.

## What the browser tests actually cover (all passing)

1. **BOM → Work Order → automatic job cards** (`bom-workorder.spec.ts`): create a Portal BOM in the editor (finished item, two components with scrap and rate, two operations with their workstations and a quality flag); save; the costing tab shows; activate (it becomes the default; an active BOM has no Save button); it appears in the list as *Portal*; in the wizard the BOM is chosen for the user, its components and operations are shown, **no routing is asked for**, the review shows the BOM, the operations came from the BOM, the required quantities and the cost; the work order is created; "Generate job cards" makes one per operation and then disappears (no duplicates); after a reload the cards are still there and the server agrees.
2. **Manual job cards and the operation sequence** (`jobcards.spec.ts`): the readiness table shows step 10 *Ready* and step 20 *Waiting for step 10*; a manual card takes its quantity, workstation, planned dates and instructions from the BOM operation, an operator is chosen, and *Add and release* works; a second card is added as a draft; the whole quantity of a step cannot be allocated twice; step 20 cannot start before step 10 has handed units over (the server's message is shown); start, **pause with a reason**, resume, report good and rejected, complete; the time logs are Work / Downtime(reason) / Work; step 20 then becomes ready and finishes; the work order is completed; My Job Cards and Shop Floor load.
3. **Materials, production entry, quality, finished goods, scrap and rework** (`materials-quality.spec.ts`): a transfer beyond what the work order needs is refused with the reason, then saved; an issue beyond WIP is refused, then saved; **consumption is refused while its operation is waiting**; Production Entry shows step readiness and reports step 10 and step 20; consumption then works; a return needs a reason and works; the stock-movement register and material availability pages show the data; a quality template is made in the screen and an inspection is recorded and shown in both lists; finished goods are received once (no second offer), carry the quality status, and `sapStatus` is `NotPosted`; scrap and rework use one pool of rejected units (the third rework unit is refused), a rework order is started and completed, recovered units are good output and are received into stock; the Costing tab shows.
4. **Dashboard and reports** (`insight.spec.ts`): every dashboard tile on screen equals the figure the server counted; every one of the 15 reports opens from the report list; filters; CSV export downloads; a row links to its work order.
5. **Production Gantt** (`insight.spec.ts`): operations and workstation load are drawn; rescheduling to a Sunday is **refused with the reason and nothing is saved**; a valid new date is saved; **drag-and-drop** moves the bar and is saved; the workstation view shows load per day; each change is in the work order's history.

## Production Gantt, drag-and-drop machine allocation and capacity scheduling (2026-12-03)

Workstation and Work Order Gantt with real drag-and-drop (machine change, time move, resize, place unscheduled), server-validated previews and confirmation, machine availability and recommendation, Auto Schedule (7 strategies), maintenance windows with impact confirmation, workstation calendar, PPC Control Tower (13 KPIs, 8 charts) and a full schedule history. Migration `029_PpcProductionScheduling.sql`. Details: [PPC_GANTT_SCHEDULING.md](PPC_GANTT_SCHEDULING.md).

## Job card production execution (2026-12-02)

Everything happens on the job card (`/ppc/job-cards/:id`, tabs Overview, Material Requirements, Material Requests, Material Transfers, Material History, Time Logs, Operation Details, Production History, Audit Trail).

- **Material requirements per card:** the components of the card's operation (a component the BOM gives no operation belongs to the first operation, as in ERPNext; when the work order assigns no component to any operation, every card may draw every component), in proportion to the card's quantity, with what is awaiting approval, approved, transferred, still to request and free at the source.
- **Material requests** (`MR-000001`, tables `PpcJobCardMaterialRequests` / `...Lines`): Draft → Pending Approval → Approved → Partially Fulfilled → Fulfilled, or Rejected (reason required) / Cancelled (reason required; only before anything was transferred). Stores may approve less than requested, line by line. Never more than the card still needs plus its scrap allowance, after what is transferred, awaiting approval or approved, so two requests cannot ask for the same material twice. Idempotent per request key. Stores queue: `/ppc/material-requests`.
- **Transfers from the card** go through the existing transfer engine (`MaterialService.TransferAsync` with a job card scope): always to the work order's WIP warehouse, only the card's components, within the approved request, stock checked per source, idempotent per request key, reversal with a reason (re-opens the request). Batch, serial and bin are checked against SAP's own settings (OITM.ManBtchNum/ManSerNum, OBTN/OBTQ, OSRN/OSRQ, OWHS.BinActivat, OBIN/OIBQ; read only).
- **SAP Inventory Transfer:** `ServiceLayerInventoryTransferPoster` (POST `/StockTransfers` through the existing Service Layer session manager; never SAP tables). Two steps: the portal document is saved first (`SapStatus` Pending), then sent; SAP is first asked by journal memo (`AQ MT-000001`) whether it already made it, so a retry after a timeout never posts twice. A refusal stores SAP's own message (Failed) and can be retried; a reversal of a posted document posts the opposite transfer (`... REV`) or changes nothing. DocEntry/DocNum are stored and shown. **It is OFF**: it needs `Ppc:SapPosting:InventoryTransfers` with `Enabled=true`, the company in `Companies`, `AuthorizedBy` filled in, a Service Layer URL for the company and `SapServiceLayerCredentials:{Code}`. None of that exists on this laptop (no Service Layer is installed or listening on 50000/50001, no credentials), so every transfer says **Portal only – not posted to SAP**. Tested only against a fake Service Layer.
- **Start / Pause / Resume / Complete:** pause now requires a reason (dialog with common reasons); completion goes through a form (completed, rejected, scrap ≤ rejected, rejection reason required when anything is rejected, actual start/end, operator, remarks) that stores the last report and completes the card in one transaction, idempotent per key; quality-check and quantity rules as before.
- **Dashboard** on Job Cards: counts per status, overdue, requests to approve, approved awaiting transfer; filters by status, workstation, operator, work order and date range.
- **Roles** (module PPC; grant in the role screen): Production Operator = View + Operate (own cards: request, start, pause, complete); Production Supervisor = View/Create/Edit/Operate, with page rule `material-transfers` Create denied; Store Manager = View/Create/Approve with work order, MRP and planning pages denied (approves on page `material-requests`, transfers on page `material-transfers`); Production Manager = all production rights; Administrator = everything.
- Migration **026** (+ rollback; additive) — applied to **SapB1Portal_Dev only**, after backup `SapB1Portal_Dev_before_026_20261202_165421.bak`.
- Tests: `PpcJobCardExecutionTests` (8), browser `jobcard-execution.spec.ts` (2); `jobcard-detail.spec.ts` updated for the pause and completion dialogs.

## Local development against real SAP data (2026-12-02)

- **Environment found (read only):** SQL Server default instance on this laptop (server SAI). Portal database **SapB1Portal_Dev** (the development copy, created 2026-12-01; had migrations 015-019 and development data: 14 work orders, 3 plans). SAP company **VIPRA** = database **Vipra** (Tint Tech Coatings Private Limited; a local SAP B1 installation, company data restored 2026-11-03; 1,774 sales orders, 65 open, 630 production BOMs, 7 warehouses). The existing integration reads it through `CompanyConnectionStrings:VIPRA` (user secrets); no second integration was made.
- **Migrations:** backup `SapB1Portal_Dev_before_020-025_20261202_152609.bak` (COPY_ONLY, CHECKSUM, verified) in the SQL Server backup folder; 020-025 reviewed (all additive: new tables, nullable or defaulted columns, one CHECK widened to allow Closed) and applied to **SapB1Portal_Dev only**. Note: run them with `sqlcmd -I` (021's filtered indexes need QUOTED_IDENTIFIER ON). Existing rows untouched (14 work orders still there). SapB1Portal and the SAP company databases were not changed.
- **Modes:** `App:Mode` = `Preview` (the made-up preview host), `LocalDevelopment`, `Production`. `GET /api/ppc/environment` gives the mode, the portal database and server, the SAP company and database (names only, never connection strings), SAP and portal reachability, missing PPC migrations, the SAP posting state and work order counts. Every page shows **LOCAL DEVELOPMENT — REAL SAP DATA — NO SAP POSTING** in LocalDevelopment; System Status has an Environment section.
- **Running locally:** the API on http://localhost:5020 (published from the current code; `start-api.ps1` sets `App__Mode=LocalDevelopment` and points the portal at SapB1Portal_Dev) and the web app on **http://localhost:5174** (Vite, proxies /api). Sign-in uses the portal account; company VIPRA.
- **Real data the sync will read** (same rules, checked read-only with SQL): 8 open sales orders within the 60-day look-back (15 open lines: 9 Make, 6 Buy in SAP's item master; 11 lines with a production BOM).
- **Not done here, needs you:** (1) signing in (I do not have the portal password and do not mint tokens) and pressing "Read sales orders now"; (2) the automatic background sync needs a dedicated read-only SQL login in `Notifications:SapReadConnectionStrings:VIPRA` (the application login is refused by design), so until then synchronisation is manual; (3) choosing a clearly marked test sales order before any work order is released, transferred or reported against real orders.

## Material Transfer for Manufacture (2026-12-02)

- **Transfer documents** (`MT-000001`…, table `PpcMaterialTransfers`, migration **025** + rollback, not applied to any real database): one document moves several components of a released or running work order to its WIP warehouse, in one transaction, once per request key (a double click or retry returns the same document). Each line is an ordinary Transfer movement (`PpcMaterialMovements.TransferId`), so caps, stock, issue, consumption, return, readiness and costing work as before; transfer is never consumption.
- **Rules:** a line may not exceed what is still pending (required − transferred + returned) unless the user has Approve on work orders and gives a reason, and never beyond the scrap allowance. Stock is checked per line at its own source warehouse (several warehouses per component allowed); two lines from one warehouse share its stock. Short stock fails the whole document unless the user explicitly confirms "transfer available components only", and the skipped components are stored and shown.
- **Reversal:** the whole document with a mandatory reason; every line is reversed, portal stock and the work order's transferred quantities go back; refused while its material has been issued or used. A single line of a document cannot be reversed alone.
- **Screens:** `/ppc/work-orders/:id/transfer` (header: work order, product, planned quantity, WIP warehouse, date, reference, remarks; component table with required, transferred, pending, in WIP, consumed, source warehouse per line, available, readiness, quantity, UOM, batch; **Transfer All** with a summary and confirmation; partial and single-component transfer; history with details and reversal); company-wide **Transfer Documents** (`/ppc/material-transfers`); "Material Transfer" on the work order header, **Transfer All / Partial Transfer** on the Material Issue & Consumption tab, transfer readiness (% in WIP, fully / partly / not transferred) on the Overview, and Consumed / Remaining / Material Transfer on BOM Components. Every document says **Portal only – not posted to SAP**.
- Tests: `PpcMaterialTransferTests` (4: transfer all with short stock refused then skipped on confirmation, several source warehouses, duplicate submission, excess approval and cap, reversal rules, consumption and return after transfer, cancellation blocked by WIP stock, unauthorised users, draft work orders); browser `material-transfer.spec.ts`.
- Results: whole backend **677 passed, 0 failed, 4 skipped**; browser **16/16 passed**; typecheck and build clean.

## Fix: blank work order Overview tab (2026-12-02)

- **Cause:** the Overview tab rendered only the operation-readiness table, and that component returned nothing while loading, on an API error (the error was swallowed) and when the work order has no operations. MRP-generated work orders from a SAP BOM without operations (direct execution, e.g. WO-000001 in the preview) therefore showed an empty tab.
- **Fix:** a real Overview (`execution/WorkOrderOverview.tsx`) built from the work order and the existing APIs (material readiness, costing, history, material movements): header with quantities and progress; production information (plan, sales order, customer, MRP and version, BOM, warehouse, planner, priority, planned and actual start/completion); operations summary (total, pending, in progress, completed, delayed); materials summary (components, available, short, issued, consumed, still to consume); cost summary with N/A where no data exists; recent activity (history, movements, production reports, user and time); links to the other tabs. Each section loads, fails and shows "empty" on its own. The readiness table now shows its error instead of hiding it.
- Tested in the browser (`workorder-module.spec.ts`): draft, released, partially completed, completed, on hold and cancelled work orders, manual and MRP-generated; links open the other tabs; every other tab still passes its own specs. Visually checked on WO-000001 (draft, from MRP) and WO-000002 (released) in a fresh preview.
- Results after the fix: browser 15/15 passed; PPC backend 188/188 passed; typecheck and build clean (no backend code changed by this fix; full backend suite before it: 673 passed, 4 skipped).

## Production readiness and the work order module (2026-12-02, fourth increment)

- **Automatic MRP background service** (`MrpSyncWorker`, `MrpSyncCoordinator`): a .NET hosted service, off unless `Mrp:Sync:Enabled` is true; `IntervalSeconds` (default 300), `LookbackDays` (60), `MaxBackoffSeconds` (3600), optional `Companies`. Reads SAP through the dedicated read-only login `Notifications:SapReadConnectionStrings:{Code}` (same rule as the notification worker) with every statement checked to be a single SELECT; builds the existing MRP services around it (no second engine). One run at a time per company (in-process lock + database application lock, also against manual runs); every run logged in `PpcMrpSyncRuns`; failures back off exponentially; stops cleanly on shutdown. Status: `GET /api/ppc/mrp-runs/sync-status`; manual run and "retry failed events" need Edit on MRP. The preview runs the real service every 10 s.
- **Finite capacity scheduling** (`FiniteScheduler`): 15-minute slots per workstation from its shifts (several per workstation, start/end times, breaks), working days, holidays, shutdowns and maintenance, and parallel capacity; existing reservations counted; operations placed after the step they depend on; may split across non-working or fully booked time; delivery risk against the due date. A preview (`GET /work-orders/{id}/schedule`) reserves nothing; `POST` confirms and reserves (PPC Edit), keeps original dates, records every change with reason/user/time (`PpcScheduleRevisions`); rescheduling needs a reason; started operations are kept; actual dates come from job card time logs and are never written. The Gantt drag keeps a reservation only if capacity allows. Capacity Planning page (`/ppc/capacity`): workstation-lane Gantt, conflicts (overbooked, reserved outside working time), shifts/capabilities/parallel settings. Machine recommendations now use this free capacity and listed capabilities.
- **Roles**: MRP Approver, Production Planner, Purchase Manager, Production Supervisor, MRP Viewer as module grants + page rules; checked on the server and hidden in the screens; preview sessions per role (`/preview?key=…&role=Supervisor`).
- **System Status** (`/ppc/system-status`): sync health and history, events waiting/failed, MRP calculations pending/failed, approvals pending, approved MRPs with work orders missing (retry hand-off), capacity conflicts, retry actions for authorised users.
- **Work order module**: list with source (MRP/version, sales order, plan), BOM, dates, warehouse, priority, planner, created; server filters (work order, sales order, product, BOM, warehouse, planner, start date range, status); CSV export; duplicate (manual work orders only). Detail page with tabs Overview, BOM Components (readiness against SAP stock, committed, open purchase orders, portal holds; CSV; controlled changes), Operations & Routing (schedule, machines), Job Cards, Material Issue & Consumption, Production Entries (reports, finished goods), Quality Inspection, Scrap & Rework, Costing (planned vs actual), Documents (related records), Audit History. Status Closed after Completed; "partially completed" shown. "Release and make job cards" makes one draft card per operation once. Material changes: free on a draft, after release only with Approve on work orders and a reason, never below what was transferred; kept in `PpcWorkOrderAmendments`; the saved BOM copy is not changed. Priority (Low/Normal/High/Urgent) and planner on each work order (the MRP's planner on handed-over ones).
- Migrations **`023_PpcCapacityScheduling.sql`** and **`024_PpcWorkOrderLifecycle.sql`** (+ rollbacks). **Not applied to any real database.**

## Sales-order MRP and the hand-off to PPC (2026-12-02, third increment)

Two separate stages with their own statuses, permissions, screens and history: **MRP** decides what is made and bought (approval authorises it and starts nothing); **PPC** executes approved work.

- **Automatic trigger** (`MrpService.SyncAsync`, `POST /api/ppc/mrp-runs/sync`): reads submitted SAP sales orders (ORDR only; SAP keeps drafts in ODRF, which is never read). A new order gets an MRP document and version 1; a changed order gets a new version whose reason lists the changed lines; a cancelled order is flagged, with an exception naming any work orders made from it, which are **not deleted**. Each order state (a fingerprint of header and lines) is handled once: running again, or twice at once, creates nothing new (unique event table and the company lock). A failure is recorded and retried, at most five times. In the preview a background loop runs it every 10 s. **In a real installation nothing schedules it yet** (see limitations).
- **Item planning** (`/ppc/item-planning`): Manufacture / Purchase / Subcontract / Non-Planning, planning on or off, default portal BOM, default warehouse, lead time, safety stock, minimum order quantity, order multiple, preferred supplier. Without a setting, SAP's procurement method is used; with neither, the item is **Unclassified** and blocks approval. Items are never classified by name. A bought item is never exploded, even if it has a BOM.
- **Calculation**: the existing engine (`PpcEngine`) does the netting (stock, stock committed to other orders, open purchase orders, open SAP production orders, multi-level BOMs, cycles refused). The MRP feeds it the portal settings, portal BOMs (scrap applied) and open portal work orders of other MRPs as production supply, then applies minimum order quantity and order multiple. Blocking exceptions: missing or unusable BOM, unclassified item, missing warehouse, calculation error, cancelled sales order. Warnings: delivery risk, late supply, non-planning lines.
- **MRP Preview** (`/ppc/mrp-runs/:id`): version selector; a separate "MRP decision" panel (Recalculate, Return for correction, Reject, Approve, with the blockers listed); summary tiles; tabs Overview, Sales Order Demand, Production Requirements, Purchase Requirements, Material Requirements (with the parent each component is for), BOM Explosion (expandable), Stock Availability, Exceptions, Versions (with compare), Audit History. The planner edits proposed quantity or warehouse, or excludes a line with a reason, only on an open version.
- **Approval**: needs Approve on the `mrp-runs` page, checked on the server; records user, role, time and comment; a stale copy is refused; blocking exceptions stop it. An approved version is never edited: recalculating makes a new version and keeps the old one (Superseded, "was approved" kept).
- **Notifications**: when a version enters review, every user whose role may approve MRP gets an in-app notification (MRP Dashboard, unread count, link to the preview). Read status is separate from the MRP status.
- **Hand-off on approval**: one production plan (status Approved, linked to the MRP and version, unique per version) for what must be manufactured beyond what earlier approved versions already handed over; draft work orders for it (job card mode, or direct when the BOM has no operations), each carrying the MRP, version, sales order, customer and approved quantity, with the BOM copy the MRP used; approved purchase proposals in the existing proposal list for purchasing. **Nothing is released, issued, reserved or ordered, and nothing goes to SAP.** Repeating it creates nothing new.
- **PPC boundary**: a work order from an MRP is released only if its MRP version was approved and the sales order is not cancelled. Its quantity cannot be changed in PPC, and its plan cannot be reopened. A change goes through an **MRP revision request** (button on the work order), applied by the planner's recalculation and decided by the approver; only the extra quantity gets a new work order.
- **Machine recommendation** (work order page): ranks the machines that fit each operation (the operation's workstation, its default, the same workstation type; from the masters only) by completion, load, due date and cost, with plain reasons. The scoring is adapted from the reference repository's `recommend.py` (MIT, attributed in `MachineRecommender.cs`). Showing it reserves nothing; "Use" moves the operation and its open job cards, with a reason in the history.
- **Reference repository** `saimore1234/Prodcution-Plan-Control` was cloned to a temporary folder and read (trigger, approval, recommendation). Only the scoring was adapted; no Frappe code was copied.
- Migration **`db/022_PpcMrpWorkflow.sql`** (+ rollback). **Not applied to any real database.**
- Tests: `PpcMrpWorkflowTests` (7 tests: trigger once, classification, multi-level BOM, stock and supply, notifications, permissions, blockers, approval and hand-off once, PPC cannot change approved demand, revision to a new version, amendment, cancellation, machines, item planning, SAP only read); browser `mrp.spec.ts` (sales order submitted, automatic MRP, notification, preview tabs, edit, recalculate, approve, hand-off, the work order shows its MRP, a quantity change is refused, the cancellation is flagged) and item planning.

## Added 2026-12-02 (second increment)

- **BOM → Create ▼ → Work Order** on the BOM screen. Enabled only for an active BOM that is valid today, has components, has no unsaved changes, and only for a user who may create work orders; otherwise the menu shows the exact reason. It opens the work order wizard at the quantity step with the BOM, item, components and operations already loaded. A live table shows the required materials and material cost for the quantity typed. The server still refuses a work order from a BOM that is not active. Tested in `bom-create-order.spec.ts`.
- **Job Card screen** (`/ppc/job-cards/:id`, opened from every job card number): breadcrumb, status, a running clock from the real time log, large Start / Pause (with reason) / Resume / Complete / Report production buttons shown only when valid, a "waiting for step N" block, Assign operator (Release is disabled until there is one), quantity tiles, and tabs: Details, Operation & Workstation, Raw Materials, Time Logs, More Information (instructions, pause reasons, history). Usable on a phone-width screen. Tested in `jobcard-detail.spec.ts`.
- Fixed see-through pop-ups (a non-existent colour class) in the Create menu, the item picker and the Gantt header.
- `e2e/shots.mjs` saves screenshots of the main screens for a visual check (`node shots.mjs <key>` while the host runs).

## What exists now (all of it traced UI → API → backend → database, and exercised by a test that ran)

- **Portal BOM** (`Bom/BomService.cs`, migration 020, `PpcBomList`, `PpcBomEditor`): SAP BOMs are read-only; Portal BOMs are created, edited (draft only), versioned, activated (validated), defaulted, deactivated, archived, deleted (draft), duplicated (also from a SAP BOM, which copies it into the portal and never touches SAP), costed, multi-level exploded (cycles refused), audited. The BOM list is newest first.
- **BOM-driven work order**: the wizard loads components, operations, workstations, setup and run time, instructions and quality flags from the chosen BOM, with a routing only if the BOM has no operations; one saved, immutable BOM snapshot per work order.
- **Job cards**: automatic generation (all or nothing, no duplicates, operator suggested from assignments, dates and instructions copied) and manual creation (operation, workstation, operator, quantity, planned dates, instructions, save or save-and-release); operator assignment enforced; real time logs; `PPC.Operate` for operators who may run only their own cards; My Job Cards.
- **Readiness**: an operation is *Ready* only when the step before has handed over good units. This stops a card starting, stops **material consumption** for that operation, and a work order cannot be **completed while issued material is unused**. Shown on the work order and on Production Entry.
- **Materials**: transfer, issue, consumption, return with per-material rules, stock-aware transfers, reversals; per-type register pages; stock movement; material availability (SAP stock net of what the portal holds); progress per work order.
- **Production and finished goods**: production entry; reports with request keys and reversal; finished goods receipt per production report or recovered rework (once each); cost from the saved BOM copy.
- **Quality, scrap, rework**: templates, inspections (result computed by the server), enforcement on quality-check steps, scrap (product and material), rework orders, one shared pool of rejected units.
- **Scheduling**: `ScheduleService`: workstation load from the calendar, capacity-checked rescheduling (working days, step order, capacity), Gantt for work orders and operations with drag-and-drop and a workstation view.
- **Dashboard and reports**: `ReportService`: Production Dashboard and 15 reports read from saved records.
- **SAP boundary**: `IStockPostingAdapter`. **The registered adapter posts nothing** (`PortalLedgerOnlyAdapter`); every movement, receipt and scrap row carries `SapStatus = NotPosted`. A simulated adapter is used in tests and proves that an adapter failure undoes the whole portal change. **No SAP transaction is posted.** A real adapter needs an authorized test company (see the plan document).

## Database changes

`db/020_PpcPortalBom.sql` and `db/021_PpcMaterialsQuality.sql` (+ rollbacks). 021 now also adds planned start, planned end and instructions to `PpcJobCards`. **They have not been applied to any real database**; only to temporary tables in tests. A database administrator must run them (after a backup) before the portal is pointed at a real database.

## Known limitations (honest list)

- **Automatic MRP in a real installation** needs `Mrp:Sync:Enabled=true` and the read-only SAP connection `Notifications:SapReadConnectionStrings:{Code}`; without them it stays manual (the System Status page says which).
- Work orders: no UOM conversion (inventory UOM only); labour cost and rework cost are shown as not available (no rates kept); operations are edited through the BOM, not on the work order (queue/wait columns exist but are not yet edited); no file attachments; job cards generated on a draft stay drafts that cannot run until the work order is released.
- Finite scheduling is per 15-minute slot, splits operations across unavailable time, and does not model operator capacity.
- MRP: one MRP per sales order; orders competing for stock follow SAP's committed quantities (earlier commitments first), not a portal allocation table. Work orders already made are never reduced or cancelled automatically when a later version approves less; the MRP shows a warning to reconcile them.
- The MRP approve right is the PPC module's Approve on the `mrp-runs` page; grant it in the role screen. The approver list reads `dbo.Users / UserRoles / Roles`.
- Machine recommendation ranks on the finite scheduler's free capacity; choosing a machine reserves nothing until the schedule is confirmed.

- **SAP posting is off.** No stock is moved in SAP by any button. Job card transfers have a real Service Layer Inventory Transfer path, switched off until a Service Layer, credentials and an explicit authorisation for a named company exist. Material and finished-goods rows are portal ledger records.
- `PPC.Operate` must be granted to roles in the role screen (no permission catalog was found in code to seed it).
- Operator-role screens were tested through the API (`PpcShopFloorTests`), not in the browser (the preview signs in as an administrator).
- Rework orders have no operations, materials or job cards of their own.
- Capacity is an estimate: planned hours spread evenly over a workstation's working days.
- MRP and the BOM explorer still use the planning engine's own BOM reading; they do not yet read Portal BOMs.
- Not built: subcontracting, workstation groups, manufacturing settings, per-company work order numbers, company-scoped user list, frontend unit tests (the browser tests are the frontend tests).
- The project's own `npm run build` (`tsc -b && vite build`) was not run because it rewrites tracked files (`tsconfig.tsbuildinfo`, `dist`); the typecheck and an equivalent `vite build` to a temp folder were.
- The plan document `NEXT_PHASE_IMPLEMENTATION_PLAN.md` was written before this work; where it says a screen is missing, this file is newer.
