# Aquila SAP Business Hub - Complete Manufacturing User Manual

Version 1.0 | Production Planning, BOM, Work Orders, Job Cards, Material Management, Batch Traceability and Closure

This Markdown file is the editable source of `Aquila_SAP_B1_Portal_Complete_Manufacturing_User_Manual.pdf`. Rebuild the PDF with `python build_user_manual_pdf.py` (needs ReportLab and Pillow). Screenshots are in `manual-images/` and are real captures of the portal running on made-up demonstration data.

---

# 1. About this manual

This manual describes how to run manufacturing in the **Aquila SAP Business Hub** (the SAP B1 Web Portal), screen by screen. It was written from the portal's own source code, its on-screen labels and its test runs. Where something is not built, it is marked **Not currently available / requires development** instead of being described as if it worked.

## 1.1 Who should read what

| You are | Read first |
|---|---|
| New production user | Chapters 2, 4, 5 and Exercise 1 |
| Production planner | Chapters 3, 4, 5 (including 5.11 MRP) and 8 |
| Store user | Sections 5.5 to 5.8 and Chapter 6 |
| Quality user | Chapter 9 |
| Administrator | Chapters 3, 12 and 13 |

## 1.2 The three rules that explain most of the portal

> **Rule 1 - SAP is read, the portal records.** Items, warehouses, batches and stock belong to SAP Business One and are only read. Everything manufacturing creates (work orders, job cards, movements, receipts, genealogy, closures) is stored in the Aquila portal database.

> **Rule 2 - Nothing is posted to SAP.** SAP posting is switched off. Screens show **Not posted** for portal movements. A portal receipt of finished goods does not yet appear as SAP stock.

> **Rule 3 - The server is the judge.** Buttons may be hidden or disabled to help you, but every quantity, batch, warehouse and permission is checked again on the server. A refusal always comes with a reason in plain words. Read it; it names the fix.

## 1.3 Screens used in this manual

All manufacturing screens are under the left menu **Manufacturing**. Screens are grouped as follows (names are exactly as shown in the menu).

| Group | Screens |
|---|---|
| Masters | Item Master, Bill of Materials, BOM Explorer, Operation Master, Workstation Master, Routing Master, Department Master, Shift Master, Production Calendar, Operator Assignment, Manufacturing Settings |
| MRP | Material Initiate, MRP Dashboard, MRP (Material Planning), MRP Runs & Approvals, Item Planning (Make / Buy), MRP Proposals (in this order) |
| Planning | New Production Plan, Production Plans, Capacity Planning, Gantt Planning, Open Supply, Inventory by Warehouse, Material Availability |
| Production Execution | Work Orders, Closure Approvals, Job Cards, My Job Cards, Shop Floor, Material Requests, Material Transfer, Transfer Documents, Material Issue, Material Consumption, Material Return, Production Entry, Finished Goods Receipt, Stock Movement, Batch Traceability, Production Gantt, PPC Control Tower, Workstation Calendar, SAP Production Orders |
| Quality | Quality Templates, Quality Inspection, Scrap Entry, Rework Orders |
| Reports | Manufacturing Reports, System Status |

