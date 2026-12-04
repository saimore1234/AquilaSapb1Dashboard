# MRP item-level Make / Buy / Both, and Job Card based material

Two workflows added on 2026-12-02 on branch `feature/production-masters`. Nothing is committed, pushed or deployed. SAP Business One is only read; no SAP document is created or posted, and SAP posting stays disabled.

---

## Part 1 — Make / Buy / Both per MRP requirement

### What the planner decides

The MRP works out the net requirement for each line. The planner then decides, in the MRP preview under **Make / Buy Decisions**, how to cover that line:

| Decision | Make qty | Buy qty | Rules |
|---|---|---|---|
| Make | N | 0 | Needs a usable BOM. Components are exploded for N. |
| Buy | 0 | N | Never exploded. A missing BOM never blocks it. |
| Both | M (0 ≤ M ≤ N) | N − M | Needs a usable BOM. Components are exploded for M only. |

- `make + buy = net` is enforced in three places: in the UI as you type, on the server, and by a database `CHECK` constraint.
- The planning method on Item Planning is **only the default suggestion**. A decision in an MRP never changes Item Planning.
- **Suppliers come from real data only:**
  - The planner may type a supplier. The server checks it against SAP `OCRD`.
  - Otherwise the default is the portal supplier defaults (`PpcItemSuppliers`, maintained from Item Planning → *Decisions*), then Item Planning's preferred supplier, then SAP `OITM.CardCode`.
  - Price, currency, MOQ and lead time come only from portal supplier defaults. When they are missing, "—" is shown; nothing is invented.
  - A buy quantity with no supplier is raised as an exception.
- **Cost estimates:**
  - The make cost is shown only when every rate is known.
  - The buy cost is price × quantity.
  - Both are portal estimates, not SAP valuations.

### Lifecycle

1. **Calculate.** Every line gets a *Suggested* decision from the suggestion, or from the previous version, which is carried by item + warehouse + date.
2. **Save.** The planner's changes become a *Draft*. Each change is audited with the old value, the new value, the reason, the user and the time.
3. **Recalculate.** This is required whenever a Both make quantity, or the decision, differs from what the components were exploded for; the row is then marked *needs recalculation*. Recalculating creates a new version and carries the decisions forward. The engine limits explosion to the make quantity (`PpcContext.ExplodeLimit`).
4. **Submit.** This is refused while any line is undecided or stale.
5. **Approve.** The MRP approval freezes the decisions as *Approved*. An approved version is immutable; a change needs a new version.

### Hand-off on approval

- **Make quantity:**
  - The make quantity goes into the production plan line.
  - It also becomes a draft **Work Order** (portal), sized to the make quantity only.
- **Buy quantity:**
  - The buy quantity becomes a **Draft Purchase Request** (`PRQ-nnnnnn`) in Purchase → *MRP Requests*.
  - Each line carries:
    - item and quantity
    - supplier preference
    - required date and warehouse
    - MRP number and version
    - sales order number and line
  - Lines are grouped into requests by MRP version, supplier and currency. Grouping by warehouse and by date can be switched on in the purchase settings.
- **No Purchase Order is created from the MRP.**

### Purchase manager

1. Opens the request and reviews it. While it is a Draft, they may change a line's supplier or price.
2. **Approves** it, or **rejects** it (a rejection needs a reason).
3. **Converts** an approved request into **draft portal Purchase Orders** (`PPO-nnnnnn`): one per supplier and currency.
   - Every line needs a supplier first.
   - The request becomes *Converted*.
   - Each order line points back to its request line, and from there to the MRP, the version and the sales order.
   - The orders stay drafts in the portal. **No SAP purchase order is created or posted.**

### Duplicate protection and safe retry

- Each request line has a unique `SourceRef` (`MRP{id}-V{version}-R{requirement}`) per company.
- A hand-off run again, including *Make any missing draft work orders*, only adds the missing difference per item + warehouse.
- A warning is raised when the existing requests already exceed the approved quantity.
- Requests are unique per `GroupKey`; orders are unique per (request, supplier); order lines are unique per request line.
- Converting again returns the existing orders.

### APIs

| Method | Route | Purpose |
|---|---|---|
| PUT | `/api/ppc/mrp-runs/{id}/decisions` | save draft decisions |
| POST | `/api/ppc/mrp-runs/{id}/decisions/submit` | submit |
| GET | `/api/ppc/mrp-runs/suppliers?itemCode=` | supplier options (real data only) |
| GET | `/api/ppc/item-planning/{item}/decisions` | decision history, audit, supplier defaults |
| PUT/DELETE | `/api/ppc/item-planning/{item}/suppliers/{supplier}` | supplier defaults |
| GET | `/api/purchase/portal/requests[/{id}]` | purchase requests |
| PUT | `/api/purchase/portal/requests/{id}/lines/{lineId}/supplier` | change supplier on a Draft |
| PUT | `/api/purchase/portal/requests/{id}/status?to=Approved\|Rejected` | decide |
| POST | `/api/purchase/portal/requests/{id}/convert` | approved request → draft purchase orders |
| GET | `/api/purchase/portal/orders[/{id}]` | draft purchase orders |
| GET/PUT | `/api/purchase/portal/settings` | request grouping |

**Permissions:**

- Approving and rejecting a request needs Approve on PPC `purchase-requests`, or Purchase module rights.
- Converting needs Create on `purchase-orders`.
- A Planner cannot approve.

### Database

Migration `db/028_PpcMrpItemDecisions.sql` (rollback `028_..._rollback.sql`) is additive only and creates these tables:

