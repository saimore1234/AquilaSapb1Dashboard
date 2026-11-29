# Sales order events: approved queries and SAP schema notes

For: developers, the SAP consultant and the database administrator. Written 29 November 2026.

**On U9, what published sources say** (read as search summaries, not full pages): SAP's help says a cancelled sales order [cannot be changed](https://help.sap.com/doc/saphelp_sbo92/9.2/en-US/ca/080f4f7ad8498b9a39eae01f95764c/content.htm); the [SDK table reference](https://help.sap.com/doc/089315d8d0f8475a9fc84fb919b501a3/10.0/en-US/SDKHelp/ordr.html) shows no cancellation date, and `CancelDate` is a business date; a [community thread](https://answers.sap.com/questions/11915695/query-with-the-date-that-a-sales-order-was-cancell.html) describes later writes to cancelled orders. None of this has been confirmed on this company's system.

**None of these statements has been run against SAP.** They ran against made-up temporary tables, and were syntax-checked offline. That proves the portal's handling, not SAP's schema or behaviour.

## 1. Approved statements

The background connection accepts exactly these (plus the two directory lookups from increment 4). Source: `SqlSalesOrderSource.Statements`; the allow-list is built from it. All values are parameters. No `NOLOCK`. Command timeout 30 seconds.

`<header>` below stands for this fixed text:

```sql
h.DocEntry, h.DocNum, h.DocDate, h.DocDueDate, h.DocStatus, h.CANCELED AS Canceled, h.DocTotal, h.DocCur,
h.CardCode, h.CardName, h.NumAtCard, h.SlpCode, s.SlpName, c.E_Mail AS CustomerEmail, g.GroupName AS CustomerGroup,
t.descript AS Territory, b.BPLName AS BranchName
FROM ORDR h
LEFT JOIN OCRD c ON c.CardCode = h.CardCode
LEFT JOIN OCRG g ON g.GroupCode = c.GroupCode
LEFT JOIN OTER t ON t.territryID = c.Territory
LEFT JOIN OSLP s ON s.SlpCode = h.SlpCode
LEFT JOIN OBPL b ON b.BPLId = h.BPLId
```

| # | Use | Statement |
|---|---|---|
| Q1 | Highest order | `SELECT ISNULL(MAX(h.DocEntry), 0) FROM ORDR h` |
| Q2 | New orders | `SELECT TOP (@take) <header> WHERE h.DocEntry > @after AND h.DocEntry <= @upTo AND h.CANCELED = 'N' ORDER BY h.DocEntry` |
| Q3 | Cancelled orders | `SELECT TOP (@take) <header> WHERE h.CANCELED = 'Y' AND h.UpdateDate >= @since AND h.DocEntry > @after ORDER BY h.DocEntry` |
| Q4 | One order (check before sending) | `SELECT <header> WHERE h.DocEntry = @docEntry` |
| Q5 | Lines | `SELECT TOP (201) l.ItemCode, l.Dscription AS Description, l.Quantity, l.LineTotal AS Amount FROM RDR1 l WHERE l.DocEntry = @docEntry ORDER BY l.LineNum` |
| Q6 | Every cancelled order, when detection starts | `SELECT TOP (@take) h.DocEntry FROM ORDR h WHERE h.CANCELED = 'Y' AND h.DocEntry > @after ORDER BY h.DocEntry` |

`@take` is at most 201, and 500 for Q6. Q5 runs only for an order not handled before. Q6 runs when a cancellation rule starts or restarts (activation, engine or detection switched on, a gap of more than 24 hours) and reads through all cancelled orders once.

## 2. Columns used

"Portal" means committed portal queries already use the column. It was not re-checked against SAP for this phase.

| Table | Column | Used as | Evidence |
|---|---|---|---|
| `ORDR` | `DocEntry` | Identity and position | Portal |
| `ORDR` | `DocNum` | Document number | Portal |
| `ORDR` | `DocDate`, `DocDueDate` | Document date; due and delivery date | Portal |
| `ORDR` | `DocStatus` | `O` open, `C` closed | Portal |
| `ORDR` | `CANCELED` | `N` not cancelled, `Y` cancelled | Portal uses `N`; meaning of other values unconfirmed (U2) |
| `ORDR` | `DocTotal`, `DocCur` | Total and document currency | Portal; currency of `DocTotal` unconfirmed (U7) |
| `ORDR` | `CardCode`, `CardName`, `NumAtCard` | Customer and reference | Portal |
| `ORDR` | `SlpCode` | Salesperson; `-1` means none | Portal; the `-1` convention is standard SAP, unconfirmed here |
| `ORDR` | `BPLId` | Branch | Portal |
| `ORDR` | `UpdateDate` | Which cancellations to read | Portal; that cancelling sets it is unconfirmed (U3) |
| `RDR1` | `DocEntry, LineNum, ItemCode, Dscription, Quantity, LineTotal` | Items table | Portal |
| `OCRD` | `CardCode, E_Mail, GroupCode, Territory` | Customer address, group, territory | Portal |
| `OCRG` | `GroupCode, GroupName` | Group name | Portal |
| `OTER` | `territryID, descript` | Territory name | Portal |
| `OSLP` | `SlpCode, SlpName` | Salesperson name | Portal |
| `OBPL` | `BPLId, BPLName` | Branch name | Portal |

Not read: `CreateDate`, `CreateTS`, `UpdateTS`, foreign-currency totals, user-defined fields, drafts (`ODRF`).

## 3. SAP behaviour: what the design assumes

All **unconfirmed**. Check each in a test company before a live trial.

| # | Assumption | If wrong |
|---|---|---|
| U1 | `DocEntry` only increases and is not reused | New orders missed |
| U2 | A cancelled order has `CANCELED = 'Y'`; no separate cancellation document is created for sales orders | Cancellations missed, or extra "created" messages |
| U3 | Cancelling sets `UpdateDate` to the day of cancellation | Cancellations missed |
| U7 | `DocTotal` is in company currency | The labelled total is misread |
| U8 | An order awaiting approval is a draft and gets its `DocEntry` when added | "Created" arrives at the wrong time |
| U9 | Whether a cancelled order's `UpdateDate` can change later | **The design no longer depends on it:** everything already cancelled is recorded at the start (Q6) |

**Documents copied from other documents** (for example, an order from a quotation) get their own `DocEntry` and are announced like any other. **Document numbering:** `DocNum` can repeat across series, so the portal identifies orders by `DocEntry` and shows `DocNum`.

## 4. Read-only login

Requirements and the draft grant script are in [INCREMENT-5-DBA-READONLY-ACCESS.md](INCREMENT-5-DBA-READONLY-ACCESS.md). For phase 5B it needs `SELECT` on exactly the columns in section 2, plus those of the two directory lookups (`OSLP.Active`, `OSLP.Email`, `OHEM`, `OCPR`, `OCRD.CardType`). The application allow-list is **not** a database permission.

For the DBA to verify: the effective rights of the login (including what `public` grants), that every column exists with these names, and that Q2, Q3 and Q6 are acceptably fast. `ORDR.DocEntry` is the primary key; whether `UpdateDate` is indexed is unknown, and no index should be added without the SAP partner.