> **Not currently available / requires development:** *Workstation Group* and *Subcontracting Orders* appear in the menu only as "planned"; they are not links and have no function yet. A stand-alone Warehouse master does not exist in the portal (warehouses are SAP's).

---

# 2. Manufacturing fundamentals

Each concept below is explained in the same way: what it is, why it is needed, where it lives in the portal, how it connects to other documents, and an example. The running example is a small factory making **FG-001** (a finished product) from raw materials **RM-A** and **RM-B** (all quantities are made up).

## 2.1 The items

**Item Master.** The list of everything the company buys, makes or sells. *Where:* Manufacturing > Masters > **Item Master**. It shows *every item in the SAP company, read only*, with stock totals over all warehouses. Items are created and changed in SAP Business One, not in the portal. *Connection:* BOMs, work orders, transfers and receipts all point to item codes from here. *Example:* RM-A, RM-B and FG-001 must exist in SAP before anything can be planned.

**Raw Material (RM).** An item that is bought and consumed. *Example:* RM-A, 2 KG per unit of FG-001. It is stocked in a raw-material warehouse and is the input of a BOM line.

**Semi-Finished Goods (SFG).** An item that is made and then used by a later step. *Where:* an ordinary item that has a BOM of its own, or an operation output item (Method C, see 5.9). *Example:* SF-001 is made from RM-001 and RM-002, then used in FG-001.

**Finished Goods (FG).** The item a work order makes and the warehouse receives. *Example:* FG-001.

> The portal does not store an "item type" field for RM/SFG/FG. The role of an item is decided by how it is used: an item with a BOM that is made is manufactured; one that is only a BOM component is a material. Item Planning (Planning method: Manufacture, Purchase, Subcontract, NonPlanning) records how MRP should plan it.

## 2.2 How a product is described

**BOM (Bill of Materials).** The recipe: finished item, BOM quantity, and the components with their quantities (and optionally the operations). *Where:* **Bill of Materials** (editor with tabs *Overview, Items, Operations, Configuration, Costing, Work Orders, Instructions, Versions, History*). SAP BOMs are read from SAP and cannot be changed; **portal BOMs** are made and versioned in the portal.

**BOM Version.** Every change of an active BOM is made as a **New version**; BOM statuses are *Draft, Active, Inactive, Archived*. Only an *Active* portal BOM, inside its effective dates and with at least one component, can make a work order. A work order keeps an immutable copy of the BOM version it was made from, so a later version never changes it.

**Routing.** The reusable list of operations (steps) for a product: sequence, operation, workstation, mandatory, quality check required, allow overlap, remarks. *Where:* **Routing Master**. A BOM may carry its own operations; a routing is used when the BOM has none.

**Operation.** One step of making something, such as Mixing or Filling. *Where:* **Operation Master** (code, name, standard setup and run time, default workstation, department).

**Workstation.** A machine or work place where an operation is done. *Where:* **Workstation Master**. Only *Active* workstations can be assigned to new work.

**Workstation Group.** Not currently available / requires development (listed in the menu as "planned").

**Shift.** The working period of a workstation (start time, end time, break). *Where:* **Shift Master**.

## 2.3 The documents of production

**Production Plan.** A plan made from sales orders (Planning > **New Production Plan**, **Production Plans**): Draft, Planning, Review, Approved. Plans live in the portal; nothing is written to SAP.

**Work Order (WO).** The order to make a quantity of one item from one BOM. Numbered like **WO-001093**. Lifecycle: Draft > Released > In progress > Completed > Closed (also On hold and Cancelled).

**Job Card.** The work order's instruction for **one operation** (one card per operation), done at a workstation by an operator. Only work orders using *Job cards* execution have them.

**Material Request.** A request from a job card for material; a store user approves it and transfers the material.

**Material Transfer.** Moving material from the source warehouse to the work order's WIP warehouse (to the work order, or to a specific job card). *Where:* Material Transfer, Transfer Documents.

**Material Issue.** Handing material from WIP to an operation. *Where:* **Material Issue**. In *Job card* transfer mode there is no separate issue step: the transfer to the card is the WIP availability.

**Material Consumption.** Recording the material **actually used**. *Where:* **Material Consumption**, or the work order's Material Consumption action.

**Material Return.** Sending unused material back from WIP. A reason is required. *Where:* **Material Return**.

**Production Entry.** Recording **how much was made**: good quantity, rejected quantity, production date, operator. *Where:* **Production Entry** (work orders without job cards) or the job card's completion form.

**Process Loss.** Good production that never reaches stock (evaporation, trimming). It is entered on the finished goods receipt, is not received, and does not count as accepted production.

**Scrap.** Rejected units or material lost at an operation. *Where:* Quality > **Scrap Entry**. Every rejected unit is scrapped or sent to rework once.

**Rework.** Rejected units sent back for repair. *Where:* Quality > **Rework Orders**. Recovered units count as good output.

**Quality Inspection.** A check against a template (numeric limits or pass/fail). *Where:* Quality > **Quality Templates**, **Quality Inspection**. A step marked for quality cannot be completed until its latest inspection has passed.

**Finished Goods Receipt (FG receipt).** Putting good units into the finished goods warehouse, once per production report (or recovered rework), with a batch if the item is batch-managed. *Where:* **Finished Goods Receipt**.

**Batch Management.** Items managed by batch carry a batch number, quantity, and optional manufacturing and expiry date. SAP batches are only read; a **new** batch is created at finished goods receipt.

**Batch Genealogy.** The recorded link between the input batches consumed and the output batch they went into. *Where:* **Batch Traceability** and the receipt's **Batch origin** action.

**WIP (Work In Progress).** Material that has left the stores for production and has been neither consumed nor returned.

**Work Order Finish.** The action that sets the order to *Completed* (production is done).

**Work Order Closure.** A second, separate action that reconciles everything and freezes the result (*Closed*).

**Closure Approval.** The approval an approver gives when closing needs it (variances or carried WIP). The requester can never approve their own request.

**Closure History.** The list of closings, each with a frozen, tamper-checked snapshot.

## 2.4 Differences that matter

| Compare | Difference |
|---|---|
| **BOM vs Routing** | The BOM says *what* is needed (components and quantities). The routing says *how* it is made (operations in order, at which workstation). A BOM can carry both. |
| **Work Order vs Job Card** | The work order is the whole order (item, quantity, warehouses, status). A job card is one operation of it. |
| **Material Transfer vs Material Consumption** | Transfer moves material to WIP; it is still not used. Consumption records what was really used. They are separate activities. |
| **Production Entry vs Finished Goods Receipt** | A production entry records that units were made. A receipt puts the good units into the finished goods warehouse (with a batch). Entering production does not receive stock. |
| **Finish vs Close** | Finish completes execution (*Completed*). Close reconciles and freezes (*Closed*), after Closure Review. |
| **Manufacturing Method vs Material Transfer Mode** | Method (A, B or C) says how production is reported. Transfer mode (against Work order, against Job card, or skipped) says how material reaches WIP. They are set independently in *Manufacturing configuration*. |
| **RM vs SFG vs FG** | RM is bought and consumed. SFG is made and consumed by a later step. FG is made and received into stock. |

---

# 3. First-time master setup

Set up in this order. Each step needs the one before.

| Step | Screen (Manufacturing menu) | Why first |
|---|---|---|
| 1 | Items and warehouses in **SAP** (read in Item Master) | All other documents refer to them |
| 2 | Department Master | Shifts and workstations point to departments |
| 3 | Shift Master | Workstations point to a shift |
| 4 | Workstation Master | Operations and routings use workstations |
| 5 | Production Calendar | Holidays and maintenance limit scheduling |
| 6 | Operation Master | Routings use operations |
| 7 | Routing Master | A BOM without its own operations uses one |
| 8 | Bill of Materials | Work orders are made from an active BOM |
| 9 | Item Planning (Make / Buy) | MRP defaults |
| 10 | Manufacturing Settings | Company-wide closure and receipt rules |

## 3.1 Item Master (SAP-owned, read only)

1. Open **Manufacturing > Masters > Item Master**.
2. Search *Item code or name*. Check that the raw materials, semi-finished and finished items exist and are active.
3. Batch management, stock UOM and inventory management are SAP item settings. The portal reads them; to change them, use SAP Business One.

**Item Planning (portal).** Open **MRP > Item Planning (Make / Buy)** to record, per item: *Planning enabled, Planning method, Default BOM, Default warehouse, Lead time, Safety stock, Minimum order quantity, Maximum order quantity, Order multiple, Preferred supplier, Process loss percent*. These are portal planning settings; they never change SAP.

## 3.2 Warehouses (SAP-owned)

The portal has no warehouse master. Warehouses are chosen on documents and must exist in SAP (the server checks). A work order uses these warehouses, all shown in **Manufacturing configuration**:

| Warehouse | Used for |
|---|---|
| Source warehouse | Where raw material is taken from (default "as in BOM") |
| WIP warehouse | Where transferred material waits for production (needed for transfers) |
| Finished goods warehouse | Where good units are received (needed to release) |
| Scrap warehouse | Optional, for scrap |

## 3.3 Department Master and Shift Master

**Department Master** fields: *Code* (cannot be changed later), *Name*, *Description*, *Manager / supervisor*.

**Shift Master** fields: *Code, Name, Start time, End time, Break (minutes), Department*. An end time before the start time means the shift crosses midnight. Active shifts of one department cannot overlap. The list shows *Working hours*.

1. Open **Shift Master** and press the add button.
2. Enter Code `DAY`, Name `Day shift`, Start `08:00`, End `17:00`, Break `60`, choose the Department, save.

## 3.4 Workstation Master

Open **Workstation Master**. Fields: *Code, Name, Type, Department, Location, Machine code, Machine name, Capacity, Capacity UOM, Capacity per hour, Number of operators, Shift, Working hours per day* (empty = hours of the shift), *Setup time (minutes), Machine cost rate per hour, Labour rate per hour* (empty = labour cost not calculated), *Overhead rate per hour, Work center, Machine category, Supported operations* (operation codes), *Efficiency %* (100 = standard time), *Minimum batch quantity, Maximum batch quantity, Number of shifts, Maintenance status* (OK, Due, Under maintenance), *Remarks*. Status: *Active, Inactive, Maintenance, Blocked*.

> A missing rate makes a cost **UNKNOWN**, never zero (see Chapter 11).

## 3.5 Production Calendar and availability

**Production Calendar** ("Holidays, shutdowns and maintenance") holds entries of type *Holiday, Shutdown, Maintenance, ExtraWorkingDay* with *From date, To date* (and a workstation for maintenance). Holidays and extra working days apply to the whole plant. **Workstation Calendar** shows daily capacity, machine availability today and maintenance windows per workstation. **Operator Assignment** assigns existing portal users as *Operator* or *Supervisor* to departments and workstations.

## 3.6 Operation Master and Routing Master

**Operation Master** fields: *Code, Name, Description, Operation type, Default workstation, Department, Standard setup time, Standard run time, Time unit (Minutes/Hours), Sequence*.

**Routing Master**: open **Routing Master**, add a routing: *Routing code, Routing name, Item code (from SAP), SAP production BOM, Effective date, Expiry date, Remarks*. Then add steps. Per step: *Operation, Workstation, Mandatory, Quality check required, Allow overlap, Instructions, Step remarks*; use *Move up / Move down* for the sequence. *Allow overlap* lets the next step start on the good units already handed over; without it a step starts only when every card of the previous mandatory step is Completed.

## 3.7 Bill of Materials

1. Open **Manufacturing > Masters > Bill of Materials** and create a portal BOM.
2. **Overview**: *Finished item, BOM quantity* (the quantity the BOM makes), *Version, Effective from, Effective to, Owner, Remarks, Multi-level BOM*.
3. **Items** tab: per component *Component, Quantity, Scrap %, Rate, Amount, Warehouse, Operation*. Components may be raw materials or semi-finished items.
4. **Operations** tab: *Seq, Operation, Workstation, Setup min, Run min / batch, Batch size, Fixed time, Hour rate, Mandatory, Quality, Overlap, After seq*.
5. Save, then **Activate**. Later changes: **New version**. Other actions: *Deactivate, Reactivate, Archive*.

**Worked example and the calculation.** BOM of FG-001, BOM quantity 1: RM-A 2 KG, RM-B 1 KG. A work order for 100 units:

```
per unit  = line quantity / BOM quantity
required  = per unit x work order quantity
RM-A: 2 / 1 x 100 = 200 KG
RM-B: 1 / 1 x 100 = 100 KG
```

If the BOM quantity is 10 and the line is 20 KG, the per-unit quantity is 2 KG. The BOM's *Scrap %* is kept per line and shown as the work order's *Scrap allowance*. The same explosion engine is used by MRP, production plans and costing.

**Multi-level.** With *Multi-level BOM* switched on (on the BOM, or in the work order dialog), a sub-assembly that has its own default BOM is replaced by its own materials, recursively, and a loop is refused. With it off, the sub-assembly is a single component.

![Bill of Materials, Work Orders tab: the work orders made from a BOM, with the demand they are planned against.](manual-images/wo-03-bom-work-orders.png)

## 3.8 Manufacturing Settings (company-wide)

Open **Manufacturing > Masters > Manufacturing Settings**. A user without Edit permission sees them read-only. The receipt checkbox saves as soon as you tick it; the closure tolerances are saved with their Save button. Every change is audited.

| Setting | Default |
|---|---|
| Require finished goods receipt before work order finish | Off |
| Require zero WIP before closing | On |
| Allow closure with production quantity variance / tolerance % | Off / 0 |
| Allow closure with material variance / tolerance % | Off / 0 |
| Approval for production quantity, material and cost variance | On |
| Cost variance tolerance % | 0 |
| Allow reopening / Approval for reopening | On / On |

![Manufacturing Settings: the receipt rule and the closure settings.](manual-images/mc-07-manufacturing-settings.png)

---

# 4. Choosing how a work order runs

Two independent choices define how production runs. Do not mix them up.

| Choice | Where set | Options |
|---|---|---|
| **Manufacturing method** | Work order wizard (*Execution mode*) and *Manufacturing configuration* | **A** Without job cards. **B** Job cards, finished goods received at the work order. **C** Semi-finished goods at each operation. |
| **Material transfer mode** | *Manufacturing configuration* | *Transfer material against* **Work order** or **Job card**; or tick **Skip material transfer to WIP** (no transfer). Plus *Backflush*: **Manual**, **BOM**, **Transferred material**. |

On the work order, open **Overview**, find the **Manufacturing configuration** panel and press **Configure**. The panel is editable only while the work order is *Draft*, or *Released* with no production reported. After that the settings are fixed.

| Method | Execution | What it means in the portal |
|---|---|---|
| **A · Without job cards** | *Direct (reported on the work order)* | Production is reported on the work order. Material is transferred to WIP (or taken straight from stock when transfer is skipped) and consumed manually or by backflush. |
| **B · Job cards, finished goods at the work order** | *Job cards per operation* | Each operation is worked on a job card. Completing a job card never receives finished goods; the good output of the last operation is received on the work order. |
| **C · Semi-finished goods at each operation** | Job cards + *Semi-finished goods per operation* | Each operation except the last produces its own semi-finished item into WIP; the next consumes it. Only the last produces the finished item. |

Valid combinations: Method A can transfer against the work order or skip transfer (the *Job card* choice is offered only to job card orders). Methods B and C can use any transfer mode.

---

# 5. Manufacturing workflows

The portal has one lifecycle for every work order:

> **Draft > Released > In progress > Completed (Finish) > Closed (Close)**, with *On hold* and *Cancelled* as side states.

The example used in this chapter: **10 units of FG-001**, BOM quantity 1: **RM-A 2 KG** and **RM-B 1 KG** per unit, so the order needs **20 KG of RM-A and 10 KG of RM-B**. Use test items and test warehouses only.

## 5.1 Create the work order (all methods)

There are two ways in.

**From a BOM (recommended).** Open **Bill of Materials**, open an *Active* BOM, choose **Create > Work Order**. The dialog fixes the item, BOM version and operations, and you set: *quantity to manufacture, Planned against (an open SAP sales order line, or none), planned start date, expected delivery date, source / WIP / finished-goods warehouses, Use multi-level BOM, execution (job cards or direct)*. The materials table, operation time and cost estimate refresh as you type. Press **Create work order**: a **Draft** work order is saved and opened.

![The Create Work Order dialog on a BOM: quantity, warehouses, execution, and the materials the server calculates.](manual-images/wo-01-create-dialog.png)

**From the wizard.** Open **Work Orders** and press **New work order** (saved as a draft; nothing is reserved or written in SAP). Fields: *Approved plan line, Quantity, Execution mode, Planned start, Due date, Priority, Remarks*.

Planned against a sales order line, the quantity cannot exceed what is still free:

```
remaining = open qty in SAP - on production plans - on BOM work orders - covered by MRP
```

Over-planning is refused on the server with the figures in the message. The same request sent twice creates one work order.

## 5.2 Release (all methods)

On the Draft work order press **Release** (job card orders also offer **Release without job cards**). The server checks, and reports every problem at once: quantity above zero; materials present; operations each with an active workstation (job card mode); the BOM version Active; finished goods warehouse set (and WIP warehouse when transferring); warehouses exist in SAP; the sales order line still open. For job card orders the release creates **one job card per operation, in sequence**. A second release is refused, so nothing is made twice.

![A released job card work order: one job card per operation.](manual-images/p2-01-released-job-cards.png)

## 5.3 Workflow 1 - Manufacturing without job cards (Method A)

**Setup:** Execution mode *Direct*; *Transfer material against* **Work order**; Backflush **Manual**.

| # | Do this | Where | Fields / button | Expected result |
|---|---|---|---|---|
| 1 | Check masters | Item Master, BOM | RM-A, RM-B, FG-001; active BOM | Items found, BOM *Active* |
| 2 | Create work order | BOM > Create > Work Order | Quantity `10`, warehouses, execution *Direct* | Draft WO |
| 3 | Check configuration | WO > Overview > Manufacturing configuration | Method **A** shown | "A · Without job cards" |
| 4 | Release | WO header | **Release** | Status *Released*, no job cards |
| 5 | Transfer material to WIP | Manufacturing > Production Execution > **Material Transfer** | pick the WO; *Movement type* Transfer; *Material* RM-A; *Batch*; *Movement quantity* `20`; then RM-B `10`; or open the work order's **Material Transfer** tab and press **Transfer All**, which opens one *Material Transfer for Manufacture* document that proposes every pending component | In WIP: RM-A 20, RM-B 10; movement shows *Not posted* |
| 6 | Issue to the operation | **Material Issue** | **Issue all in WIP** or per material | Material issued from WIP |
| 7 | Consume | **Material Consumption** | RM-A `20`, RM-B `10` (actual) | Consumed recorded |
| 8 | Return any unused material | **Material Return** | *Return reason* required | Unused material leaves WIP |
| 9 | Report production | **Production Entry** | pick WO; on the ready step press **Report production**; *Good quantity* `10`, *Rejected quantity* `0`, *Production date*, *Operator* | Good 10; status *In progress* |
| 10 | Quality (if required) | Quality > **Quality Inspection** | template; results | Inspection *Passed* |
| 11 | Receive finished goods | **Finished Goods Receipt** | pick WO; batch fields; **Receive** | Receipt FG-nnnnnn; received 10 |
| 12 | Complete | WO header | **Complete** (checked on the server; the same checks as Finish) | Status *Completed* |
| 13 | Closure Review | WO header | **Closure Review / Close** | Review opens (Chapter 11) |
| 14 | Close | in the review | **Close work order** | Status *Closed*; Closure History |
| 15 | Trace | **Batch Traceability** | the FG batch | Origin shown if recorded |

**Backflush.** If Backflush is **BOM**, the final report consumes what the BOM needs for the good quantity; if **Transferred**, it consumes from what was transferred to WIP. Then steps 6-7 are not entered by hand.

**Validations to expect.** Transfer cannot exceed what the work order needs, or what is free in stock. Only what is in WIP can be issued. Only issued material can be consumed. Production takes only what the step before handed over, and nothing is over-produced.

**Common errors.** "only X is in WIP to issue" - transfer first. "not yet received" at Finish with the setting on - receive first. "Batch is expired / on hold" - choose another batch.

## 5.4 Workflow 2 - Manufacturing with job cards (Method B)

**Setup:** Execution mode *Job cards per operation*; transfer against **Work order** or **Job card**. Prerequisites: workstations (active), shift, routing or BOM operations.

1. Create the work order (5.1) with *Job cards per operation*.
2. **Release**. One job card per operation appears on the **Job Cards** tab and in **Manufacturing > Production Execution > Job Cards**.
3. **Sequence.** A card starts only when every card of the previous *mandatory* step is Completed, unless the operation is marked **Allow overlap** (then it may start on the good units already handed over). The card shows "Previous / this / next".
4. Open the card (**Job Cards**, or **My Job Cards** / **Shop Floor** for operators). Buttons by status: Released: **Start**; In progress: **Pause**, **Complete**; Paused: **Resume**, **Complete**. A paused card records a reason.
5. In *Job card* transfer mode the card starts only when all its components have been transferred to it.
6. **Complete** opens the completion form: *Good quantity, Rejected quantity, Production date, Operator*. Time logs feed actual minutes and cost.
7. Material (see 5.5 and 5.6), quality, then receipt and finish as below.
8. **Finish** (replaces Complete in job card mode); the dialog is titled *Finish WO-nnnnnn* and its button is **Finish work order**. The check lists blocking items with links; see 11.8.
9. Receive finished goods (5.8), then Closure Review and Close.

![A job card that cannot start yet: step 20 waits for step 10; the Previous / This / Next operation panel and the Request material and Start buttons.](manual-images/p2-02-job-card-waiting.png)

![The first operation completed: the next card can now start.](manual-images/p2-03-first-operation-completed.png)

**How quantities reach the cards.** Components belong to the operation the BOM gives them; **a component the BOM ties to no operation belongs to the first operation**, so no unit is counted on two cards. For 10 units: if RM-A (20 KG) is on operation 10 *Mix* and RM-B (10 KG) on operation 20 *Fill*, card 10 gets 20 KG of RM-A and card 20 gets 10 KG of RM-B. Each card works on the quantity the previous step handed over.

## 5.5 Workflow 3 - Material transfer against the Work order

Use when material is prepared for the whole order. 

1. **Material Transfer**, pick the work order, *Movement type* Transfer, choose *Material*, *Batch* (from the shared batch selector) and *Movement quantity*; or press **Transfer All** on the work order's Material Transfer tab to transfer every pending component in one document.
2. The material moves from the source warehouse to the WIP warehouse. WIP = Transferred - Returned - Consumed - Scrapped.
3. **Material Issue** hands it from WIP to the operation; **Material Consumption** records actual use; **Material Return** sends unused quantity back (reason required).
4. At closing, any WIP left blocks (default) or needs approval.

```diagram:wo-transfer
```

## 5.6 Workflow 4 - Material transfer against the Job card

Use when each operation receives its own material and traceability by card matters.

1. On the job card press **Request material**; this creates a **Material Request** (Production Execution > **Material Requests**). A store user opens it, approves it and transfers the material to the work order's WIP warehouse **for that card**. On the job card's materials panel a store user can also press **Transfer without request**.
2. **Transfer documents** (page *Material Transfer for Manufacture*) list the transfers by card and batch.
3. **There is no separate "Issue all" step.** The transfer to the card *is* the WIP availability.
4. **Consumption** is recorded on the job card, or from the work order's **Material Consumption** action. It is always stored against the card and the batch. Room = transferred - returned - consumed, per card and per batch. A card cannot use another card's or another work order's material. Consumption is allowed once the card has started, including after it is Completed. A card does not need 100% consumption to complete.
5. **Returns** go through the card's return, with a reason; a line cannot return more than the card's batch still holds.
6. The card's **Material Balance** tab shows Required, Transferred, Consumed, Returned, Available in WIP, Remaining, Pending transfer and Batches in WIP.

```diagram:jc-transfer
```

## 5.7 Workflow 5 - No material transfer

**Supported.** Tick **Skip material transfer to WIP** in *Manufacturing configuration*. Then:

- there is no WIP transfer; material is **issued straight from the source warehouse** and then consumed on the work order;
- the transfer choice is fixed to the work order, and Backflush *Transferred* is not offered (use *Manual* or *BOM*);
- at closing, WIP = Issued - Consumed - Scrapped;
- batches are chosen with the same batch selector when you issue.

```diagram:no-transfer
```

## 5.8 Finished goods receipt (all methods)

1. Open **Production Execution > Finished Goods Receipt**, or follow the *Receive finished goods* link in a Finish or Closure review message; the work order is then **already chosen**.
2. The panel **Ready to receive into <warehouse>** lists every production report with good units still to receive.
3. For a batch-managed item set **Receipt batch mode**: **New batch** (*New batch number, Batch manufacturing date, Batch expiry date*) or **Existing batch** (*Existing batch number*). Duplicate batch numbers are refused.
4. Enter *Process loss* if any (it is not received), then press **Receive** on the production line. The receipt is stored once per report; a repeated click cannot make a second receipt. A failed final inspection stops the receipt.
5. The receipt appears in the register as **FG-nnnnnn** with quantity, process loss, warehouse, batch, cost, quality and SAP status (**Not posted**). A receipt can be reversed with a reason by an approver.

![Finished Goods Receipt opened from the Finish dialog's *Receive finished goods* link: the work order is already chosen and the production lines to receive are listed.](manual-images/mc-08b-receive-finished-goods-opened.png)

```diagram:fg-receipt
```

## 5.9 Workflow 6 - Semi-finished and multi-level BOM

The portal does **not** create separate work orders for sub-assemblies automatically. There are two supported approaches.

**(a) Explode the sub-assembly into one work order.** Switch on **Multi-level BOM**. FG-001 (SF-001 x 1, RM-003 x 0.5 KG) with SF-001 (RM-001 x 2 KG, RM-002 x 1 KG) then needs, per unit, RM-001 2, RM-002 1, RM-003 0.5. One work order consumes the raw materials; no SF-001 stock is involved.

**(b) Make the semi-finished item first.** Create SF-001's own BOM, create and run its work order, **receive SF-001 into stock with a batch**, then create FG-001's work order with SF-001 as a component and consume that batch.

> **Limitation.** A semi-finished batch received in the portal can be chosen as a *component* of another work order only after it exists in SAP stock, because batch selection reads SAP and posting is disabled. Until then, link the batches by recording the genealogy where the batch is consumed (Chapter 8).

Genealogy across levels: record **Batch origin** on each receipt; the trace then walks FG batch > SF batch > RM batch (up to 12 levels).

```diagram:multilevel
```

## 5.10 Workflow 7 - Operation-wise semi-finished output (Method C)

**Supported.** Tick **Semi-finished goods per operation** (job card orders only). Then type, for each operation except the last, the **SAP item code** of its output (the last operation produces the finished item). Reporting good output on operation N puts the output item into WIP and the next operation consumes it. The work order's semi-finished panel lists each movement ("Produced into WIP" / "Consumed by next step"). Semi-finished quantities are portal records used to control the next operation; they are **not posted to SAP**. Otherwise the cards behave as in Workflow 2.

## 5.11 Workflow 8 - MRP to production

1. **Create/run.** An MRP run is made from a sales order (MRP is also started automatically from sales orders). Open **MRP > MRP Runs & Approvals**, or **MRP Dashboard**.
2. **Review** the tabs of the MRP: *Overview, Make / Buy Decisions, Sales Order Demand, Production Requirements, Purchase Requirements, Material Requirements, BOM Explosion, Stock Availability, Calculation Details, Exceptions, Versions, Audit History.* Demand, stock, incoming supply and net requirement are all shown.
3. **Decide** per line in *Make / Buy Decisions*:

| Decision | Make | Buy | Rule |
|---|---|---|---|
| Make | N | 0 | Needs a usable BOM; components are exploded for N |
| Buy | 0 | N | Never exploded |
| Both | M | N - M | Needs a BOM; exploded for M only |

   make + buy always equals the net requirement. Item Planning's method is only the default suggestion.
4. **Save, Recalculate** (needed when the decision changed), **Submit** (refused while a line is undecided or stale), **Approve MRP** (approver only; the approved version is frozen).
5. **On approval the portal creates:** a production plan from the make quantity, a **draft Work Order** sized to the make quantity only, and a **draft Purchase Request** (PRQ-nnnnnn) for the buy quantity. The purchase manager reviews, approves, then converts it to draft portal purchase orders (PPO-nnnnnn). No SAP purchase order is created.
6. **Re-running is safe.** Each request line has a unique source reference, so a re-run adds only the missing difference.

> **MRP approval does NOT:** start production, reserve machines, issue materials, or post anything to SAP.

```diagram:mrp
```

---

## 5.12 MRP with minimum order quantity, warehouse minimum / maximum and forecast

This section describes what MRP reads from SAP and how it changes the suggested quantity. Nothing here posts to SAP: SAP is only read.

### Menu names and order

The MRP menu is, in this order: **Material Initiate**, **MRP Dashboard**, **MRP (Material Planning)**, **MRP Runs & Approvals**, **Item Planning (Make / Buy)**, **MRP Proposals**.

* **Material Initiate** (`/ppc/mrp`) is the screen that calculates material requirements for the sales order lines you chose. It used to be called "MRP (Material Planning)".
* **MRP (Material Planning)** (`/ppc/demand`) is where you choose the open sales order lines (and, optionally, forecast). It used to be called "Sales Order Planning". Only the names and the order changed; every address still works.

![The MRP menu in its new order.](manual-images/mrp-levels-01-menu.png)

### What MRP reads from SAP

| Needed for | SAP field (Item Master / warehouse stock) | Shown in the portal as |
|---|---|---|
| Minimum order quantity | `OITM.MinOrdrQty` | MOQ |
| Order multiple | `OITM.OrdrMulti` | Order multiple |
| Whether stock levels are kept per warehouse | `OITM.ByWh` ("Manage Inventory by Warehouse") | Manage by warehouse |
| Item-level minimum / maximum | `OITM.MinLevel`, `OITM.MaxLevel` | Min / Max |
| Warehouse minimum / maximum / required | `OITW.MinStock`, `OITW.MaxStock`, `OITW.MinOrder` | Warehouse min / max / required |
| Item group (filter) | `OITB` through `OITM.ItmsGrpCod` | Item group |

If SAP holds no value (zero or empty) the portal shows nothing and applies nothing. It never invents a minimum, maximum or MOQ.

### Minimum order quantity and order multiple

* Net requirement 0 gives suggested quantity 0, however large the MOQ is.
* If the net requirement is below the MOQ, the suggested quantity is raised to the MOQ; then it is rounded **up** to the order multiple. It is never rounded down.
* Both figures are shown: **Net requirement** (what is really needed) and **Suggested quantity** (what to buy), with an **adjustment reason** such as *"Net requirement is 75. Minimum order quantity is 100. Suggested quantity adjusted to 100."*
* An item that is only **made** gets no purchase MOQ. For *Both*, MOQ applies to the bought part only.
* The supplier's minimum on the item decision is used when the Item Master has none.

### Warehouse minimum / maximum

* If SAP says **Manage Inventory by Warehouse** for the item, MRP uses that warehouse's minimum / maximum / required levels and that warehouse's available, committed, incoming and production supply.
* If it does not, MRP uses the item-level minimum / maximum, or its existing behaviour, and the explanation says which one was used.
* **Replenish to** (on the planning rules bar): *Minimum* (default), *Maximum* or *Required level*. The shortfall to that target is added to the net requirement.
* Stock, committed quantity and incoming supply are each counted once. A level is never added on top of a safety stock that is already deducted.
* Levels are applied to items MRP is already planning (items in the demand tree). Items with no demand are not scanned for replenishment.

### Include Forecast

On **MRP (Material Planning)** tick **Include Forecast** (off by default). MRP then adds forecast demand read from SAP's forecast (`OFCT` / `FCT1`) for the delivery date range you selected, less what sales orders have already consumed of it, so demand is not counted twice.

* The screen shows, per item: sales order demand, forecast, consumed forecast, remaining forecast and total demand.
* If SAP has no forecast for the period, nothing is added and the screen says so. Forecast is never made up.
* The setting is saved with the run, so you can see afterwards whether forecast was included. An approved MRP is frozen: changing the setting later does not alter it.
* The forecast horizon follows the delivery dates of the selected lines; with no dates it looks 180 days ahead.

![MRP (Material Planning): the Include Forecast option.](manual-images/mrp-levels-02-planning-forecast.png)

### Reading the result

Filters: warehouse, item, item group, Make / Buy / Both, manage by warehouse, has min/max, has MOQ, forecast included. Each item has a **Calculation** explanation that lists, in words, the demand, stock, committed, incoming, level used, MOQ and multiple, and the final suggestion.

### Before and after (illustration)

| | Before | After |
|---|---|---|
| Net requirement 75, MOQ 100 | suggest 75 | suggest 100, reason shown |
| Net requirement 110, multiple 25 | suggest 110 | suggest 125 |
| Net requirement 0, MOQ 100 | 0 | 0 |

> **Limitation:** in the Vipra company SAP currently has no minimum, maximum, MOQ or forecast values, so these rules show no change there until the values are entered in SAP.

## 5.13 Series Creation and document numbering

**Administration > Series Creation** has two tabs.

* **SAP series (read-only).** SAP numbers its own documents (Purchase Order, Sales Order, Delivery, invoices and so on). The tab lists SAP's series for the chosen document type: name, prefix, next number, locked / manual / open, and the default. The portal **cannot create, edit, lock or change the default of a SAP series**; do that in SAP Business One (Administration > System Initialization > Document Numbering). The portal never writes to SAP's numbering tables and never shows a portal series as applied to SAP.
* **Portal series.** Numbering for records that live only in the portal. In this version that is the **Bill of Materials**. When a portal series is active and the default, a new BOM takes its code from it (for example `BOM-000042`); with none, BOMs keep the standard `BOM-000001` numbering. Work orders, job cards, material requests and the other portal documents are numbered from their own record id and are listed as *not configurable*.

![SAP series, read-only.](manual-images/series-01-sap.png)

![Portal series.](manual-images/series-02-portal.png)

### Creating a portal series

1. **New series.** Choose the document type, enter a code and name, prefix, separator, starting number, optional ending number, number length, financial year and effective dates.
2. The **Next number preview** updates as you type. It is an illustration: another user may take that number first.
3. **Save.** The first series for a document type becomes its default. Tick *Make this the default* to change it later, or use **Make default** in the list. Exactly one series per document type and company is the default.
4. **Deactivate** removes it from use (it stops being the default). Once numbers are issued, prefix, separator, length and starting number are frozen.
5. **History** / **Audit log** show every creation, change, activation, default change and allocation, including failed allocations (for example, a series that has reached its ending number).

The server refuses a duplicate code, and two series with the same prefix and overlapping number ranges. Numbers are handed out one at a time under a lock, so two users saving at once never receive the same number. A number is used only if the document is saved; a failed save does not burn it.

![A new portal series with the live preview.](manual-images/series-03-new.png)

### Choosing a series on a Purchase or Sales document

The Purchase and Sales create forms show a **Series** field with the SAP series that are open (not locked, not manual). The default is preselected. Users with the permission *Select Series in Documents* can pick another; others see the default and a note. The form shows SAP's next number as an illustration only: **SAP assigns the real document number when the document is created**, and the number shown afterwards is SAP's own.

![The Series field on a purchase order form.](manual-images/series-04-document-form.png)

### Permissions

Module **Series**: *View*, *Create*, *Edit*, *Activate*, *SetDefault*, *SelectInDocuments*. Give them in **Administration > Roles**. Administrators have all of them.

---

# 6. Production execution: materials and batches

## 6.1 Work order and job card controls (reference)

| Where | Control | Effect |
|---|---|---|
| Work order header | **Release**, **Release without job cards** | Releases; may create job cards |
| Work order header | **Hold**, **Resume**, **Cancel order** | Side states; cancelling needs a reason and no material in WIP or received goods |
| Work order header | **Complete** (direct orders) / **Finish** (job card orders) | Sets *Completed* after server checks |
| Work order header | **Material Consumption** (job card orders) | Opens the consumption dialog for every card |
| Work order header | **Closure Review / Close**, **Closure History**, **Reopen** | Chapter 11 |
| Work order tabs | Overview, BOM Components, Operations & Routing, Job Cards, Material Transfer, Material Consumption, Production Entries, Quality Inspection, Scrap & Rework, Costing, Connections, Audit History | One tab per activity; **Connections** links every related document |
| Job card | **Start**, **Pause**, **Resume**, **Complete** | Execution; tabs Overview, Material Balance, Material Requirements, Material Requests, Material Transfers, Material History, Time Logs, Operation Details, Costing, Production History, Connections, Audit Trail |

![The work order page: the action bar, the tabs and the manufacturing configuration.](manual-images/mc-01-work-order-actions.png)

![Connections tab: every document linked to the work order, each opening its own page.](manual-images/wo-02-connections.png)

## 6.2 Material Requests

*Production Execution > Material Requests.* Requests come from job cards. Open a request, **approve** it (needs the Approve permission) and transfer the material to the work order's WIP warehouse. An open material request blocks closing.

## 6.3 Material Transfer

*Production Execution > Material Transfer* (register of transfers and the form), **Transfer Documents** (the *Material Transfer for Manufacture* documents). The rule is: a transfer cannot exceed what the work order needs, or what is free in stock. Every movement records item, batch, source and destination warehouse, quantity, work order, job card, operation, user, time, type and reason, and shows **Not posted** (nothing is sent to SAP).

## 6.4 Batch selection (shared selector)

All material screens use the same batch selector. It reads SAP stock and shows, per batch: available quantity, reserved quantity, warehouse and expiry; batches are sorted by **earliest expiry first**. You can split a quantity over several batches. You **cannot type a batch number** where an existing SAP batch must be chosen.

The server refuses a batch that is: of another item or warehouse; short of stock; **expired**; **locked**; or whose quality status is **Failed, On hold or Rejected** (the selector shows it unselectable, with the reason). Returns are never blocked by quality status. Requests are protected against double submit by a request key, and concurrent requests are serialised.

## 6.5 Material Issue, Consumption and Return

| Screen | What it does | Rule |
|---|---|---|
| **Material Issue** | Hands material from WIP to an operation | Only what is in WIP can be issued. Not used in *Job card* transfer mode. |
| **Material Consumption** | Records the quantity actually used | Only issued material (or, in job card mode, material in the card's WIP) can be consumed, and only by an operation that is ready. |
| **Material Return** | Sends unissued material back from WIP | A **reason is required**. |
| **Stock Movement** | Register of every movement, newest first | Original and reversal rows are both listed. |

A wrong movement is corrected with **Reverse**; it is never deleted. A reversal is refused while later movements depend on it ("reverse those first"). A **closed** work order refuses new consumption, transfers and returns.

**Job card mode consumption.** Press **Material Consumption** in the work order header. The dialog lists every card's components with their batches; enter the quantity actually used per line, add a reason if needed, and save. Quantities above the card's WIP are refused. A user who may only return material sees only the Return tab.

![Material Consumption dialog for job card orders: every card's components with their batches.](manual-images/mc-03-consumption-dialog.png)

---

# 7. Production reporting, scrap, rework and receipt

## 7.1 Production Entry

*Production Execution > Production Entry.* Pick the work order. The table lists each step with *State, Handed over, Pending, Why not*. On a **ready** step press **Report production** (direct orders) and enter *Good quantity, Rejected quantity, Production date, Operator*. For job card orders the entry is made by **completing the job card**. Rules: a step takes only what the previous step handed over; nothing is over-produced. A production entry does **not** receive stock. A production report can be reversed with a reason by an authorised user; reversed reports are left out of every total.

## 7.2 Scrap and process loss

- **Scrap Entry** (Quality > Scrap Entry): rejected units or material lost at an operation. Every rejected unit is scrapped or sent to rework once. For material scrap you may name the **batch** it came from (its WIP is reduced). Scrap with **no batch** is saved as **Unallocated** and shown as an exception; the portal never assigns it to a batch for you.
- **Process loss** is entered on the finished goods receipt (*Process loss*). It is not received, is not accepted production, and shows up as a production variance at closure.

## 7.3 Rework

Quality > **Rework Orders**: rejected units sent back for repair. A rework order may name the batch it is for. Completing it accounts for every unit; recovered units count as good output and can be received. If the recovered units go into a **different batch**, the parent-child link is recorded in the genealogy (type *Rework*). An open rework order blocks Finish and closing. Rework has no operations, materials or job cards of its own.

## 7.4 Finished Goods Receipt

Covered in 5.8. Key points: one receipt per production report (or recovered rework); batch **New** or **Existing**; a failed final inspection stops the receipt; the receipt can be reversed (with reason) by an approver, and reversing it also reverses its genealogy lines.

---

# 8. Batch genealogy and traceability

## 8.1 What is recorded

The portal stores a **genealogy** only where an operator recorded it: which input batches, and how much of each, went into an output batch. Nothing is split proportionally or assumed. Where nothing was recorded, the screen says *no recorded input batch* and shows a warning; a link is never invented.

## 8.2 Recording input batches for a finished batch

1. Receive finished goods into a batch (5.8).
2. On the receipt row (work order > **Production Entries** tab > receipts table, or Finished Goods Receipt) press **Batch origin**.
3. Choose, from the batches **this work order actually consumed**, the input batches and the quantity of each that went into this output batch. The quantity may not exceed *consumed minus already allocated to other outputs*.
4. Save. Wrong lines are corrected with **Reverse** (reason required); the original stays visible as *Reversed*.

Refused by the server: a batch the work order did not consume; over-allocation; a duplicate active line; a batch made from itself; a circular lineage; any change on a **closed** work order (reopen it first). Permissions: allocation needs Create, reversing an allocation needs Approve.

## 8.3 The Batch Traceability screen

*Production Execution > Batch Traceability.* Enter a **batch number** and **item code** and search.

| View | Shows |
|---|---|
| **Overview** | Stock, SAP documents, portal movements, quality, inspections, scrap, rework, genealogy, origin, warnings. The *work order level* block is labelled **not an allocation**. |
| **Forward** | From a raw or semi-finished batch: every downstream work order, operation and output batch, to further levels. |
| **Backward** | From a finished batch: the input batches consumed, and further back through semi-finished batches. |
| **Movement register** | Every transfer, issue, consumption, return, receipt and scrap of the batch, filterable, sortable and paged, with CSV export. Reversed rows stay visible; each row says whether it is SAP-posted or **portal only**. |

A batch reached by two paths is drawn once ("shown above"). Depth is limited to 1-12 levels (default 6) and nodes to 10-1000 (default 200); a **truncated** or incomplete trace is flagged.

![Batch Traceability, Overview.](manual-images/batch-overview-1440x900.png)

![Batch Traceability, Forward trace: from an input batch to the output batches.](manual-images/batch-forward-1440x900.png)

![Batch Traceability, Backward trace: from a finished batch to its input batches.](manual-images/batch-backward-1440x900.png)

![Batch Traceability, Movement register (original and reversed rows stay visible).](manual-images/batch-register-1440x900.png)

## 8.4 Worked example

```
RM batch RM-BATCH-001  ->  WO-000500 (Job card, operation Mix)  ->  FG batch FG-BATCH-001
```

- **Which finished batches did RM-BATCH-001 affect?** Batch Traceability: search RM-BATCH-001, open **Forward**; every FG batch with a recorded allocation appears.
- **Which raw materials went into FG-BATCH-001?** Search FG-BATCH-001, open **Backward**.
- **Quality complaint on FG-BATCH-001:** Backward trace to list the input batches; for each, open the Overview to see inspections and Hold / Release / Reject events; Forward trace from a suspect input batch lists every other finished batch it reached; put a suspect batch **On hold** (needs PPC Edit) to block further use. Release or Reject needs the Approve permission, with a reason.

## 8.5 Traceability reports

*Manufacturing Reports > Traceability*: Batch Genealogy, Batch Consumption, Finished Goods Batch Origin, Quality Batch History, Batch Scrap and Rework. Each has search, date range, paging and CSV export, and reads only recorded data.

---

# 9. Quality

1. **Quality Templates** (Quality > Quality Templates): define what to check. A *numeric* parameter passes between its minimum and maximum; a *pass/fail* parameter passes when the inspector says so. Templates are typed, for example *Incoming* (a material) or *InProcess* (an operation).
2. **Quality Inspection**: on the work order's **Quality Inspection** tab (or Quality > Quality Inspection) open **New inspection**: choose the *Template*, the *Operation* (in-process) or *Material* (incoming), the *Sample quantity*, enter each parameter's result and save. An inspection can name one or more **batches**, with inspected, accepted and rejected quantity per batch.
3. A step marked **Quality check required** cannot be completed until its latest inspection passed. A **failed final inspection** stops finished goods receipt and closing until a newer inspection passes.
4. **Batch quality status** is the newest of the batch's inspection result and its Hold / Release / Reject events. Failed, On hold and Rejected batches cannot be selected, transferred, issued or consumed.
5. **Scrap** and **Rework** are in Chapter 7.

> **Not currently available / requires development:** supplier quality scoring, sampling plans and a dedicated quality-manager approval workflow.

---

# 10. Reports

*Manufacturing > Reports > Manufacturing Reports.* Choose a report; use the filters; export with the CSV button.

| Group | Reports |
|---|---|
| Production | Work Order Summary, Planned vs Actual Production, Production Achievement, Production Delay Report, Production Reconciliation Report, Operator Performance, Job Card Summary, Production Register, Operation Efficiency, Workstation Utilization, Machine Utilization, Downtime Report, Production Costing Report |
| Planning | Capacity Overload Report, Schedule Revision Report |
| Materials | Material Requirement Report, Material Shortage Report, Material Transfer Report, Material Consumption Report, Work Order Consumed Materials, Material Variance Report, Stock in WIP, Material Return Report, Material Movement Report |
| Quality | Quality Report, Scrap Report, Rework Report |
| Traceability | Batch Genealogy Report, Batch Consumption Report, Finished Goods Batch Origin Report, Quality Batch History, Batch Scrap and Rework Report |

Other views: **Production Dashboard**, **PPC Control Tower**, **Production Gantt**, **Gantt Planning**, **Capacity Planning**, **System Status**.

---

# 11. Work order Finish and Closure

## 11.1 Four different things

| Term | Meaning | Screen |
|---|---|---|
| **Production completion** | Units were reported good (production entries / job cards) | Production Entry, job card |
| **Finish** | Execution is over: status becomes **Completed**. Checked on the server. | **Finish** (job card orders) / **Complete** (direct) |
| **Closure Review** | A read-only reconciliation of everything, calculated on the server | **Closure Review / Close** on a *Completed* order |
| **Close** | Freezes the reconciliation as a snapshot; status **Closed** | **Close work order** inside the review |

A closed order refuses consumption, transfers, returns, reversals, job card work, production entries, receipt changes, scrap, rework, inspections, amendments and scheduling. **Only Completed > Closed is possible.**

## 11.2 Finish checks (job card mode)

The Finish dialog (button **Finish work order**) lists **blocking** items (each with a link to fix it), items that **need a reason** (closing short needs a reason and the Approve permission) and **notes**. Blocking: a mandatory job card not completed or still running; nothing produced; an open rework order; a quality step without a passed inspection or a failed final inspection; material issued and not used; a transfer whose SAP posting is pending or failed; and, if consumption is manual, a card that produced but recorded no consumption of a component it received. With the manufacturing setting *Require finished goods receipt before work order finish* **on**, good units not yet received also block Finish.

![Finish dialog with a blocking item and the Receive finished goods link.](manual-images/mc-08-finish-waits-for-receipt.png)

## 11.3 Closure Review: the eight sections

Open a *Completed* work order and press **Closure Review / Close**.

| Section | What it checks |
|---|---|
| **Readiness** | State and blocking items, with a link to fix each |
| **Production** | Planned, Good, Rejected, Remaining, Over-produced, Received, Process loss, Pending receipt |
| **Material** | Per component: BOM required, planned, transferred, issued, consumed, returned, scrapped, variance |
| **WIP** | Every remaining balance with job card, batch, warehouse, origin |
| **Quality** | Open QC, failed final inspection, quality hold, rejected units without disposition, open rework |
| **Cost** | Material, machine, labour/overhead, scrap and rework; planned against actual |
| **Approval** | Approval reasons, request and decision |
| **Notes** | Information that does not block |

**Formulas (calculated on the server):**

```
Planned   = Good + Rejected + Remaining - OverProduced
Good      = Received + ProcessLoss + PendingReceipt
Accepted  = Good - ProcessLoss
Production variance % = (Accepted - Planned) / Planned x 100
Actual use = Consumed + Scrapped
Material variance % = (Actual use - Planned required) / Planned required x 100
Cost variance % = (Actual total - Planned total) / Planned total x 100  (only when cost is complete)
```

Only **Posted** movements count; reversed reports and cancelled rework are left out.

![Closure Review, Readiness section.](manual-images/cl-01-review-readiness-1440x900.png)

![Closure Review, Material section.](manual-images/cl-02-review-material-1280x720.png)

![Closure Review, Cost section.](manual-images/cl-03-review-cost.png)

## 11.4 The variance outcomes

| Outcome | Meaning |
|---|---|
| **No variance** | The figure is exactly as planned |
| **Within tolerance** | A variance exists but is allowed by the tolerance setting (it is still shown) |
| **Needs approval** | An approver must approve before closing |
| **Blocked** | The variance is not allowed and approval is off; closing is refused |
| **Unknown** | A rate or time log is missing. The figure is shown as **UNKNOWN, never as zero**; with approval on, unknown cost needs approval |

Closure **remarks are required** whenever an outcome is not "No variance". Overall readiness states: *Blocked, Approval required, Pending approval, Approved with variance, Ready, Closed*.

## 11.5 How to resolve each problem

| Problem | What to do |
|---|---|
| Finished goods not yet received | Press the **Receive finished goods** link; the Finished Goods Receipt screen opens with the work order chosen; select or create the batch; press **Receive**; then return and press **Recalculate** |
| Material consumption variance | Record the actual consumption (Material Consumption) or approve the variance; a -100% variance means nothing was recorded as consumed |
| Unknown cost | Fill in the missing workstation rates or time logs; otherwise obtain approval and give remarks |
| Remaining WIP | Return it (Material Return) or consume it; or, if zero-WIP is switched off, carry it with approval |
| Quality hold / failed inspection | Re-inspect until a newer inspection passes, or Release the batch (approver) |
| Unrecorded scrap / rejected units | Make a Scrap Entry or a Rework Order for every rejected unit |
| Excess production | A surplus is a variance (12 good for a plan of 10 is +20%) and needs approval or tolerance |
| Missing batch allocation | Record **Batch origin** on the receipt (Chapter 8); unallocated scrap is shown as an exception |
| Pending job cards | Complete or cancel every job card |
| Reversed or cancelled documents | They are excluded; check the *Notes* section lists them |

![Closure blocked because material is still in WIP, with a link to Material Consumption.](manual-images/cl-06-blocked-by-wip.png)

**Always press Recalculate after any related document changes.** An approval is bound to the exact figures; if a document changes, the request goes **Stale** and cannot be used to close.

## 11.6 Approval, close, history and reopen

1. **Request approval**: press **Request approval to close with these variances** and give an explanation. The request (WOC-nnnnnn) needs *Edit* on work orders.
2. **Approve / Reject**: another user with the *Approve* permission uses **Manufacturing > Production Execution > Closure Approvals** (a comment is required). **The requester can never decide their own request.**
3. **Close work order** inside the review. The server recalculates, checks the fingerprint you reviewed, and writes one snapshot. Concurrent closings produce exactly one.
4. **Closure History** shows each closing (version number) with its frozen snapshot, approvals and an integrity check (a changed snapshot is reported as not intact).
5. **Reopen** (Closed orders; needs Edit): enter a reason and explanation; with approval on, an approver must approve; the order returns to **Completed**. Reopening is refused if any movement already has an SAP posting state other than *Not posted*. After a reopen, every open closure request becomes stale and a second closing is a new version.

![Approval requested to close with variances.](manual-images/cl-09-approval-requested.png)

![Closure Approvals.](manual-images/cl-11-approvals-1440x900.png)

![Closure History with two closing versions.](manual-images/cl-15-history-two-versions-1440x900.png)

## 11.7 Example based on WO-001093 (reading only; its data was not changed)

The Closure Review of **WO-001093** (planned 1,000 units, good 1,000, received 0, WIP 0, status Completed) shows:

- **Blocking:** "1000 good units are not yet received into 02-PLANT. Receive them before closing." Link: **Receive finished goods**.
- **Production variance 0%:** accepted production (good minus process loss = 1,000) equals the plan; the receipt is a separate check.
- **Material consumption variance -100%:** actual use is 0 against the required quantity, i.e. no consumption was recorded. This needs the real consumption recorded or an approval with remarks.
- **Cost UNKNOWN:** a rate or time log is missing. With approval on, this needs approval.

Order of work: (1) press **Receive finished goods**, choose or create the batch, press **Receive**; (2) record consumption; (3) **Recalculate**; (4) complete remarks and, if needed, approval; (5) **Close work order**.

## 11.8 Closure settings reference

![Closure settings on the Manufacturing Settings screen.](manual-images/cl-16-manufacturing-settings.png)

See 3.8. The tolerances must be between 0 and 100; a stale settings version is refused; a Store Manager cannot change settings.

---

# 12. Roles and permissions

## 12.1 How permissions work

Access is granted by an administrator to **roles**. For the Manufacturing module the permission keys are **PPC.View, PPC.Create, PPC.Edit, PPC.Delete, PPC.Approve and PPC.Operate**, and a role may additionally **deny** an action on a single page (for example Create on *work-orders*). Every action is checked again on the server: an unauthenticated call returns 401, a missing permission 403, an unknown record 404, a conflict or business-rule refusal 409.

> The portal does not ship fixed role names for production. The names below are the **reference roles** used to test the portal; your administrator defines the real ones. There is **no "Quality Manager" role** in the reference set: give a quality user View, Create and Edit on the quality pages.

## 12.2 Reference roles

| Role (reference) | Closest to | Permissions |
|---|---|---|
| Planner | Production Planner | View, Create, Edit, Delete |
| ProductionManager | Production Manager | View, Create, Edit, Delete, Approve, Operate (MRP approve denied) |
| Supervisor | Shop-floor supervisor | View, Create, Edit, Operate (no material transfers, no MRP or plans) |
| Operator | Production Operator | View, Operate |
| StoreManager | Store Manager | View, Create, Approve; denied Create/Edit/Approve on work orders, MRP, plans |
| PurchaseManager | Purchase Manager | View, Create, Edit; denied Create/Edit on work orders, job cards, MRP, plans |
| MrpApprover | MRP approver | View, Create, Edit, Approve |
| MrpViewer | Read-only | View |
| Administrator | Administrator | Full access |

## 12.3 What each action needs

| Action | Permission the server requires |
|---|---|
| Open any manufacturing screen and read | View |
| Create a work order, create a request, receive finished goods, record batch origin, record consumption (job card orders, from the work order) | Create (on the page: work orders) |
| Release, hold, resume, complete or finish a work order; request closure; reopen; change manufacturing settings | Edit (work orders / settings) |
| Start, pause, complete job cards | Job card permissions; operators use Operate; Store Manager is refused |
| Return unused job card material | Create on *material-transfers* |
| Approve a material request | Approve |
| Reverse a finished goods receipt or a batch allocation; Release or Reject a held batch | Approve |
| Hold a batch | Edit |
| Close short (finish with units outstanding) | Approve |
| Approve or reject a closure or reopen request | Approve on work orders (never your own request) |
| Approve an MRP | Approve on *mrp-runs* |
| Work purchase proposals, approve and convert purchase requests | Per the purchase pages (Purchase Manager) |

---

# 13. Troubleshooting

Always read the message on the screen first; the server names the cause. The columns: what you see, likely cause, how to diagnose, the fix. **Contact the administrator** when the fix needs a permission, a master record in SAP, a setting or a database action.

| # | What you see | Likely cause | Diagnose | Fix | Administrator? |
|---|---|---|---|---|---|
| 1 | Work order cannot be created | BOM not Active, outside dates, no components; over-planned sales order line; no quantity | The dialog disables **Create** with the reason; the server message lists figures | Activate the BOM or reduce the quantity | If no permission |
| 2 | BOM is missing | Item has no portal or SAP BOM; wrong item | Bill of Materials list, filter by item | Create and **Activate** a BOM | Yes, for SAP BOMs |
| 3 | BOM is inactive | Status Draft, Inactive or Archived | BOM header status | **Activate** or **Reactivate**; or a **New version** | No |
| 4 | No job cards generated | Released with **Release without job cards**; Direct mode; no operations | Job Cards tab; Manufacturing configuration | Use the BOM/routing operations and release a new order; direct orders have no cards | No |
| 5 | Job card cannot start | Previous mandatory step not Completed; (job card transfer) components not all transferred | Card shows "Previous / this / next" and the reason | Finish the previous card, or transfer the material | No |
| 6 | Job card cannot complete | Quality check required and no passed inspection; quantity above what the previous step handed over | Message on the card | Inspect (Chapter 9); correct the quantity | No |
| 7 | Wrong operation sequence | Sequence in BOM/routing; overlap not allowed | Operations & Routing tab | Fix the BOM or routing for the **next** order; mark *Allow overlap* where allowed | Planner |
| 8 | Material transfer blocked | More than needed or free; WIP warehouse not set; closed order | Message shows the figures | Reduce quantity; set the WIP warehouse before release | If SAP warehouse missing |
| 9 | Batch not available | Expired, locked, Failed / On hold / Rejected, other warehouse, depleted | The selector shows the reason on the row | Choose another batch; Release the batch (approver) | If SAP batch is locked |
| 10 | Insufficient stock | SAP free stock lower than the need | **Material Availability** | Wait for stock or transfer less | Purchasing |
| 11 | Material consumption blocked | Not issued or not in the card's WIP; card not started; another card's material; closed order | Material Balance tab | Transfer or issue first; use the right card | No |
| 12 | Material return blocked | No reason; more than WIP; closed order | Message | Enter a reason; reduce quantity | No |
| 13 | Production entry error | Above what the previous step handed over; over-production; step not ready | Production Entry table *Why not* column | Report less; complete the previous step | No |
| 14 | Finished Goods Receipt screen not opening | You lack **Create** (the form is hidden); order not Released / In progress / Completed | Menu > Finished Goods Receipt; the receive panel needs Create | Ask for permission; the *Receive finished goods* link opens the screen with the order chosen (fixed in this version) | Yes (permission) |
| 15 | Finished goods cannot be received | Failed final inspection; no good report to receive; duplicate or missing batch; warehouse not set | The *Ready to receive* panel is empty or the message names it | Re-inspect; check production reports; choose New/Existing batch correctly | No |
| 16 | Work order cannot finish | A mandatory card open; open rework; failed quality; WIP not issued; (setting on) receipt pending | Finish dialog lists each item with a link | Follow each link | No |
| 17 | Work order cannot close | Any blocker in Closure Review; approval missing or stale; remarks missing | Readiness section | Resolve, **Recalculate**, request approval | If approver needed |
| 18 | Closure approval required | A variance or unknown cost needs approval | Approval section | **Request approval**; another user approves in Closure Approvals | Approver |
| 19 | Unknown cost | Missing workstation rate or time log | Cost section shows UNKNOWN | Fill the rates; or approve with remarks | Master data owner |
| 20 | WIP remaining | Material transferred and not consumed or returned | WIP section with link | Consume or return it | No |
| 21 | Batch genealogy missing | Batch origin never recorded; historic data | Trace shows "no recorded input batch" | Record **Batch origin** while the order is open; history cannot be reconstructed | No |
| 22 | Permission denied (403) | Role lacks the permission or a page denies it | Message "Refused" | Request the permission | Yes |
| 23 | API error / page does not load | API not running, login expired, stale version (409) | Reload; **System Status** screen | Sign in again; reopen the document and retry | If the API is down |

---

# 14. Practical exercises

> **Use test data only.** Prefix every item, warehouse and batch with `TEST-` and run the exercises in a test company or on the demonstration preview (made-up data, no SAP). Portal documents are never deleted; to clean up, **reverse** movements and receipts, then **Cancel** the work order (cancelling needs a reason, no material in WIP and no received goods). A closed order stays as history; do not use live orders.

Common test data: items `TEST-RM-A`, `TEST-RM-B`, `TEST-FG`; BOM quantity 1: A 2 KG, B 1 KG; warehouses `TEST-RM` (source), `TEST-WIP`, `TEST-FG`; 10 units; so **A = 20 KG, B = 10 KG**.

## Exercise 1 - Simple manufacturing without job cards
**Objective:** run Method A end to end. **Prerequisites:** items, warehouses and an Active BOM. **Steps:** create the work order (Execution *Direct*, quantity 10) > Release > transfer 20 + 10 > Issue > Consume 20 + 10 > **Report production** 10 good > Receive finished goods > Complete > Closure Review > Close. **Expected:** WO status Closed; Good 10, Received 10; material variance 0; cost may show UNKNOWN until rates exist. **Reports:** Work Order Summary, Production Reconciliation. **Validation:** the receipt FG-nnnnnn exists with status *Not posted*. **Cleanup:** none needed; the order is closed; use another order for the next exercise.

## Exercise 2 - Manufacturing with job cards
**Objective:** run Method B. **Prerequisites:** two operations (Mix, Fill) on active workstations in a shift. **Steps:** create from the BOM with *Job cards per operation* > Release (two cards) > start card 10 > complete it with 10 good > start card 20 > complete > Finish > receive > Closure > Close. **Expected:** the second card cannot start before the first completes; status *Completed* after Finish. **Validation:** Job Card Summary lists both cards. **Cleanup:** as Exercise 1.

## Exercise 3 - Work order level material transfer
**Prerequisites:** *Transfer material against* Work order. **Steps:** on the Material Transfer tab press **Transfer All**; check WIP = 20 and 10; consume 19 of A; return 1 of A with a reason. **Expected:** WIP A = 0; consumption 19; return 1. **Validation:** Stock in WIP report shows nothing left. **Cleanup:** Reverse the return and consumption if you want to repeat.

## Exercise 4 - Job card level material transfer
**Prerequisites:** *Transfer material against* Job card. **Steps:** release; open card 10's **Material Requests** and request RM-A; as a store user approve and transfer 20; start the card; consume 20 from the work order's **Material Consumption**; try to consume RM-B on card 10 (refused: not its component). **Expected:** Material Balance shows Required 20, Transferred 20, Consumed 20, WIP 0. **Validation:** Batch Consumption report shows the card and batch.

## Exercise 5 - No material transfer
**Steps:** tick **Skip material transfer to WIP**, Backflush **BOM**, release, report 10 good. **Expected:** the final report consumes 20 and 10 automatically from the source warehouse; no WIP. **Validation:** Stock Movement shows Issue and Consumption rows with source warehouse and no transfer.

## Exercise 6 - Multi-level BOM
**Prerequisites:** SF-001 with its own BOM; FG-001 BOM with SF-001 1 and RM-003 0.5. **Steps:** create the work order with **Multi-level BOM** on and compare the materials with it off. **Expected:** on = raw materials of SF-001 plus RM-003; off = SF-001 as one line.

## Exercise 7 - Semi-finished production
**Steps:** make a work order for SF-001, receive it with batch `TEST-SF-1`; create FG-001's work order consuming SF-001. **Expected and caveat:** SF-001 can be picked as a component only when it exists in SAP stock (Limitation, 5.9); in a test company where it does not, record the link with **Batch origin**. Also try Method C: tick **Semi-finished goods per operation** and name the output item of operation 10.

## Exercise 8 - Batch genealogy
**Steps:** receive FG into new batch `TEST-FG-001`; press **Batch origin**; allocate TEST-RM-A batch 20 KG; open Batch Traceability, Backward for `TEST-FG-001`, Forward for the RM batch; try to allocate more than consumed (refused). **Expected:** the tree shows RM batch > WO > FG batch with the quantity. **Reports:** Batch Genealogy, Finished Goods Batch Origin.

## Exercise 9 - Scrap and process loss
**Steps:** report 10 good and 1 rejected; make a **Scrap Entry** for the rejected unit; on the receipt enter process loss 0.5; receive. **Expected:** Accepted = 9.5; scrap recorded once; a scrap of material with no batch shows **Unallocated**. **Validation:** Closure Review production variance is negative and needs approval.

## Exercise 10 - Quality hold and approval
**Steps:** put the RM batch **On hold** (Batch Traceability); try to transfer it (refused with the reason); **Release** it as an approver (reason). Then fail a final inspection and see the receipt stop; pass a newer inspection. **Expected:** blocked and unblocked as described.

## Exercise 11 - Finished Goods Receipt
**Steps:** from a Completed work order with goods not received, open Closure Review and press **Receive finished goods**. **Expected:** the Finished Goods Receipt screen opens with the work order **already selected** and the *Ready to receive* panel; choose *New batch*, enter `TEST-FG-002` and press **Receive** once; **Recalculate** the review: received now equals good. Pressing Receive twice cannot make a second receipt.

## Exercise 12 - Closure and reopening
**Steps:** record 9 good for a plan of 10; Finish with a reason (closing short needs Approve); open Closure Review; **Request approval**; sign in as a different approver, approve; close; read **Closure History**; **Reopen** with a reason; correct; close again (version 2). **Expected:** the first closing's snapshot stays; the second is version 2.

---

# 15. Workflow diagrams

The diagrams in this chapter are **diagrams drawn for this manual**, not screenshots.

{{diagrams}}

---

# 16. Glossary

| Term | Meaning |
|---|---|
| Backflush | Consuming material automatically at the final report (Manual, BOM or Transferred material) |
| Batch genealogy | Recorded input batches per output batch |
| BOM | Bill of Materials, the recipe |
| Closure snapshot | The frozen, hash-checked reconciliation made when closing |
| Direct | Work order without job cards |
| Finish | Complete execution; status Completed |
| Job card | One operation of a work order |
| Method A / B / C | Without job cards / Job cards / Semi-finished goods per operation |
| MRP | Material requirements planning |
| Portal only | Recorded in the portal; not posted to SAP |
| Process loss | Good production lost before stock |
| Request key | A unique code that makes a repeated click save once |
| SFG | Semi-finished goods |
| UNKNOWN | A figure that cannot be calculated because a rate or log is missing |
| WIP | Work in progress |

---

# 17. Final operational checklist

**Before releasing:** items exist in SAP; BOM Active; operations have active workstations; warehouses (finished goods, WIP) set; Manufacturing configuration checked (method, transfer mode, backflush).

**During production:** material transferred before use; batches chosen from the selector; consumption recorded as actually used; production reported per step; inspections passed; scrap and rework entered for every rejected unit.

**Before finishing:** no open job card, rework or request; consumption recorded; finished goods received (setting on).

**Before closing:** Closure Review has no blocker; Recalculate was pressed after the last change; remarks and approval in place; batch origin recorded.

**After closing:** read Closure History; trace the batches; keep the document numbers.

**Limitations to remember:** nothing is posted to SAP; Workstation Group and Subcontracting Orders are not built; genealogy exists only where recorded; a portal-received semi-finished batch can be a component only after it exists in SAP.
