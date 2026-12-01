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

## Not verified

The new screens on the live portal; planning through the live portal's own SAP connection beyond what users have tried; any SAP write (none exists).

## Release

Production is not the branch tip (the branch holds unfinished notification work). A release is the live baseline plus only the intended change, proven by rebuilding the baseline and comparing it with the live files. The install script and backups are kept on the server, outside Git; an administrator runs the script, which has `-Rollback`. Database scripts are run by a database administrator after a backup.

## Next

1. Install the release and run `016_PpcMrpProposals.sql`.
2. Planner checks over-planning, a saved run and an approval on live.
3. Decide how job cards should work (see `MANUFACTURING_IMPLEMENTATION.md`).
4. Make the repository private, or accept that it is public.
