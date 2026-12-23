# Service UI audit

Scope: the **frontend** Service module in `SAPB1WebPortal/frontend/sap-b1-web/src/features/service`. No migrations, no schema change, no new backend API, no change to SAP integration or existing business logic. No ERPNext. Nothing is committed or deployed.

**Status of the module:** every Service screen is a *design preview*. There is no Service backend, so no screen shows live data. Illustrative sample data lives only in `src/features/service/sample/` and is shown only when a person switches **Preview with sample data** on (the choice is kept per browser tab, default off).

> **Assumption to confirm:** the brief asks for "the 6 classifications" but does not list them, and none is defined elsewhere in the repo. The six used below are:
> **A** Reuse as is · **B** Exists, UI enhancement only · **C** Partly exists, extend it · **D** UI built (preview), backend missing · **E** Missing, backend needed before any UI · **F** Do not build (would duplicate something).
> If the intended set differs, only the last-but-one column of the gap table needs relabelling.

---

## 1. Existing masters (do not recreate)

| Master | Screen route | Owner of the data |
|---|---|---|
| Customers (+ detail) | `/customers`, `/business-partners/customers`, `/customers/:cardCode` | SAP B1 business partners |
| Suppliers (+ detail) | `/suppliers`, `/business-partners/suppliers` | SAP B1 |
| Items (+ detail) | `/items`, `/inventory/items`, `/items/:itemCode` | SAP B1 |
| Item planning data | `/ppc/items` | Portal (PPC) |
| BOM | `/ppc/bom`, `/ppc/boms`, `/production/boms` | Portal + SAP |
| Operations | `/ppc/operations` | Portal (PPC) |
| Workstations | `/ppc/workstations` | Portal (PPC) — factory machines only |
| Routings | `/ppc/routings` | Portal (PPC) |
| Shifts | `/ppc/shifts` | Portal (PPC) |
| Production calendar | `/ppc/calendar` | Portal (PPC) |
| Workstation calendar | `/ppc/workstation-calendar` | Portal (PPC) |
| Batch material categories | `/ppc/batch-material-categories` | Portal (PPC) |
| Distillation categories / vessels | `/ppc/distillation-categories`, `/ppc/distillation-vessels` | Portal (PPC) |
| Users, Roles | `/administration/users`, `/administration/roles` | Portal |
| Email notifications (rules, queue, recipients) | `/administration/email-notifications` | Portal |
| Reports Center | `/reports` | Portal |

Also reused by Service as links only: Sales Quotations, A/R Invoices, Deliveries, Inventory, Material Requests, Receivables.

## 2. Module and navigation structure

- Sidebar entry `service` in `src/layouts/navigation.ts` (icon Wrench, permission module `Service`), 18 children in 4 groups: **Overview**, **Operations**, **Contracts and customers**, **Quality and reporting**.
- Top-menu entry `service` in `src/layouts/shell/catalog.ts`, same four sections.
- Routes in `src/App.tsx` (all lazy): `service`, `service/tickets`, `service/assignment`, `service/calendar` (new in this pass), and `service/:page` which resolves through `pages/ModuleRoute.tsx` to a spec in `pages/modules.ts`. An unknown page redirects to the Control Tower.
- One sidebar entry, one top-menu entry, one route per screen. No other module was given a Service entry.

## 3. Reusable component inventory

**Reused from the portal (not copied):**

| Component | Used for |
|---|---|
| `features/ppc/shared` → `PageHeader` | Page title and actions |
| `components/StateViews` → `EmptyState` | Honest "nothing yet" states |
| Global CSS classes `panel`, `sheet`, `ctl`, `ctl-label`, `btn-primary`, `btn-secondary`, `btn-ghost`, design tokens (`ink-*`, `surface-*`, `border-*`, `brand-*`) | All styling, light and dark |
| `lucide-react` icons, Tailwind `dark:` variants | Icons and dark mode |

**Created for Service** (`src/features/service/kit`):

| Component | File | Purpose |
|---|---|---|
| `ServiceStatusBadge`, `StatusLegend`, `accentBar`, `SERVICE_STATUS` | `kit/status.tsx` | One colour + icon + label per status; colour is never the only signal |
| `ServicePage`, `Breadcrumbs` | `kit/parts.tsx` | Page frame |
| `PreviewBar`, `useSamplePreview` | `kit/parts.tsx` | "Design preview" notice and the sample-data switch |
| `KpiTile` | `kit/parts.tsx` | Summary tile, optional link |
| `AttentionPanel` | `kit/parts.tsx` | "Needs your attention": what is wrong, how many, next action |
| `SideDrawer` | `kit/parts.tsx` | Detail drawer (Escape, backdrop, close button; now traps Tab, focuses Close on open, returns focus on close) |
| `NeedsBackend` | `kit/parts.tsx` | States what backend work a screen is waiting for |
| `FOCUS_RING` | `kit/parts.tsx` | Shared keyboard-focus style |

