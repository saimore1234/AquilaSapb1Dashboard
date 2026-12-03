# Aquila manufacturing: next phase implementation plan

Branch `feature/production-masters`, HEAD `5f0296e`. Nothing is committed, pushed or deployed. Protected file `src/native/platform.ts` is untouched.

## 0. How this was written, and what it cannot claim

- It is based only on Aquila's own source, migrations and tests as they are now. **I did not audit the colleague's ERPNextCompanyPortal and have no findings from it**; the audit you refer to is not part of this session. Nothing here relies on it.
- A feature is called **complete** only if its UI, API, backend and persistence are all traced **and** a test I ran exercised it. By that rule **no feature is complete end to end yet**: the backend of most features is verified by API tests, and almost none of the new screens has been opened in a browser.
- Before this audit request arrived, this session had already changed the application (see section 11). I stopped changing the application when the request arrived. This file is the only thing written since.
- Terms: **Verified** = a test I ran passed. **Typechecked** = `tsc --noEmit` passed, never run in a browser. **Not built** = does not exist.

## 1. Existing backend services (all under `SAPB1WebPortal/backend/SAPB1.Api/Services/Ppc/`)

| Service | File | What it does today | Verified by |
|---|---|---|---|
| Planning engine, explorer, SAP reads | `PpcEngine.cs`, `PpcExplorer.cs`, `PpcSapData.cs`, `PpcService.cs` | demand, MRP netting and multi-level explosion, BOM tree, inventory, supply; read-only SAP guard (`PpcReadOnlyGuard`) | `PpcEngineTests`, `PpcApiTests`, `PpcRealDataRuleTests` |
| Plans and proposals | `PpcPlanStore.cs`, `PpcProposals.cs` | plan states, over-planning refusal, MRP proposals, company lock `PpcLock` | `PpcApiTests`, `PpcProposalTests` |
| Masters | `Masters/MasterStore.cs`, `MasterDefinitions.cs`, `CalendarService.cs` | departments, shifts, workstations, operations, operator assignments, calendar, availability | `PpcMasterTests` |
| Routings | `Masters/RoutingService.cs` | versioned routings, copy, activate | `PpcMasterTests` |
| **BOM (one service, two owners)** | `Bom/BomService.cs` | SAP BOMs read-only; Portal BOMs created, versioned, activated, defaulted, archived, costed, multi-level exploded; snapshot helpers | `PpcBomTests` (5) |
| **Work orders, job cards, production reports** | `Execution/ExecutionService.cs` | preview and save from the BOM service, BOM-driven operations, immutable BOM snapshot, status moves, job cards (create, edit, auto-generate, start, pause, resume, complete), time logs, `Operate` ownership, reports with request keys and reversal | `PpcExecutionTests`, `PpcShopFloorTests` |
| **Materials and finished goods** | `Execution/MaterialService.cs` | transfer, issue, consumption, return with per-material invariants, stock-aware transfer, reversals, FG receipts per report or rework, SAP adapter boundary `IStockPostingAdapter` (default posts nothing) | `PpcMaterialTests` (8) |
| **Quality** | `Execution/QualityService.cs` | templates, server-computed inspections, enforcement hook (`LatestForOperationAsync`) | `PpcQualityTests` |
| **Scrap and rework** | `Execution/ScrapReworkService.cs` | one rejected-unit pool, scrap (product and material), rework orders, recovered units counted as good | `PpcQualityTests` |

Last full run: **163 PPC tests passed** on the isolated LocalDB instance (`(localdb)\MSSQLLocalDB`, global temp tables in `tempdb`, no persistent database, no SAP connection). Counts per file are in `IMPLEMENTATION_STATUS.md`.

## 2. Existing database tables (portal database; none applied to `SapB1Portal_Dev`)

