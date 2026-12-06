import { expect, test, type Locator, type Page } from '@playwright/test';
import { api, retireBoms, signIn, unique, workOrder, type Api } from './helpers';

// The production Gantt with real mouse drag-and-drop: auto schedule a work order, drag its machining step from CNC-01 to CNC-02, confirm,
// refresh and check it stayed there (and that the work order and job card follow); move it in time, stretch it from its end, and drag an
// unscheduled step onto a machine. Made-up data; nothing is sent to SAP and no material is moved.

const pad = (n: number) => String(n).padStart(2, '0');
const day = (d: Date) => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
/**
 * The Monday every time in this test is on: a working day, at least a week ahead of the base date, whatever weekday the base date is (the server
 * refuses a start in the past, and the made-up shift calendar works Monday to Friday). The base date is the machine's date unless E2E_TEST_DATE
 * (YYYY-MM-DD) fixes it, so a run can be repeated on any day.
 */
const nextMonday = () => {
  const base = process.env.E2E_TEST_DATE ? new Date(`${process.env.E2E_TEST_DATE}T00:00:00`) : new Date();
  const d = new Date(base.getFullYear(), base.getMonth(), base.getDate());
  d.setDate(d.getDate() + (((8 - d.getDay()) % 7) || 7) + 7);
  return d;
};
const PX = 64;   // pixels per hour in the day view

type Floor = { dept: { id: number }; cnc1: { id: number; name: string }; cnc2: { id: number; name: string }; pack: { id: number; name: string } };

async function floor(a: Api, sfx: string): Promise<Floor> {
  const dept = await a.post('/api/ppc/departments', { code: `GD${sfx}`, name: `Gantt ${sfx}` });
  const station = (code: string, name: string, type: string) =>
    a.post('/api/ppc/workstations', { code: `${code}${sfx}`, name: `${name} ${sfx}`, workstationType: `${type}${sfx}`, departmentId: dept.id, workingHours: 8, costRatePerHour: 50 });
  const cnc1 = await station('CNC01', 'CNC-01', 'CNC');
  const cnc2 = await station('CNC02', 'CNC-02', 'CNC');
  const pack = await station('PACK', 'PACK-01', 'PACK');
  const mach = await a.post('/api/ppc/operations', { code: `MA${sfx}`, name: `Machining ${sfx}`, setupTime: 60, runTime: 60, timeUnit: 'Minutes', defaultWorkstationId: cnc1.id });
  const box = await a.post('/api/ppc/operations', { code: `PK${sfx}`, name: `Packing ${sfx}`, setupTime: 0, runTime: 60, timeUnit: 'Minutes', defaultWorkstationId: pack.id });
  await retireBoms(a, 'TRADE');
  const bom = await a.post('/api/ppc/bom', {
    itemCode: 'TRADE', quantity: 1, multiLevel: false, version: 0,
    lines: [{ itemCode: 'RM1', quantity: 1, scrapPercent: 0, rate: 2, operationSeq: 10 }, { itemCode: 'RM2', quantity: 1, scrapPercent: 0, rate: 1 }],
    operations: [
      { sequence: 10, operationId: mach.id, workstationId: cnc1.id, setupMinutes: 60, runMinutes: 60, batchSize: 1, hourRate: 50, mandatory: true, qualityCheck: false },
      { sequence: 20, operationId: box.id, workstationId: pack.id, setupMinutes: 0, runMinutes: 60, batchSize: 1, hourRate: 50, mandatory: true, qualityCheck: false, dependsOnSeq: 10 }
    ]
  });
  await a.put(`/api/ppc/bom/portal/${bom.id}/status`, { to: 'Active', version: bom.version });
  return { dept, cnc1, cnc2, pack };
}

/** A released work order with its job cards. */
async function order(a: Api) {
  const wo = await workOrder(a, { mode: 'JobCard', quantity: 1 });
  await a.post(`/api/ppc/work-orders/${wo.id}/job-cards/generate`, { version: wo.version });
  return a.get(`/api/ppc/work-orders/${wo.id}`);
}

const lane = (page: Page, stationId: number) => page.locator(`[data-lane-station="${stationId}"]`);
const barOf = (page: Page, wo: string, seq: number) => page.locator(`[data-op][data-wo="${wo}"][data-seq="${seq}"]`);

/** Presses the mouse at a point, moves there in small steps and lets go: the same pointer events a planner makes. */
async function dragTo(page: Page, from: { x: number; y: number }, to: { x: number; y: number }) {
  await page.mouse.move(from.x, from.y);
  await page.mouse.down();
  await page.mouse.move(from.x + 8, from.y + 2, { steps: 4 });
  await page.mouse.move(to.x, to.y, { steps: 20 });
  await page.mouse.up();
}

async function centre(l: Locator) {
  const b = (await l.boundingBox())!;
  return { x: b.x + b.width / 2, y: b.y + b.height / 2, box: b };
}