Screens: `ControlTower`, `Tickets`, `AssignmentBoard`, `MaintenanceCalendar` (new), `ModulePage` + `ModuleRoute` + `modules.ts` (15 spec-driven screens).

## 4. Gap analysis

"DB entity" and "API" are **None** wherever the Service backend is missing; no table or endpoint was invented. "ERP dependency" means SAP B1 only.

| Module | Available | File path | DB entity | API | ERP dependency | Reusable components | UI enhancement | Missing | Recommended action | Class |
|---|---|---|---|---|---|---|---|---|---|---|
| Customers | Yes (portal) | `src/pages/Customers.tsx`, `CustomerDetail` | SAP business partner | Existing | SAP B1 | Existing list/detail | Add Service tab (tickets, contracts, equipment) to the existing detail page | Service data behind the tab | Extend, never a second customer master | C |
| Items / spare parts | Yes | `src/pages/Items.tsx`, `/inventory` | SAP items, stock | Existing | SAP B1 | Existing | None | Spare request flow | Reuse for parts picker | A |
| Users / Roles (technicians) | Yes | `/administration/users`, `/roles` | Portal users | Existing | None | Existing | Technician role/permission `Service` | Technician profile (skills, area) | Reuse login; add profile later | C |
| Email notifications | Yes | `/administration/email-notifications` | Portal | Existing | None | Existing | None | Service events as rule triggers | Reuse for escalations | A |
| Reports Center | Yes | `/reports` | Portal | Existing | Mixed | Existing | Add Service report category | Service datasets | Add entries, no new report host | C |
| Workstation / Calendar (factory) | Yes | `/ppc/workstations`, `/ppc/workstation-calendar` | Portal PPC | Existing | None | Calendar pattern | None | Customer equipment | **Do not reuse as the equipment register** (factory machines) | F |
| Manufacturing Work Orders | Yes | `/ppc/work-orders` | Portal PPC | Existing | SAP | — | None | — | **Do not reuse for Service work orders** | F |
| Control Tower | Preview | `pages/ControlTower.tsx` | None | None | None | `KpiTile`, `AttentionPanel`, `ServiceStatusBadge` | Done | Live counts | Wire to ticket/contract queries later | D |
| Tickets | Preview | `pages/Tickets.tsx` | None | None | None | `SideDrawer`, filters, status badge | Done (search, filters, drawer, keyboard) | Ticket tables, create/update API | Build backend first | D |
| Technician Assignment Board | Preview | `pages/AssignmentBoard.tsx` | None | None | None | `ServiceStatusBadge` | Done | Assignment API, availability | Backend | D |
| Maintenance Calendar | Preview | `pages/MaintenanceCalendar.tsx` | None | None | None | `SideDrawer`, `StatusLegend` | **Real month/week grid built** (sample only) | Visit data, drag-to-reschedule | Backend; add drag after | D |
| Work Orders | Preview | `pages/modules.ts` | None | None | None | `ModulePage` | Spec screen | Records + API | Backend | D |
| AMC Management | Preview | `pages/modules.ts` | None | None | Quotations/Invoices (SAP, link only) | `ModulePage` | Spec screen | Contract tables + API | Backend | D |
| Preventive Maintenance | Preview | `pages/modules.ts` | None | None | None | `ModulePage` | Spec screen | Schedule tables, visit generation | Backend | D |
| Corrective Maintenance | Preview | `pages/modules.ts` | None | None | None | `ModulePage` | Spec screen | Repair records | Backend | D |
| Breakdowns | Preview | `pages/modules.ts` | None | None | None | `ModulePage` | Spec screen | Breakdown flag, SLA timers | Backend | D |
| Installation & Warranty | Preview | `pages/modules.ts` | None | None | Deliveries/Items (SAP, link only) | `ModulePage` | Spec screen | Installation + warranty records | Backend | D |
| Equipment 360° | Preview | `pages/modules.ts` | None | None | Items (SAP, link only) | `ModulePage` | Spec screen | **Customer equipment register** | Backend; promote to a full page when data exists | D |
| Customer 360° | Preview | `pages/modules.ts` | None | None | SAP customers | `ModulePage` | Spec screen | Service data | Prefer a tab on existing Customer detail | D |
| Technician Management | Preview | `pages/modules.ts` | None | None | None | `ModulePage` | Spec screen | Skills, availability | Backend on top of Users | D |
| Spare Parts Requests | Preview | `pages/modules.ts` | None | None | Items/Inventory (SAP) | `ModulePage` | Spec screen | Request tables, stock issue | Backend | D |
| Pending Customer OTP | Preview | `pages/modules.ts` | None | None | None | `ModulePage` | Spec screen | OTP generate/verify, SMS/WhatsApp | Backend, later phase | E |
| SLA & Escalations | Preview | `pages/modules.ts` | None | None | None | `ModulePage` | Spec screen | SLA rules/timers | Backend; reuse email rules | D |
| Customer Feedback | Preview | `pages/modules.ts` | None | None | None | `ModulePage` | Spec screen | Feedback capture, tables | Backend | E |
| Reports & Analytics | Preview | `pages/modules.ts` | None | None | None | `ModulePage` | Spec screen | Service datasets | Add to Reports Center | D |