| Migration | Tables / columns | Status |
|---|---|---|
| 015 `Ppc` | `PpcPlans`, `PpcPlanLines`, `PpcPlanHistory` | in earlier work |
| 016 `PpcMrpProposals` | `PpcMrpRuns`, `PpcMrpProposals` | in earlier work |
| 017 `PpcMasters` | `PpcDepartments`, `PpcShifts`, `PpcWorkstations`, `PpcOperations`, `PpcOperators`, `PpcCalendarExceptions`, `PpcWorkingWeek`, `PpcRoutings`, `PpcRoutingOperations`, `PpcMasterAudit` | staged |
| 018 `PpcExecution` | `PpcWorkOrders`, `PpcWorkOrderMaterials`, `PpcWorkOrderOperations`, `PpcJobCards`, `PpcProductionReports` | staged |
| 019 `PpcWorkOrderPlanning` | optional plan, warehouses, planned dates, report reversal columns | staged |
| **020** `PpcPortalBom` (new, **not in your list; it exists**) | `PpcBoms`, `PpcBomItems`, `PpcBomOperations`; BOM snapshot columns on work orders; scrap, rate, batch, hour rate, dependency columns | new, unstaged |
| **021** `PpcMaterialsQuality` (new) | `PpcMaterialMovements`, `PpcFinishedGoodsReceipts`, `PpcJobCardTimeLogs`, `PpcQualityTemplates/Params/Inspections/Results`, `PpcScrapEntries`, `PpcReworkOrders`, `Shift` on reports | new, unstaged |

Each has a rollback script. They are run by hand by a database administrator after a backup. **Applying them to any non-test database needs your approval.**

## 3. Existing API endpoints (route prefix `api/ppc`)

- **Planning (`PpcController`)**: dashboard, orders, demand, items, item-groups, warehouses, boms, boms/tree, inventory, supply/purchase, supply/production, plans (CRUD, status), mrp/run, runs, proposals, gantt (plan lines).
- **Masters**: `departments|shifts|workstations|operations|operators|calendar` (list, get, history, create, update, status, delete), calendar/week, workstations/{id}/availability and /summary, operators/users; `routings` (CRUD, copy, status, history).
- **BOM (`PpcBomController`, new)**: list, for-item, portal/{id}, portal/{id}/history, portal/{code}/versions, {source}/{code}, {source}/{code}/costing, create, update, status, default, new-version, duplicate, delete.
- **Work orders**: list, plan-lines, **routing-options**, get, history, create, update, status, delete, preview, **{id}/preview**, **{id}/bom**, **{id}/job-cards/generate**, reports, report reversal.
- **Materials (new)**: `work-orders/{id}/materials`, `/movements` (+reverse), `/receipts` (+reverse); registers `GET /movements`, `GET /receipts`.
- **Quality, scrap, rework (new)**: `work-orders/{id}/quality`, `/scrap` (+reverse), `/rework`, `/rework/{rid}/status`; `quality/templates` (CRUD, status), `quality/inspections`, `work-orders/{id}/inspections`; registers `GET /scrap`, `GET /rework`.
- **Job cards**: list (`mine=true`), get, history, **time-logs**, create, update, status, reports.

## 4. Existing frontend pages (`src/features/ppc/pages/`)

Traced to a route in `App.tsx` and a navigation entry:

| Page | State |
|---|---|
| Dashboard, Demand, Plans, Plan detail, MRP, Proposals, Supply, Items, BOM Explorer (`PpcBoms`), Inventory, SAP Orders, Gantt (plan lines) | earlier work; not re-audited here |
| Masters pages (operations, workstations, departments, shifts, operators, calendar), Routings, Routing detail | earlier work |
| Work Orders list, **Wizard**, **Detail**, Job Cards, Shop Floor | earlier work, **wizard and detail changed in this session** |
| **Bill of Materials list** `PpcBomList` | new, **typechecked only** |
| **Portal BOM editor** `PpcBomEditor` (8 tabs) | new, **typechecked only** |
| **Work order panels** `execution/panels.tsx` (Materials, Finished goods, Quality, Scrap & rework, Costing tabs inside the detail page) | new, **typechecked only** |

## 5. Missing UI pages and missing API connections

### 5.1 Navigation items in the master command that have **no page**