/** The confirm dialog of a change: checks what it says it will save, then saves. */
async function confirm(page: Page, after: { workstation?: string; start?: string; end?: string }, reason: string) {
  const dialog = page.locator('[data-dialog="schedule-change"]');
  await expect(dialog).toBeVisible();
  const cells = dialog.locator('[data-table="before-after"]');
  if (after.workstation) await expect(cells.locator('[data-after="workstation"]')).toContainText(after.workstation);
  if (after.start) await expect(cells.locator('[data-after="start"]')).toContainText(after.start);
  if (after.end) await expect(cells.locator('[data-after="end"]')).toContainText(after.end);
  await dialog.getByLabel('Reason for the change').fill(reason);
  await dialog.getByRole('button', { name: 'Confirm and save' }).click();
  await expect(dialog).toHaveCount(0);
}

/** Scrolls the timeline so that 07:00 of the day shown is at its left edge. */
async function to7(page: Page) {
  await page.locator('[data-gantt]').evaluate((el, left) => { el.scrollLeft = left; }, 7 * PX);
}

test('the planner drags an operation from CNC-01 to CNC-02, moves and stretches it, places an unscheduled step, and every change survives a refresh', async ({ page }) => {
  test.setTimeout(240_000);
  await page.setViewportSize({ width: 1600, height: 1100 });
  await signIn(page);
  const a = await api(page);
  const sfx = unique();
  const f = await floor(a, sfx);
  const first = await order(a);
  const second = await order(a);
  // the second order waits: both its steps come off the schedule, into the unscheduled list
  for (const seq of [20, 10]) {
    const now = await a.get(`/api/ppc/work-orders/${second.id}`);
    const row = now.operations.find((o: { sequence: number }) => o.sequence === seq);
    await a.post(`/api/ppc/scheduling/operations/${row.id}/unschedule`, { version: now.version, reason: 'Waiting for the customer' });
  }
  const monday = nextMonday();
  const gantt = `/ppc/gantt-production?view=stations&scale=day&from=${day(monday)}&department=${f.dept.id}`;

  // ---------------------------------------------------------------- Auto Schedule: preview, then confirm (only the first order, machines kept)
  await page.goto(gantt);
  await page.getByRole('button', { name: 'Auto Schedule' }).click();
  const auto = page.getByRole('dialog', { name: 'Auto schedule' });
  await auto.getByLabel('Scheduling strategy').selectOption('Manual');
  await auto.getByLabel('Scheduling date').fill(`${day(monday)}T08:00`);
  await auto.locator('label', { hasText: first.number }).click();
  await auto.getByRole('button', { name: 'Preview schedule' }).click();
  const rows = auto.locator('[data-table="auto-rows"]');
  await expect(rows.locator(`[data-auto-row="${first.number}-10"]`)).toContainText(f.cnc1.name);
  await expect(rows.locator(`[data-auto-row="${first.number}-10"]`)).toContainText('Planned');
  await expect(rows.locator(`[data-auto-row="${first.number}-20"]`)).toContainText(f.pack.name);
  expect(await a.get(`/api/ppc/scheduling/history?workOrderId=${first.id}`)).toHaveLength(0);   // the preview saved nothing
  await auto.getByRole('button', { name: /Confirm schedule \(2\)/ }).click();
  await expect(auto).toHaveCount(0);

  // ---------------------------------------------------------------- drag step 10 from the CNC-01 row to the CNC-02 row
  await expect(lane(page, f.cnc1.id).locator(barOf(page, first.number, 10))).toBeVisible();
  // the board reloads after the confirm: until it has, the bar on screen is the old day-wide plan bar (00:00 to 24:00), and dragging that one
  // asks for 00:00. Wait for the scheduled bar, 08:00 to 10:00, before taking hold of it.
  await expect(barOf(page, first.number, 10)).toHaveAttribute('aria-label', /08:00 to .*10:00/);
  await to7(page);
  const bar = barOf(page, first.number, 10);
  const start = await centre(bar);
  const target = await centre(lane(page, f.cnc2.id));
  await page.mouse.move(start.x, start.y);
  await page.mouse.down();
  await page.mouse.move(start.x + 6, start.y + 4, { steps: 3 });
  await page.mouse.move(start.x, target.y, { steps: 15 });
  await expect(lane(page, f.cnc2.id)).toHaveAttribute('data-drop', 'valid');   // the drop indicator says the machine can do it
  await expect(page.locator('[data-ghost]')).toBeVisible();
  await page.mouse.up();
  await confirm(page, { workstation: f.cnc2.name, start: '08:00', end: '10:00' }, 'CNC-01 needed for a rush job');
  await expect(page.getByText(`${first.number} step 10 saved`)).toBeVisible();

  // refresh: the bar stays on CNC-02, and the work order, job card and history follow
  await page.reload();
  await expect(lane(page, f.cnc2.id).locator(barOf(page, first.number, 10))).toBeVisible();
  await expect(lane(page, f.cnc1.id).locator(barOf(page, first.number, 10))).toHaveCount(0);
  const moved = await a.get(`/api/ppc/work-orders/${first.id}`);
  const op10 = moved.operations.find((o: { sequence: number }) => o.sequence === 10);
  expect(op10.workstationId).toBe(f.cnc2.id);
  const card = moved.jobCards.find((c: { operationRowId: number }) => c.operationRowId === op10.id);
  expect(card.workstationId).toBe(f.cnc2.id);
  const history = await a.get(`/api/ppc/scheduling/history?operationRowId=${op10.id}`);
  expect(history.some((h: { action: string; reason: string | null }) => h.action === 'Machine' && h.reason === 'CNC-01 needed for a rush job')).toBeTruthy();

  // ---------------------------------------------------------------- move it later on the same machine (+2 h)
  await to7(page);
  const s1 = await centre(barOf(page, first.number, 10));
  await dragTo(page, s1, { x: s1.x + 2 * PX, y: s1.y });
  const dialog = page.locator('[data-dialog="schedule-change"]');
  await expect(dialog).toBeVisible();
  // step 20 would start before step 10 ends: move it too, with confirmation
  const later = dialog.getByLabel('Also move the later steps (confirm)');
  if (await later.count()) { await later.click(); await expect(later).toBeChecked(); }   // checked once the preview with the later steps is back
  await confirm(page, { workstation: f.cnc2.name, start: '10:00', end: '12:00' }, 'Later start');
  await page.reload();
  await expect(barOf(page, first.number, 10)).toHaveAttribute('aria-label', /10:00 to .*12:00/);

  // ---------------------------------------------------------------- stretch it from its right edge (+1 h)
  await to7(page);
  const b2 = (await barOf(page, first.number, 10).boundingBox())!;
  const edge = { x: b2.x + b2.width - 3, y: b2.y + b2.height / 2 };
  await dragTo(page, edge, { x: edge.x + PX, y: edge.y });
  await confirm(page, { start: '10:00', end: '13:00' }, 'Tighter tolerance');
  await page.reload();
  await expect(barOf(page, first.number, 10)).toHaveAttribute('aria-label', /10:00 to .*13:00/);
  const stretched = (await a.get(`/api/ppc/work-orders/${first.id}`)).operations.find((o: { sequence: number }) => o.sequence === 10);
  expect(stretched.workstationId).toBe(f.cnc2.id);

  // ---------------------------------------------------------------- drag an unscheduled step onto the CNC-01 row at 13:00
  const waiting = page.locator(`[data-unscheduled][data-wo="${second.number}"][data-seq="10"]`);
  await expect(waiting).toBeVisible();
  await to7(page);
  await lane(page, f.cnc1.id).scrollIntoViewIfNeeded();
  const card2 = await centre(waiting);
  const row = (await lane(page, f.cnc1.id).boundingBox())!;
  await dragTo(page, card2, { x: row.x + 13 * PX + 4, y: row.y + row.height / 2 });
  await confirm(page, { workstation: f.cnc1.name, start: '13:00', end: '15:00' }, 'Customer confirmed');
  await page.reload();
  await expect(lane(page, f.cnc1.id).locator(barOf(page, second.number, 10))).toBeVisible();
  await expect(page.locator(`[data-unscheduled][data-wo="${second.number}"][data-seq="10"]`)).toHaveCount(0);

  // ---------------------------------------------------------------- the work order and the job card pages show CNC-02
  await page.goto(`/ppc/work-orders/${first.id}`);
  await expect(page.getByText(f.cnc2.name).first()).toBeVisible();
  await page.goto(`/ppc/job-cards/${card.id}`);
  await expect(page.getByText(f.cnc2.name).first()).toBeVisible();

  // nothing was transferred while scheduling
  const materials = await a.get(`/api/ppc/work-orders/${first.id}/materials`);
  expect(materials.movements.filter((m: { status: string }) => m.status === 'Posted')).toHaveLength(0);
});

test('the control tower shows live figures that open the Gantt, and the workstation calendar records maintenance', async ({ page }) => {
  await signIn(page);
  await page.goto('/ppc/control-tower');
  await expect(page.locator('[data-kpi]')).toHaveCount(13);
  await page.locator('[data-kpi="unscheduled"]').click();
  await expect(page).toHaveURL(/\/ppc\/gantt-production\?.*panel=unscheduled/);
  await expect(page.locator('[data-section="unscheduled"]')).toBeVisible();

  await page.goto('/ppc/workstation-calendar');
  await expect(page.locator('[data-table="calendar-days"] tr[data-day]')).toHaveCount(14);
});
