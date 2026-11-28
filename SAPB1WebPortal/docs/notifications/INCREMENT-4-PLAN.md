# Increment 4 plan: queue, sender, retry, history and logs

For: the project owner and developers. Status: **approved and implemented** (all five recommendations accepted), not committed. Builds on commit `5d4a52c`. What was built, and its limits, is in `IMPLEMENTATION-PLAN.md`.

## Outcome

A message can be queued, sent once with HTML, text, To, CC and BCC, retried safely, and traced afterwards. Tested only against a fake mail server. **Nothing can send in production at the end of this increment.** No event is detected yet (increment 5), so only tests put messages in the queue.

## What already exists

- Tables `NotificationQueue` and `NotificationLog` (migration 011), including the statuses Pending, Processing, Sent, Failed, RetryPending, Cancelled and CheckNeeded, lock columns and a unique duplicate key.
- Settings columns for maximum attempts, retry minutes, batch size and recipients per run.
- Recipient resolver and safeguards, template rendering, SMTP settings with encrypted password.
- Permissions `QueueView`, `QueueRetry`, `HistoryView`, `LogsView`.

## Decisions needed before starting

| # | Question | Recommendation |
|---|---|---|
| 1 | One email per event with To, CC and BCC together, or a separate email per recipient? | **One email per event**, so CC means what people expect. The duplicate key then covers rule + event + document + occurrence (plus salesperson for summaries), **not** the recipient list, so a later mapping change cannot cause a second send. This changes design decision 5 of the main plan. |
| 2 | Can anyone switch production sending on in this increment? | **No.** No screen or API sets the engine switch, and the background sender is also off in server configuration. Both are opened later, with your approval. |
| 3 | The sender must re-check inactive salespersons at send time, which needs SAP reads without a signed-in user. That was planned for increment 5. | **Move that read-only, per-company connection into increment 4.** Without it the sender cannot honour the inactive rule. |
| 4 | Screens for queue, history and logs now, or in increment 6? | **Simple ones now** (list, detail, retry, cancel), so the behaviour can be checked by eye. |
| 5 | How long to keep message bodies, and how many emails per hour? | 90 days, then remove the body and keep the record. 100 per hour until the company mailbox's limit is known. |

## Design

### Queueing

- One internal service creates queue rows; there is no public API to queue a message.
- It resolves recipients, applies all safeguards, renders subject, HTML and text, and stores the result with the salesperson code and each recipient's source.
- No eligible To recipient means nothing is queued, and the reason is logged.
- The unique key rejects a second copy in the database itself.
- More recipients than the per-run limit stops the whole run and logs it.

### Locking

- A worker claims one message in a single SQL statement (`UPDLOCK`, `READPAST`) with a lease, so two processes cannot take the same row. This matters because IIS runs old and new processes together during a recycle.
- It records that sending has started just before contacting the mail server.
- An expired lease returns the message to the queue only if sending had not started. Otherwise it becomes **CheckNeeded**.

### Checks immediately before sending

Engine on, email service on, rule still active, and every address re-checked (inactive salesperson, customer, supplier, external switches, approved domains). Removed addresses are logged. No To address left means the message is cancelled. **If SAP or the portal database cannot be read, nothing is sent.**

### Sending

- The existing sender gains a message with several To, CC and BCC addresses. BCC addresses are never written into the headers others see.
- Each queue row has a fixed Message-ID to help trace it in the mailbox.
- The result states one of: accepted, certainly not sent (temporary), certainly not sent (permanent), or unknown.

### Retry

| Result | What happens |
|---|---|
| Could not connect, timeout before sending, server says try later (4xx) | RetryPending; waits 5, 10, 20, 40 minutes (from the retry setting), up to the maximum attempts, then Failed |
| Sign-in or certificate failure | Failed attempts pause the whole queue for a while, so a wrong password does not use up every message's attempts |
| Permanent rejection (5xx), including one refused address | Failed, no automatic retry; the whole message is not sent |
| Connection lost after the message was handed over | CheckNeeded, never retried automatically |
| Accepted | Sent |