| Item | Backend that already exists (reuse) | Missing |
|---|---|---|
| Material Transfer / Issue / Consumption / Return pages | `GET /movements?type=`, `POST work-orders/{id}/movements` | register pages per type with filters, "new movement" starting from a work order picker (today they exist only as a form inside one work order) |
| Stock Movement | `GET /movements` | one register page, drill-down to the work order |
| Material Availability | `GET /inventory` (OITW), per-material progress | a page that joins open work order requirements with SAP availability, net of portal-held transfers (the net logic exists inside `MaterialService.AvailableAsync`, not exposed) |
| Finished Goods Receipt register | `GET /receipts` | page |
| Quality Inspection Template (master) | `quality/templates` CRUD | page |
| Quality Inspection / Results / Rejected Materials / Quality Reports | `quality/inspections`, `work-orders/{id}/quality` | registers and report page; "rejected materials" has no definition yet (Incoming inspections that failed?) |
| Scrap Entry / Scrap Report | `GET /scrap`, `POST scrap` | pages |
| Rework Orders / Rework Report | `GET /rework`, rework endpoints | page |
| My Job Cards | `GET job-cards?mine=true` (done) | page (the operator's own list with start / pause / resume / report) |
| Production Entry | `POST reports`, job card reports | a focused entry screen |
| Workstation Group, Manufacturing Settings | none | tables + endpoints + pages |
| Capacity Planning, Operation Scheduling, Workstation Schedule | calendar availability, work order planned dates | capacity model, persisted operation schedule, conflict detection |
| Production Gantt for work orders, operations, job cards | plan-line Gantt only | backend + page |
| Subcontracting (4 pages) | none | tables, services, adapter, pages |
| Manufacturing reports (the 15 listed) | CSV exports for plans, SAP orders, MRP, proposals, BOM | none exist for work orders, job cards, production, materials, quality |
| Dashboard additions | SAP production order counts only | portal work orders, job cards, shortages, downtime, rejection |

### 5.2 Backend gaps (logic that does not exist yet)

1. **Pending-operation readiness checks (requested)**. Today: a job card cannot start unless the step before handed over good units, and reports are capped by upstream good quantity. **Not built:** (a) refusing material consumption or issue for an operation whose predecessor operation (`DependsOnSeq`, or sequence order) has no completed or reported quantity; (b) refusing work order completion while material is issued but unconsumed, or while a mandatory operation has pending units without a reason (the second part exists; the first does not); (c) a readiness read model (`operation → ready / blocked because ...`) so screens can show it. Needs no migration.
2. Per-company work order numbering (numbers are `WO-{Id}` from one identity column) and company-scoped user list (portal `Users` has no company column; needs a user-to-company mapping decision).
3. Narrowing the company-wide write lock (`PpcLock`) to per-work-order locks where safe.
4. Rework has no operations, materials or job cards of its own.
5. Capacity-aware scheduling: the estimate ignores other work on a workstation; no conflict detection; no persisted per-operation schedule edits.
6. MRP / planning use SAP BOMs only: portal BOMs are not yet read by the planning engine, so a plan and a work order can disagree about the BOM.
7. The explorer tree (`/boms/tree`) still uses the planning engine, not `BomService`. It reads the same SAP rows with the same item-line filter, but it is a separate code path.
8. Reports and dashboard queries (none for portal data).
9. Real SAP posting adapter (section 8).

## 6. Reusable functionality (do not rebuild)

`BomService` (list, choices, resolve, explode, costing, snapshot); `ExecutionService` (work order, job card and report rules, time logs, ownership); `MaterialService.ProgressAsync` and `Verify` (the single place material invariants live); `QualityService.LatestForOperationAsync`; `ScrapReworkService.PoolAsync`; `CalendarService.AvailabilityAsync` (capacity input); `MasterDb.LogAsync` (audit); `PpcLock`; request-key idempotency pattern; the `RoleAccess` permission checks (`Operate` action added); shared UI helpers (`useLoad`, `Field`, `Note`, `PageHeader`, `StatusPill`, `Pagination`, `DataGrid`); the existing `SAPB1.PpcDemoHost` demo mode for browser tests; `PpcApi` fixture for API tests.

## 7. Dependencies that actually constrain the order

1. Screens depend on migrations 020 and 021 being applied to whichever database the portal runs against. **They are not applied anywhere except throw-away temp tables.**
2. The `PPC.Operate` permission action must be granted to roles in the portal's role screen; I found no permission catalog in code to seed it.
3. Material pages depend on the work order having a WIP warehouse; the wizard offers it but does not require it.
4. Capacity and Gantt depend on a decision: per-operation schedule persistence (new columns exist: `PlannedStart/End` on `PpcWorkOrderOperations`; no endpoint edits them).
5. SAP posting depends on explicit approval and a confirmed SAP test company (section 8).
6. Browser tests depend on the demo host building and on the web app building; see section 9.

## 8. SAP integration requirements

**What exists:** one boundary, `IStockPostingAdapter`, with a default that posts nothing (rows say `NotPosted`), and a simulated adapter used only in tests. If an adapter throws, the whole portal change rolls back (tested). Reads from SAP use `OITT, ITT1, OITM, OITW, OWHS` only.

**What I have not reviewed:** the repository also contains Service Layer / purchase write interfaces (`IPurchaseWriteInterfaces`, `CompanyRegistry`, `ISapB1Service`). I confirmed they exist but did not read how they connect, authenticate or handle failure. **First task of the SAP phase is to read them and decide whether to reuse that transport.**

**Proposed mapping, for approval (nothing implemented):**

| Portal event | SAP business object (Service Layer) | Notes |
|---|---|---|
| Material transfer, return | `StockTransfers` | warehouses must exist; batch and serial lines need `BatchNumbers` / `SerialNumbers` |
| Material consumption, material scrap | `InventoryGenExits` (goods issue) | account / cost centre per company policy needed |
| Finished goods receipt, rework receipt | `InventoryGenEntries` (goods receipt) | price from the saved BOM cost, or SAP default |
| Reversals | the opposite document, not a cancel | keep both `SapDocRef`s |
| Work orders | **Open decision:** keep portal-only, or create SAP `ProductionOrders` and book against them | changes the whole flow; needs your decision before any code |

Requirements before any live posting: your explicit approval; a named SAP **test company**; a technical user with only the rights needed; idempotency (store the SAP document key in `SapDocRef`, send the portal request key in a user field so a retry cannot post twice); failure handling already in place (roll back the portal change); a reconciliation view of rows still `NotPosted`; tests against the test company only. **I will not post anything to a live company.**

## 9. Test requirements

Done and running: 163 PPC API tests on LocalDB.

To add:
- API: readiness checks (section 5.2.1); material availability endpoint; reports; capacity conflicts; per-company numbering.
- **Browser tests**: a Playwright project exists at `SAPB1WebPortal/e2e` (package, config using the installed Edge, dependencies installed). **It has no specs and has never been run.** It is meant to run against `SAPB1.PpcDemoHost` in demo mode (made-up data, temp tables, no SAP). Two edits made to support it are **unverified**: the demo seed now names its `OITM` columns (so the added `AvgPrice` column does not break it) and adds warehouse W2; the wizard's first step now lists items from the unified BOM list.
- Planned specs: portal BOM create → activate → work order (BOM operations appear, no routing chosen) → auto job cards → reload; materials transfer/issue/consume with an over-transfer error; production → finished goods receipt; inspection pass; scrap and rework pool.
- Frontend unit tests: none exist; add a runner (Vitest) only if you want them.
- Never point `PORTAL_TEST_SQL` at `SapB1Portal_Dev` or production.

## 10. Prioritized plan

Each phase ends with its tests run and `IMPLEMENTATION_STATUS.md` updated. Phase 1 is where unverified work becomes verified.

| # | Phase | Work | Needs from you |
|---|---|---|---|
| 1 | **Prove what exists** | write and run the browser specs for the BOM editor, wizard, job card generation and the work order panels; fix what they show; run the full PPC suite again | nothing (LocalDB approved) |
| 2 | Readiness checks | section 5.2.1 plus a readiness read model and a "blocked because" display on job cards | nothing |
| 3 | Material pages | Transfer, Issue, Consumption, Return, Stock Movement, Material Availability, Finished Goods register (registers over the existing endpoints; availability endpoint exposing `AvailableAsync`) | nothing |
| 4 | Quality pages | templates master, inspections, results, scrap register, rework register, rejection tracking, quality report | define "Rejected Materials" |
| 5 | Production execution | Production Entry screen; My Job Cards page | grant `PPC.Operate` to a role |
| 6 | Work order completeness | wizard steps for scheduling and job card option; manual job card with planned dates and instructions; per-company numbering (migration 022) | decision on numbering format |
| 7 | MRP on portal BOMs | planning engine reads `BomService`; one explosion path | none |
| 8 | Capacity and Gantt | capacity model, conflict detection, work order / operation / job card Gantt with validated reschedule (migration 022/023) | confirm capacity rules |
| 9 | Reports and dashboard | the 15 reports, dashboard additions, export, drill-down | none |
| 10 | SAP adapter | read the existing SAP write code, write the adapter, test only on the test company | **approval, test company, production-order decision** |
| 11 | Remaining | subcontracting, settings, workstation groups, rework operations, company-scoped users | decisions per item |

## 11. Changes already in the working tree when this audit began (all unstaged unless noted)

Backend: `Bom/BomService.cs`, `PpcBomController.cs`, `MaterialService.cs`, `QualityService.cs`, `ScrapReworkService.cs`, `SimulatedStockAdapter.cs` (test), edits to `ExecutionService.cs`, `PpcExecutionController.cs`, `PpcExplorer.cs`, `Program.cs`, `db/020*`, `db/021*`. Tests: `PpcBomTests`, `PpcMaterialTests`, `PpcShopFloorTests`, `PpcQualityTests`, and edits to `PpcApiTests`, `PpcExecutionTests`, `PpcMasterTests`. Frontend: `bom/api.ts`, `bom/ItemPicker.tsx`, `PpcBomList.tsx`, `PpcBomEditor.tsx`, `execution/panels.tsx`, edits to `execution/api.ts`, `PpcWorkOrderWizard.tsx`, `PpcWorkOrderDetail.tsx`, `App.tsx`, `navigation.ts`, `catalog.ts`. Demo host: `SAPB1.PpcDemoHost/Program.cs`. New: `SAPB1WebPortal/e2e/` (untracked; own `node_modules`), `docs/manufacturing/`. The 42 staged files are intact; `platform.ts` is untouched.

## 12. Feature trace (UI → API → backend → persistence → test)

| Feature | UI | API | Backend | Persistence | Test run | Verdict |
|---|---|---|---|---|---|---|
| Portal BOM create / edit / version / activate | typechecked | yes | yes | 020 | API (5) | **backend verified, UI unverified** |
| BOM-driven work order, snapshot | wizard typechecked | yes | yes | 020 | API | **backend verified, UI unverified** |
| Automatic job cards | detail button typechecked | yes | yes | 018 | API | **backend verified, UI unverified** |
| Manual job card | existing form | yes | yes | 018 | API | existing; extras (planned dates, instructions) missing |
| Material movements | panel typechecked; **no register pages** | yes | yes | 021 | API (8) | **backend verified, UI partial** |
| Finished goods | panel typechecked; no register page | yes | yes | 021 | API | **backend verified, UI partial** |
| Quality, scrap, rework | panels typechecked; no registers | yes | yes | 021 | API (8) | **backend verified, UI partial** |
| Time logs, My Job Cards | no page | yes | yes | 021 | API (2) | backend verified, **no UI** |
| Readiness checks | none | none | none | none | none | **not built** |
| Capacity, Gantt for work orders | none | none | partial estimate | none | none | **not built** |
| Subcontracting, settings, groups | none | none | none | none | none | **not built** |
| Reports, dashboard additions | none | none | none | none | none | **not built** |
| SAP posting | n/a | n/a | adapter boundary only | `SapStatus` columns | simulated only | **not built (by design, pending approval)** |
