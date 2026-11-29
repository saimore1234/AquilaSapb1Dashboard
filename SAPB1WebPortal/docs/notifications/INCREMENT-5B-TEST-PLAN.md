# Phase 5B test plan and results: sales order events

For: developers and reviewers. Run 29 November 2026, after the pre-commit review.

## Rules

- Simulated sales orders and made-up SAP tables only. No live SAP. Mail only to the in-process fake server.
- Portal tables and mock SAP tables are temporary tables in `tempdb`. Temporary tables do not enforce foreign keys.
- Detection is registered in tests through the same method a later release would use, with the application's real event catalog.
- The delivery gate stays closed in the application; only tests register their own.
- A mock proves the portal's handling, **not** SAP behaviour.

## Results

| Run | Result |
|---|---|
| All backend tests, three consecutive runs | 421 passed, 0 failed, 4 skipped (opt-in live-data tests) in each |
| Increments 1–2 / 3 / 4 / phase 5A / phase 5B | 69 / 23 / 71 / 83 / 68 passed |
| Migration tests | 9 passed |
| Browser (headless Chrome, desktop and phone width) | 98 passed, 0 failed |
| Web type check and build, with the committed `platform.ts` | Passed |
| Six statements and the DBA script, offline T-SQL parser | 0 errors |
| Columns read against columns the DBA script grants | Equal: none missing, none extra |

## What the 68 sales order tests cover (`SalesOrderDetectionTests`)

| Area | Covered |
|---|---|
| Availability | Events activatable only when the detector is registered; unsupported event refused; unknown field, wrong operator and unavailable recipient type refused |
| Created | Queued once with its details and recipients; items table; late commit; duplicate rows; later edits; created then cancelled before the first check |
| Cancelled | Once, including an order older than the rule; separate from "created"; records survive clean-up; nothing cancelled before the start is announced however often it is touched; 1,200 existing cancellations; failure part-way through the start; date boundary |
| Identity | Fingerprints across companies, rules, events and orders; two companies with the same `DocEntry` |
| Rules | Conditions on amount, currency and customer group; a rule matching nothing; disabled and re-activated |
| Switches and recovery | Engine off; detection switched off; 23 and 25 hour gaps; restored source |
| Failures | Each query failing; unreachable server; a source that never answers (60 s limit); directory unreachable; failure while starting; no read connection |
| Pages and limits | Page sizes 1, 3 and 200 for both kinds; too many cancellations; run limit for both kinds; 1,000 orders |
| Concurrency | Lost lease for both kinds; three processes at once |
| Recipients | No salesperson, unknown, inactive, unmapped; manager and administrators; customer blocked |
| Delivery check | Cancelled, removed, renumbered or other-customer order not sent; held while it cannot be checked, then expired |
| Review additions | Small pages never stall; shared numbers across series; more than 200 lines; late commit beyond the overlap and restore reusing a number (both kept visible as limits); 200 queued then halt; another company and logins without permission |
| Texts | Default texts valid and naming nobody; hostile template and data neutralised |
| Permissions | Detection status and rule actions; no addresses or connection details returned; rule changes with a browser-safe version |
| SQL reader | Each statement on mock tables; end to end to the fake mail server; changed statements refused; no fallback connection |

## Not covered by a phase 5B test

| Gap | Why, or where it is covered |
|---|---|
| Conditions on branch and territory (part of T-B6) | Same condition engine as the fields tested |
| A rule without a To recipient | Increment 2 tests: it cannot be activated |
| SAP behaviour U1, U2, U3, U7, U8 | Needs a SAP test company |
| Real column types and query timings | Needs the live read-only trial, with approval |

## Performance

Measured against the development SQL Server with the **simulated** source, so SAP read time is not included.

| Case | Time |
|---|---|
| 1,000 new orders matching no rule (largest read 201) | 38.9 s, about 39 ms each |
| The next check, re-reading the last 100 | 0.6 s |
| 200 orders queued, then the rule halts | 19.6 s, about 98 ms each |
| Recording 1,200 existing cancellations at the start | 0.8 s |

One run reads at most 25 new pages (5,000 orders) per rule. Each new order costs several portal queries and one line read from the source.

## Changes to earlier tests

- `The_application_itself_registers_no_detector_or_check_and_duplicates_are_refused`: the assertion that no detector class exists was replaced by assertions that the application's real registrations contain no detector, check, reader or connected event, and offer no available event.
- `NotificationApi` accepts further registrations.
- The review replaced `Known_limit_an_order_cancelled_long_ago_and_touched_later_is_announced` with a test that it is **not** announced, and the expected number of statements went from five to six.
- No test was removed to make the suite pass, and none is skipped by this phase.
