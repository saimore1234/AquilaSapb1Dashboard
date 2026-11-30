# Increment 5 plan: event detection and scheduling

For: the project owner and developers. Status: **Phases 5A and 5B committed. 5C to 5F built on mock data, not committed, not connected to SAP.** Builds on increment 4. What was actually built, and how it differs from this plan: [ENGINE-STATUS-AND-DEMO.md](ENGINE-STATUS-AND-DEMO.md).

Phase 5B: [design](INCREMENT-5B-TECHNICAL-DESIGN.md), [queries and SAP schema notes](INCREMENT-5B-SALES-ORDER-QUERIES.md), [tests](INCREMENT-5B-TEST-PLAN.md).

## Detailed analysis

The analysis that followed this short plan is in [INCREMENT-5-TECHNICAL-DESIGN.md](INCREMENT-5-TECHNICAL-DESIGN.md), [INCREMENT-5-DBA-READONLY-ACCESS.md](INCREMENT-5-DBA-READONLY-ACCESS.md) and [INCREMENT-5-TEST-PLAN.md](INCREMENT-5-TEST-PLAN.md). **Where they differ from this page, they apply**: in particular the scope (payments and status changes), the phases (5A to 5F), how positions and duplicates work, and the decisions needed.

## Approved decisions (Phase 5A approval)

Sequence 5A to 5F. Dedicated read-only SAP login before any live trial. Reminders eventually grouped into one summary per salesperson. Catch-up at most 24 hours. Event messages expire after 24 hours, reminders at the end of their business day. With the engine off nothing is queued and detection restarts from the present. No live SAP access and no live email in 5A.

A minimal rule screen was not built in 5A. Phase 5B added one for the two sales order events only.

## Before a sales order trial

Phase 5B was built on mock data without waiting for these; each is still needed before anything reads SAP.

1. Confirm in a test company: document numbers only increase (U1), how cancellation is marked (U2), which actions change the update date (U3), drafts awaiting approval (U8).
2. The database administrator creates the read-only login (needed before any live trial; 5B itself can be built on mock data).
3. Done in 5B: the six sales order queries are on the read-only list and tested on mock tables.
4. Done in 5B: minimal rule screen.
5. Delivery stays closed.

## Outcome

The portal notices four things in SAP by reading it, and puts the matching messages in the queue: sales order created, A/R invoice created, invoice due today, invoice overdue. Scheduled rules run at their times. **The delivery gate stays closed**, so messages can be reviewed in the Queue screen but cannot be sent.

## What increment 4 already provides

- Read-only SAP connection for background work, which accepts only listed statements.
- The enqueue service, duplicate key, recipient safeguards, rendering, queue and worker.
- Tables for detector positions and scheduled runs (migration 011), and the schedule calculator.

## Decisions needed before starting

| # | Question | Recommendation |
|---|---|---|
| 1 | Should events that happen while the engine is off be queued? | **No.** The detector moves its position forward and queues nothing, so switching on never releases a backlog. |
| 2 | Which SAP login do background reads use? | **A new read-only SQL login**, created by your database administrator with the grants listed in `IMPLEMENTATION-PLAN.md`. This increment adds the setting for its connection string. The code check is a second defence, not a permission. |
| 3 | May the finished detectors be tried against live SAP, reading only? | **Yes, once**, with sending blocked and the worker off, comparing counts with SAP. Needs your approval at that time. |
| 4 | How often to look for changes? | Every 5 minutes. |
| 5 | Overdue reminders: how often, and until when? | Set on each rule (already decided). Suggested default: day 1, 7, 15 and 30 after the due date, then stop. |
| 6 | How large may one run be? | Stop and report if a run would queue more than 200 messages, so a wrong rule cannot fill the queue. |
| 7 | May IIS be changed so the application keeps running? | Needed before go-live, not for this increment. |

## Design

- **Position, not triggers.** Each detector stores how far it has read (date, time, document key) per company. The first run records the current position and queues nothing. It re-reads a small overlap each time; the duplicate key absorbs repeats.
- **Documents.** `ORDR` for orders and `OINV` for invoices, using create date and time. Cancelled documents and cancellation documents are skipped.
- **Due and overdue.** Open invoices by due date, with the outstanding amount (total less paid) in the document currency. One occurrence per invoice per reminder day.
- **Context.** Document fields, salesperson, customer address and, where SAP has them, owner and creator addresses, passed to the existing enqueue service.
- **Scheduler.** One database row claims each occurrence, so two processes cannot run it twice. After downtime only the latest missed occurrence runs.
- **Failure.** SAP unreachable: the position does not move; the next run tries again.
- **SAP statements.** Each detector query is added to the list the background connection accepts, with a test against mock tables.
- **Activation.** An event is marked Implemented only after its detector passes its tests, which then allows rules to be activated.

## Steps

| Step | Content |
|---|---|
| 5.1 | Detector framework, position store, engine-off behaviour, per-run limit |
| 5.2 | Sales order created and A/R invoice created |
| 5.3 | Invoice due today and invoice overdue, with reminder days |
| 5.4 | Scheduler for scheduled and recurring rules |
| 5.5 | Daily sales summary, if the first four are accepted |
| 5.6 | Live read-only trial, only with your approval |

Any database change goes in a new script, `db/014`, with a rollback, not applied to production by the increment.

## Tests (mock SAP tables and fake mail server)

- First run queues nothing; the next change queues once.
- The same document read twice, or by two processes, queues once.
- SAP failure part-way: nothing skipped, nothing doubled.
- Cancelled documents ignored; amounts and currencies correct.
- Reminder days: each fires once; a paid invoice stops.
- Engine off: position moves, nothing queued.
- Run limit stops a wrong rule.
- Missed schedules, clock times and time zone.
- All earlier tests still pass.

## Not included

Approval, payment, inventory and purchasing events (increment 7), rule builder screens (increment 6), opening production sending, IIS changes, deployment.

## Risks

| Risk | Handling |
|---|---|
| Load on SAP | Indexed date filters, small batches, configurable interval |
| A back-dated or imported document is missed | Position by create time, not document date, plus overlap |
| Wrong amounts in reminders | Compare with SAP reports in the live read-only trial before any go-live |