## 5. Duplicate-prevention notes

- Customers: Service must add a tab to the existing customer detail; there is no new customer master.
- Technicians: they are portal users with a role. No separate login or user table.
- Equipment: factory **Workstations** are not customer equipment, so a separate equipment register is genuinely needed — but it is not built here.
- Work orders: Service work orders are separate from `/ppc/work-orders`; the Service screen says so.
- Notifications and reports: reuse Email Notifications and Reports Center instead of Service-only copies.
- One nav entry and one route per screen; the old generic `calendar` spec in `modules.ts` is now shadowed by the dedicated route (it is still listed there and can be deleted without effect; left in place to keep this pass small).
- Sample data is imported only by Service screens, only inside this folder, and never merged with API results.

## 6. Proposed sidebar

```
Service
  Overview                       Control Tower · Tickets · Technician Assignment Board · Maintenance Calendar
  Operations                     Work Orders · Preventive · Corrective · Breakdowns · Installation & Warranty · Spare Parts Requests · Pending Customer OTP
  Contracts and customers        AMC · Equipment 360° · Customer 360° · Technicians
  Quality and reporting          SLA & Escalations · Customer Feedback · Reports & Analytics
```

This is what is in `navigation.ts` today. Suggested follow-up once data exists: move **Customer 360°** into the existing Customer detail and drop the separate entry.

## 7. Screen list

Control Tower, Tickets (drawer), Assignment Board, Maintenance Calendar (month/week grid + technician filter + visit drawer), Service Work Orders, AMC Management, Preventive Maintenance, Corrective Maintenance, Breakdown Management, Installation & Warranty, Equipment 360°, Customer 360°, Technician Management, Spare Parts Requests, Pending Customer OTP, SLA & Escalations, Customer Feedback, Service Reports & Analytics.

## 8. UI strategy

1. **Honest by default.** Empty states say what is missing; sample data is opt-in, labelled, and separate.
2. **Attention first.** The Control Tower leads with what needs action, each row with a count and a next step.
3. **One status language.** Same word, colour and icon everywhere; colour is never the only cue.
4. **Responsive.** Tables on desktop become cards on a phone; the calendar becomes a day list on a phone; drawers go full width.
5. **Accessible.** Visible focus ring on every interactive element, keyboard-operable rows and drawers, dark-mode pairs for every colour.
6. **Reuse before create.** Portal shared components and CSS first; new components only for Service-specific concepts.

## 9. Visual review findings (1440 / 820 / 390 px, light and dark)

Screenshots of all 18 screens at the three widths in light and dark were reviewed with the demo host (made-up data, no SAP). No horizontal page overflow at any width.

| Finding | Fix |
|---|---|
| In "Needs your attention" only the first row showed its severity bar. `divide-y` set the border colour on every later row and overrode the left bar colour. | Row dividers are now `border-b` on each row, so every row keeps its own colour. |
| The detail drawer did not move focus in, trap Tab or return focus. | `SideDrawer` focuses Close, keeps Tab inside, and returns focus to the opener. |
| Ticket rows, filter chips, mobile cards and the sample-data checkbox had no visible keyboard focus; rows opened on Enter only. | Shared `FOCUS_RING`; rows open on Enter and Space. |
| "Maintenance Calendar" was the generic spec page. | Replaced with a real month/week grid (sample data only). |

## 10. Remaining backend work

Everything the screens wait for: ticket, technician-assignment, visit/schedule, AMC contract, customer-equipment, warranty/installation, spare-request, SLA, OTP (generation, expiry, verification, SMS/WhatsApp) and feedback tables with their APIs; a `Service` permission set; Service datasets for the Reports Center; Service triggers for email notification rules. None of this was started.

## 11. Checks

| Check | Result |
|---|---|
| `npx tsc -b` | Passes, no errors |
| `npm run build` (tsc + vite) | Passes |
| `npm run lint` | **Cannot run**: the project has no `eslint.config.*` (ESLint 9 needs one). Not changed in this pass. |
| Full e2e (demo host, made-up data, no SAP), before the Service spec was edited by a second editor | 134 passed, 2 failed. Both failures were ambiguous locators in the new Service spec ("Close" also matched "Close with OTP"; "Week" also matched "Previous/Next week"), fixed with exact matches. |
| `tests/service-ui.spec.ts` after the fix, on a fresh build of the current source | 6 of 6 passed |
| Full e2e re-run after the fix | **Not repeated.** Only the Service spec was re-run; the other 130 specs were last run before the final edits and passed. |

Note: while this pass was running, another editor changed `ControlTower.tsx`, `Tickets.tsx`, `sample/data.ts`, added `kit/service.css`, and added two tests to `service-ui.spec.ts`. Those changes were kept as they were. Sections 3, 4 and 9 describe the module as this pass left it, so the Control Tower and Tickets rows may need a re-read.