- `PpcMrpItemDecisions`
- `PpcMrpDecisionAudit`
- `PpcItemSuppliers`
- `PpcPurchaseSettings`
- `PpcPurchaseRequests`
- `PpcPurchaseRequestLines`
- `PpcPurchaseOrders`
- `PpcPurchaseOrderLines`
- `PpcPurchaseHistory`

Without 028 the MRP behaves as before.

---

## Part 2 — Job Card based material transfer

When a work order is set to **Transfer material against: Job Card** (and the transfer to WIP is not skipped), material belongs to the job cards.

### Work order level is closed (server and page)

- **Server:** every work-order-level movement is refused with HTTP 409 and the message below. This covers Transfer, Issue, Consumption and Return, the transfer document and bulk issue/consume.
  > Material transfer is configured against Job Cards for this Work Order. Please open the relevant Job Card to perform material transfer.
- **`/ppc/work-orders/:id/transfer`:** shows that message, a link to the job cards of the work order, and no transfer form.
- **Work order page:**
  - A *Material: Job Card-based* indicator.
  - No *Material Transfer* button, movement form or bulk buttons.
  - The Material Transfer, Material Consumption and Job Cards tabs show a **per-card material summary**: ready / not ready; required, transferred, consumed, returned and pending; totals; and an **Open Job Card** action.
- **Skip transfer (mode C):** transfer and return are blocked at both levels, and material is issued from the source warehouse on the work order.

### On the job card (tab *Material Balance*)

- **Per component:** required, transferred, issued, consumed, returned, in WIP, consumable, returnable, pending, and stock at the source. Every figure is summed from posted movements.
- **Components belong to a card's operation.** Components that the BOM ties to no operation belong to the first operation (as in ERPNext), so no unit is counted on two cards.
- **Transfer:** stores transfer to the card through the existing card transfer, with or without a material request.
- **Record consumption:**
  - Issues what is in WIP to the card first, then consumes it.
  - It can never exceed what the card received and has not consumed.
  - Allowed for PPC Create, or for the card's own operator.
- **Return material:**
  - Moves unused material from WIP back to the source warehouse.
  - Needs a reason.
  - It can never exceed what the card received and has not issued.
  - Needs Create on `material-transfers`.
- **Readiness:** a card can start only when every stocked component it needs has been transferred to it. An item made by an earlier step is not transferred.
- **Completion:** with manual consumption, a card cannot complete until the components for the units it reported have been consumed.
- **Backflush BOM / Transferred:** each card consumes its own material when it reports production. The movements carry the card and reverse with the report.
- **Every movement** carries the card, has its own idempotency key and is portal only (`NotPosted`). Each one is audited on both the card and the work order.
- **Concurrency:** all checks run inside the PPC company lock and transaction.

### APIs

| Method | Route |
|---|---|
| GET | `/api/ppc/job-cards/{id}/material-balance` |
| POST | `/api/ppc/job-cards/{id}/consumption` `{ requestKey, lines: [{ itemCode, quantity }], reason? }` |
| POST | `/api/ppc/job-cards/{id}/return` `{ requestKey, lines, reason }` |

There is no migration for Part 2: it uses the existing tables (`PpcMaterialMovements.JobCardId`).

---

## Tests

- **Backend:**
  - `PpcMrpDecisionTests` (4)
  - `PpcJobCardMaterialTests` (4)
  - updated `PpcManufacturingMethodsTests` (method C now transfers to the first card before starting it)
- **Browser** (demo host, made-up data, no SAP):
  - `e2e/tests/mrp-makebuy.spec.ts`: split → recalculate → submit → approve → draft WO + draft PRQ → approve → convert → draft PPO → refresh → idempotent convert.
  - `e2e/tests/jobcard-material.spec.ts`: WO transfer page guard and link; WO page has no material actions; server 409 for all four types; not-ready card cannot start; transfer → start → consume (over-consume refused) → return (reason required) → refresh with exact quantities and document links.

## Known limitations

- The card transfer dialog still allows the components that belong to another operation's card. The balance, readiness and backflush ignore them.
- A production report on the work order itself (not on a card) in Job Card mode does not backflush, because material is owned by the cards.
- Purchase orders are portal drafts. Sending them to SAP is intentionally not built.

## Supplier on a Make / Buy line (no free text)

The Make / Buy Decisions table no longer has a free-text supplier code.

**How the supplier is resolved** (`MrpDecisions.ResolveSupplier`). The first candidate that exists in SAP as a supplier (OCRD, `CardType = 'S'` where the column exists) wins:

1. the supplier the planner already chose for the line (carried into a new version)
2. Item Planning's preferred supplier
3. the item's supplier relationship: its default supplier, or its only one
4. SAP's preferred vendor of the item

**What the table shows:**
- The resolved code and name, read only, with its source: *Item Planning*, *Item supplier*, *SAP preferred vendor* or *Chosen by planner*.
- **Missing Supplier** when nothing resolves.

**Make and Buy:**
- A **Make** line never needs a supplier.
- A line that **buys** without a supplier gets the problem "Missing Supplier". That problem blocks approval.
- The purchase-request hand-off skips any line with no supplier and records a *MissingSupplier* warning. No request is ever created without a supplier.

**Changing the supplier:**
- **Choose supplier / Change** opens a searchable picker.
  - First, the item's own suppliers (`GET /api/ppc/mrp-runs/suppliers?itemCode=`).
  - Then SAP's supplier master (`GET /api/ppc/mrp-runs/supplier-master?search=`, top 30, read only).
- The server checks the chosen code against SAP again on save.

The MRP quantity calculation is unchanged.

Each decision and requirement also carries `category`: FG, SFG or RM, from the BOM explosion. The decision table, Production / Purchase / Material Requirements, the BOM explosion and the Overview are grouped FG → SFG → RM.
