# Read-only SAP account for notification detection

For: the SQL Server database administrator, and the project owner who approves it. Prepared 28 November 2026.

**Status: REQUIRES DBA APPROVAL. DRAFT. Nothing in this document has been run.** It was syntax-checked offline only.

Updated 29 November 2026 for phase 5B: the `ORDR` and `RDR1` columns are now exactly those the built [sales order queries](INCREMENT-5B-SALES-ORDER-QUERIES.md) use (`NumAtCard` added; unused columns removed). The script grants only what a sales order trial needs; grants for later phases are commented out.

## What we ask for

One SQL login used only by the portal's background notification checks, able to **read the listed columns and nothing else**, in each SAP B1 company database the portal serves (today: one company, database `AOPL_LIVE_BRANCH`).

It must be a different login from:
- the SQL Server administrator,
- the portal's own database login,
- the login the portal's screens use to read SAP,
- any SAP B1 application account.

## Why database permissions are needed

The portal already refuses any background SQL statement that is not on an exact list. That check lives inside the application. It does not stop:

- a mistake in a future version that bypasses it,
- other code in the same process using the same credentials,
- anyone who obtains the connection string and connects with another tool.

Only permissions inside SQL Server apply to every client. The account must be unable to write even if the application is wrong.

## What it must not have

| Not allowed | Includes |
|---|---|
| Writing data | `INSERT`, `UPDATE`, `DELETE`, `MERGE`, `TRUNCATE` |
| Changing structure | `ALTER`, `CREATE`, `DROP`; no `db_ddladmin`, `db_owner` |
| Running code | `EXECUTE` (no stored procedure is needed) |
| Broad reading | No `db_datareader`, no whole-schema `SELECT` |
| Server rights | No server roles beyond `public`; no `VIEW SERVER STATE`, `ALTER ANY ...`, linked servers or bulk operations |

## Tables and columns

Derived from the proposed queries and the two committed lookups. The **Needed from** column allows a smaller grant for the first phases.

| Table | Columns | Needed from |
|---|---|---|
| `OSLP` | `Active, Email, SlpCode, SlpName` | today (lookups), 5B |
| `OHEM` | `email, empID, salesPrson` | today. **HR table: grant only these three columns** |
| `OCRD` | `CardCode, CardType, E_Mail, GroupCode, Territory` | today, 5B |
| `OCPR` | `CardCode, E_MailL` | today |
| `OCRG` | `GroupCode, GroupName` | 5B |
| `OTER` | `descript, territryID` | 5B |
| `OBPL` | `BPLId, BPLName` | 5B |
| `OWHS` | `WhsCode, WhsName` | later (5C onward) |
| `ORDR` | `BPLId, CANCELED, CardCode, CardName, DocCur, DocDate, DocDueDate, DocEntry, DocNum, DocStatus, DocTotal, NumAtCard, SlpCode, UpdateDate` | 5B |
| `RDR1` | `DocEntry, Dscription, ItemCode, LineNum, LineTotal, Quantity` | 5B (delivery status in 5E will need `LineStatus, OpenQty, ShipDate, WhsCode`) |
| `OINV` | `BPLId, CANCELED, CardCode, CardName, CreateDate, CreateTS, DocCur, DocDate, DocDueDate, DocEntry, DocNum, DocStatus, DocTotal, PaidToDate, SlpCode, UpdateDate, UpdateTS` | 5C |
| `INV1` | `DocEntry, Dscription, ItemCode, LineNum, LineTotal, Quantity, WhsCode` | 5C |
| `ORCT` | `Canceled, CardCode, CreateDate, DocCurr, DocDate, DocEntry, DocNum, DocTotal, DocType` | 5C |
| `RCT2` | `DocEntry, DocNum, InvType, SumApplied` | 5C |
| `INV6` | `DocEntry, DueDate, InstlmntID, InsTotal, PaidToDate` | 5D, **only if installments are used**. Columns UNVERIFIED |

## Draft script

Run section 1 once, and section 2 in each company database. Replace the password in the DBA's own tool; do not send it by email or store it in a file in the project.

```sql
-- name: login (run once, in master)
-- REQUIRES DBA APPROVAL. DRAFT: NOT EXECUTED.
CREATE LOGIN [portal_notify_read]
    WITH PASSWORD = N'<<set by the DBA, long and random>>',
         CHECK_POLICY = ON, CHECK_EXPIRATION = OFF,
         DEFAULT_DATABASE = [tempdb];
```

