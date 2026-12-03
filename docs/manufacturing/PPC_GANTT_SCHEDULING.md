# PPC Production Gantt, machine allocation and capacity scheduling (2026-12-03)

Portal-only scheduling. Nothing here reads or writes SAP transaction tables, posts to SAP or moves material. Every change is stored in the Aquila portal database.

## Screens

| Route | What it does |
|---|---|
| `/ppc/gantt-production` | Gantt in two views: **Workstation** (one lane per machine) and **Work Order** (one row per operation). Day / week / month, Today, previous / next. Filters: search, WO, item, operation, workstation, department, status, priority, availability, conflict; Clear. Unscheduled operations panel, availability table and conflicts banner. Real drag-and-drop: move between machines, move in time, resize from either edge, drag an unscheduled operation into a lane. Valid / invalid drop colour, ghost bar, 15-minute snap, a preview dialog (before/after, conflicts with fixes, availability, later steps, material) and **Confirm and save**. Clicking a bar opens the operation drawer. Auto Schedule dialog. |
| `/ppc/control-tower` | 13 KPIs and 8 charts from the live portal tables; every KPI and chart mark links to the filtered list. |
| `/ppc/workstation-calendar` | Per machine: shifts, working days, 14-day capacity table (working / booked / maintenance / free / utilization), maintenance windows with add / edit / cancel / history. A window over scheduled work lists that work, its next free slot and an alternative machine, and is saved only after confirmation (optionally moving the work). |
| `/ppc/workstations` | Workstation master now also has work center, machine category, supported operations (capabilities), efficiency %, min / max batch quantity, number of shifts. |

Operation drawer actions: Change Workstation, Recommend Machine, Compare Machines, Reschedule, Change Duration, Open Work Order, Open Job Card, View History, Unschedule.

## Rules the server enforces (every save is re-checked inside one transaction under the PPC lock)

- Optimistic concurrency on the work order version (409 when someone else changed it); Auto Schedule confirm recomputes and refuses a stale proposal.
- Blocking: completed / running operation, unsupported machine, inactive / blocked / under-maintenance machine, batch outside the machine's limits, start in the past, maintenance window, double booking beyond the machine's parallel capacity, crossing a shift end or break, starting before the previous step ends.
- Warnings: capacity split over breaks, duration changed, due date missed, later steps that would overlap (moved only when "Also move the later steps" is ticked), material shortage.
- Allowed edits update `PpcWorkOrderOperations` (machine, planned dates, exact times, minutes), the reservation in `PpcOperationAllocations`, Draft / Released job cards (machine, planned dates, version) and write a revision row (`PpcScheduleRevisions`: who, when, from / to machine and times, reason, action).
- Recommendations and previews reserve nothing. Scheduling never transfers material and does not change the job-card material rules.
- Writes need `PPC / capacity / Edit`; viewers get 403.

## API (`/api/ppc/scheduling`, writes marked W)

`GET board` · `GET availability` · `POST preview` · `POST apply` W · `GET operations/{id}` · `GET operations/{id}/recommend` · `POST operations/{id}/unschedule` W · `GET history` · `POST auto/preview` · `POST auto/confirm` W · `GET calendar/{workstationId}` · `GET maintenance` · `GET maintenance/{id}/history` · `POST maintenance` W · `PUT maintenance/{id}` W · `POST maintenance/{id}/cancel` W · and `GET /api/ppc/control-tower`.

Auto Schedule strategies: Forward, Backward, EarliestAvailable, HighestCapacity, LowestCost, EarliestCompletion, Manual.

## Database

`SAPB1.Api/db/029_PpcProductionScheduling.sql` (+ `_rollback.sql`): additive only. Workstation columns, `PpcWorkOrderOperations.ScheduledMinutes`, `PpcMaintenanceWindows`, `PpcMaintenanceHistory`, extra revision columns. Applied to `SapB1Portal_Dev` on 2026-12-03 after a COPY_ONLY backup verified with RESTORE VERIFYONLY (`SapB1Portal_Dev_pre029_20261203_081402.bak`).

## Tests

- `SAPB1.Api.Tests/PpcSchedulingTests.cs`: move / resize / history / version conflict / viewer refused; every conflict kind; downstream cascade, availability, recommendation, detail; Auto Schedule preview / confirm / stale / backward / unschedule / place; maintenance confirm / move / cancel / history, calendar, control tower.
- `e2e/tests/gantt-scheduling.spec.ts`: real mouse drag of an operation from the CNC-01 lane to the CNC-02 lane, confirm, refresh, verified on the board, work order, job card and history; horizontal move with later steps; resize from the end; drag of an unscheduled operation into a lane; Auto Schedule preview and confirm; control tower and workstation calendar.

## Known limitations

- Operator / labour capacity is not modelled; capacity is machine time per 15-minute slot.
- The Work Order view moves in time only (machine changes are made in the Workstation view or the drawer).
- Month view is for reading; bars are too narrow there to drag precisely.