SMTP cannot guarantee exactly-once delivery. This design chooses **a possible missed email that a person reviews over a possible duplicate**.

Manual retry and cancel need `QueueRetry`, are audited, and run the same checks. Retrying a CheckNeeded message needs an extra confirmation.

### History and logs

- History is the queue: status, attempts, times, last error, recipients, subject.
- Lists need `QueueView`; message content and full addresses need `HistoryView`.
- Every step writes a log line with the queue id and masked addresses. Mail server replies are masked too, because they often quote the address.
- A daily clean-up removes old logs and bodies.

## Changes

**Database:** `db/013_NotificationDelivery.sql` and rollback. Additive: queue columns (salesperson code, recipient details, Message-ID, send-started time, cancelled by), hourly limit and body retention settings, a claim index. Run by hand; not applied to production in this increment.

**API** (under `api/admin/notifications`): `queue`, `queue/{id}`, `queue/{id}/retry`, `queue/{id}/cancel`, `history`; `logs` gains filters by queue id and date.

**Screens:** Queue & History and Delivery Logs tabs on the existing Email Notifications page.

## Fixes carried over from increment 3

Found while preparing this plan, by reading the code:

1. A failed test send logs the mail server's reply unmasked, so the log can hold the test address in full.
2. A test send refused by the rate limit or by missing SMTP settings is not logged.

## Steps

Each step builds, passes tests and can be reviewed on its own.

| Step | Content |
|---|---|
| 4.1 | The two fixes above; migration 013 and rollback |
| 4.2 | Company-scoped read-only connection for background work |
| 4.3 | Enqueue service and duplicate protection |
| 4.4 | Multi-recipient sender and result types |
| 4.5 | Worker: claiming, checks, retry, recovery, hourly limit (off by default) |
| 4.6 | Queue, history and log APIs and screens; clean-up job |

## Tests (mock data and fake mail server only)

- Same event queued twice, and by two callers at once: one row.
- Two workers on one queue: each message sent exactly once.
- Stopped before sending: sent later. Stopped after hand-over: CheckNeeded, not resent.
- Salesperson made inactive after queueing: not sent to them.
- Safeguard switched off, rule disabled, engine off, SAP unreachable: nothing sent.
- Each retry row of the table above, including the attempt limit.
- To, CC and BCC delivered; BCC absent from headers.
- Permissions per endpoint; no password or full address in logs.
- Increments 1 to 3 tests still pass.

## Not included

Event detection and scheduling (increment 5), rule builder screens (increment 6), attachments, delivery or read receipts, bounce processing, any IIS change, any production deployment.

## Risks

| Risk | Handling |
|---|---|
| Worker stops when IIS idles | Harmless while sending is off; the IIS change needs your approval before go-live |
| Mailbox blocks the account for volume | Hourly limit, batch size, queue pause on sign-in failure |
| "Accepted" is taken to mean "delivered" | Screens say "accepted by the mail server" |

## Differences from this plan

- An unknown outcome is not retried with the Retry button. It has its own review step: the person records "arrived", "send again" or "do not send", with a note and a confirmation.
- The duplicate key is as planned; a fingerprint of the recipient set is also stored, so a repeat with different recipients is logged.
- Each attempt has its own record (`NotificationSendAttempt`), which also enforces the hourly limit. Test messages count against it.
- The hourly limit is shared by all companies in the portal database.
- The recipient check at send time re-runs the resolver and keeps only addresses that were queued and are still eligible.
- The block on production sending is in code, not a setting, and covers local mail servers too: the running application delivers no queued message. Delivery is exercised only by the automated tests.
- Without `HistoryView`, Bcc addresses are hidden completely and finished messages cannot be opened.
- Test sends are also written to the audit table.
- A message still waiting after 90 days is cancelled.