```sql
-- name: company database user and grants (run in each SAP company database)
-- REQUIRES DBA APPROVAL. DRAFT: NOT EXECUTED.
USE [AOPL_LIVE_BRANCH];

CREATE USER [portal_notify_read] FOR LOGIN [portal_notify_read];
CREATE ROLE [portal_notify_reader];
ALTER ROLE [portal_notify_reader] ADD MEMBER [portal_notify_read];

-- lookups already used by the portal
GRANT SELECT ON dbo.OSLP (Active, Email, SlpCode, SlpName) TO [portal_notify_reader];
GRANT SELECT ON dbo.OHEM (email, empID, salesPrson) TO [portal_notify_reader];
GRANT SELECT ON dbo.OCRD (CardCode, CardType, E_Mail, GroupCode, Territory) TO [portal_notify_reader];
GRANT SELECT ON dbo.OCPR (CardCode, E_MailL) TO [portal_notify_reader];

-- sales orders (phase 5B)
GRANT SELECT ON dbo.ORDR (BPLId, CANCELED, CardCode, CardName, DocCur, DocDate, DocDueDate, DocEntry, DocNum, DocStatus, DocTotal, NumAtCard, SlpCode, UpdateDate) TO [portal_notify_reader];
GRANT SELECT ON dbo.RDR1 (DocEntry, Dscription, ItemCode, LineNum, LineTotal, Quantity) TO [portal_notify_reader];
GRANT SELECT ON dbo.OCRG (GroupCode, GroupName) TO [portal_notify_reader];
GRANT SELECT ON dbo.OTER (descript, territryID) TO [portal_notify_reader];
GRANT SELECT ON dbo.OBPL (BPLId, BPLName) TO [portal_notify_reader];

-- LATER PHASES: not needed today. Leave commented out until that phase is approved.
-- GRANT SELECT ON dbo.OWHS (WhsCode, WhsName) TO [portal_notify_reader];
-- GRANT SELECT ON dbo.OINV (BPLId, CANCELED, CardCode, CardName, CreateDate, CreateTS, DocCur, DocDate, DocDueDate, DocEntry, DocNum, DocStatus, DocTotal, PaidToDate, SlpCode, UpdateDate, UpdateTS) TO [portal_notify_reader];
-- GRANT SELECT ON dbo.INV1 (DocEntry, Dscription, ItemCode, LineNum, LineTotal, Quantity, WhsCode) TO [portal_notify_reader];
-- GRANT SELECT ON dbo.ORCT (Canceled, CardCode, CreateDate, DocCurr, DocDate, DocEntry, DocNum, DocTotal, DocType) TO [portal_notify_reader];
-- GRANT SELECT ON dbo.RCT2 (DocEntry, DocNum, InvType, SumApplied) TO [portal_notify_reader];

-- only if the company uses payment installments
-- GRANT SELECT ON dbo.INV6 (DocEntry, DueDate, InstlmntID, InsTotal, PaidToDate) TO [portal_notify_reader];

-- belt and braces: an explicit DENY wins over anything granted to public or added later
DENY INSERT, UPDATE, DELETE, EXECUTE, ALTER ON SCHEMA::dbo TO [portal_notify_reader];
```

## Check afterwards

SAP B1 databases may grant rights to `public`, which every user inherits (UNVERIFIED for this server). Check the **effective** rights:

```sql
-- name: effective rights check (run in each company database, by the DBA)
EXECUTE AS USER = 'portal_notify_read';

SELECT permission_name FROM sys.fn_my_permissions(NULL, 'DATABASE') ORDER BY permission_name;
SELECT permission_name, subentity_name FROM sys.fn_my_permissions('dbo.OINV', 'OBJECT') ORDER BY permission_name, subentity_name;
SELECT IS_MEMBER('db_datareader') AS DataReader, IS_MEMBER('db_datawriter') AS DataWriter, IS_MEMBER('db_owner') AS Owner;

-- objects this user could change or execute: the expected result is no rows
SELECT o.name, p.permission_name
FROM sys.objects o
CROSS APPLY sys.fn_my_permissions(QUOTENAME(SCHEMA_NAME(o.schema_id)) + '.' + QUOTENAME(o.name), 'OBJECT') p
WHERE o.is_ms_shipped = 0 AND p.permission_name IN ('INSERT', 'UPDATE', 'DELETE', 'EXECUTE', 'ALTER')
ORDER BY o.name;

REVERT;
```

If the check shows write or execute rights inherited from `public`, **stop** and discuss with the SAP partner before changing anything that other users depend on.

## Removal

```sql
-- name: removal (company database, then master)
USE [AOPL_LIVE_BRANCH];
ALTER ROLE [portal_notify_reader] DROP MEMBER [portal_notify_read];
DROP ROLE [portal_notify_reader];
DROP USER [portal_notify_read];

USE [master];
DROP LOGIN [portal_notify_read];
```

## Connection details for the portal (the setting exists since Phase 5A; no login or value has been created)

- Setting: `Notifications:SapReadConnectionStrings:AOPL`, from user secrets or an environment variable. Never `appsettings.json` or the repository.
- Include `Encrypt=True`, `Application Name=SAPB1Portal-Notify`, `Connect Timeout=15`, `Max Pool Size=5`.
- `TrustServerCertificate=True` only if you confirm the server has no trusted certificate.
- It must be a **SQL login**. The portal refuses Windows authentication, `sa`, the application's login, the portal database's login, or a server or database other than the company's (write the server name exactly as in the company's own connection; `tcp:` may differ). Reading a replica would need a deliberate later change.
- Rotation: change the password, update the setting, restart the application. Failed checks show in the delivery log without server details.

## Questions for the DBA

1. May a database user be added to the SAP company database, and does the SAP partner's support agreement allow it?
2. Is SQL Server authentication enabled on the server? The portal requires a SQL login for this connection.
3. Is there a reporting copy or replica that should be read instead of the live database?
4. Will company copies, restores or SAP upgrades drop the user, and who recreates it?
5. What SQL Server version and compatibility level does the company database use?
