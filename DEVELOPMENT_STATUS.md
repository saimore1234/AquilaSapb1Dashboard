# Development status

For: the project owner and developers. Last verified: 1 December 2026. This repository may be public: no secrets, server details or business data here.

## Now

| | |
|---|---|
| Branch | `feature/ppc-mrp-module` |
| Live | Core portal, business partner export, Sales by Item Unit - 4 rule, planning module (preserved in `6b4ff2e`) |
| Built, committed, **not yet installed** | Over-planning protection, MRP proposals and run history, plan reject / cancel / close and numbers, BOM export and comparison |
| Needs a database script | `016_PpcMrpProposals.sql` (proposals). Without it the proposal screens say so; everything else works |

## Tests (1 December 2026)

| Check | Result |
|---|---|
| Full backend suite | 576 passed, 0 failed, 4 skipped (opt-in live-data tests) |
| Release source (live baseline plus only the new changes) | 247 passed, 4 skipped |
| Web type check and build | Passed, with the committed `platform.ts` |
| Browser walkthrough, desktop and tablet widths, made-up data | 51 passed |
| Frontend unit tests, lint | None exist |

**Intermittent:** in one earlier full run, `SalesOrderDetectionTests.Both_kinds_catch_up_within_a_day_and_not_beyond(25, false)` (notification engine, code unchanged) failed. It passed three times alone and in the next full run. Cause not investigated.

## Production masters (branch `feature/production-masters`)

Built on top of `feature/ppc-mrp-module`; **not pushed, not installed**. Needs `017_PpcMasters.sql`. Details: `SAPB1WebPortal/docs/ppc/README.md`. Browser walkthrough on a developer PC against a copy of the portal database: 25 checks passed; the script is not in the repository. Full backend suite: 607 passed, 0 failed, 4 skipped.

## Work orders and job cards (same branch)

Built and tested locally on 1 December 2026; **not committed, not pushed, not installed**. Needs `017` then `018`. Menu entry renamed to Manufacturing, shown as a tree.
Full backend suite, two consecutive runs: 617 passed, 0 failed, 4 skipped. An earlier run had one failure in the concurrent job-card reporting test; it was not reproduced alone (15 runs), and the likely cause (reading the result after the lock was released) was changed.
Browser walkthrough against a copy of the portal database: 64 passed (script not in the repository). Web type check and build passed. No frontend tests exist.

## Work order wizard, edits and reversal (same branch)

Staged, **not committed**. Needs `019` after `018`. Full backend suite 622 passed, 0 failed, 4 skipped; type check and web build passed; browser walkthrough 33 passed against a copy of the portal database. No frontend tests exist.

## Not verified

The new screens on the live portal; planning through the live portal's own SAP connection beyond what users have tried; any SAP write (none exists).

## Release

Production is not the branch tip (the branch holds unfinished notification work). A release is the live baseline plus only the intended change, proven by rebuilding the baseline and comparing it with the live files. The install script and backups are kept on the server, outside Git; an administrator runs the script, which has `-Rollback`. Database scripts are run by a database administrator after a backup.

## Next

1. Install the release and run `016_PpcMrpProposals.sql`.
2. Planner checks over-planning, a saved run and an approval on live.
3. Decide how job cards should work (see `MANUFACTURING_IMPLEMENTATION.md`).
4. Make the repository private, or accept that it is public.
