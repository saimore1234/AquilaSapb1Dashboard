import { expect, test } from '@playwright/test';
import { api, signIn, unique } from './helpers';

const iso = (d: Date) => d.toISOString().slice(0, 10);

// Finite capacity: a shift-based workstation, a schedule preview that reserves nothing, confirmation that does, the workstation Gantt,
// a conflict made by maintenance, and the system status page that reports it.
test('a schedule is previewed, confirmed into reserved capacity, shown on the workstation Gantt and checked for conflicts', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const sfx = unique();
  const shift = await a.post('/api/ppc/shifts', { code: `S${sfx}`.slice(0, 20), name: `Shift ${sfx}`, startTime: '08:00', endTime: '16:00', breakMinutes: 0, workingHours: 8 });
  const station = await a.post('/api/ppc/workstations', { code: `CAP${sfx}`.slice(0, 20), name: `Kettle ${sfx}`, workstationType: `Kettle${sfx}`, shiftId: shift.id, workingHours: 8, costRatePerHour: 50 });
  const op = await a.post('/api/ppc/operations', { code: `BOIL${sfx}`.slice(0, 20), name: `Boil ${sfx}`, setupTime: 60, runTime: 20, timeUnit: 'Minutes', defaultWorkstationId: station.id });
  for (const b of (await a.get('/api/ppc/bom?search=TRADE&status=Active&pageSize=50')).items.filter((x: { source: string }) => x.source === 'Portal'))
    await a.put(`/api/ppc/bom/portal/${b.id}/status`, { to: 'Inactive', version: (await a.get(`/api/ppc/bom/portal/${b.id}`)).version });
  const bom = await a.post('/api/ppc/bom', {
    itemCode: 'TRADE', quantity: 1, multiLevel: false, version: 0, lines: [{ itemCode: 'RM1', quantity: 1, scrapPercent: 0 }],
    operations: [{ sequence: 10, operationId: op.id, workstationId: station.id, setupMinutes: 60, runMinutes: 20, batchSize: 1, hourRate: 50, mandatory: true, qualityCheck: false }]
  });
  await a.put(`/api/ppc/bom/portal/${bom.id}/status`, { to: 'Active', version: bom.version });
  const make = async () => a.post('/api/ppc/work-orders', { itemCode: 'TRADE', quantity: 12, executionMode: 'Direct', warehouse: 'W1', version: 0 });   // 60 + 12 x 20 = 300 min
  const first = await make();
  const second = await make();

  // preview on the work order: placed on the shift, nothing reserved
  await page.goto(`/ppc/work-orders/${first.id}?tab=${encodeURIComponent('Operations & Routing')}`);
  const panel = page.locator('[data-section="schedule"]');
  await expect(panel).toContainText('not reserved');
  const planned = (await a.get(`/api/ppc/work-orders/${first.id}/schedule`)).operations[0];
  const hour = new Date(planned.start).getHours();
  expect(hour >= 8 && hour < 16).toBeTruthy();   // inside the 08:00-16:00 shift
  await expect(panel.locator('tr[data-step="10"]')).toContainText('preview');
  page.once('dialog', (d) => d.accept(''));
  await panel.getByRole('button', { name: 'Confirm schedule' }).click();
  await expect(panel.locator('[data-reserved]')).toBeVisible();
  await expect(panel.locator('tr[data-step="10"]')).toContainText('reserved');

  // the second order now queues behind it on the same kettle
  const p1 = (await a.get(`/api/ppc/work-orders/${first.id}/schedule`)).operations[0];
  const p2 = (await a.get(`/api/ppc/work-orders/${second.id}/schedule`)).operations[0];
  expect(new Date(p2.start).getTime()).toBeGreaterThanOrEqual(new Date(p1.end).getTime());

  // rescheduling needs a reason and is kept in the history
  await page.reload();
  page.once('dialog', (d) => d.accept('Kettle cleaned first'));
  await panel.getByRole('button', { name: 'Reschedule' }).click();
  await expect(panel.locator('summary', { hasText: 'Schedule history' })).toBeVisible();
  await panel.locator('summary', { hasText: 'Schedule history' }).click();
  await expect(panel.locator('[data-section="schedule-history"]')).toContainText('Kettle cleaned first');

  // the workstation Gantt shows the reservation
  const day = p1.start.slice(0, 10);
  await page.goto('/ppc/capacity');
  await page.getByLabel('Capacity from').fill(day);
  const lane = page.locator(`[data-lane="${station.code}"]`);
  await expect(lane.locator(`[data-bar="${first.number}"]`).first()).toBeVisible();

  // maintenance on that day: the reservation is now a conflict, on the Gantt and on the system status page
  await a.post('/api/ppc/calendar', { name: `Kettle service ${sfx}`, exceptionType: 'Maintenance', dateFrom: day, dateTo: day, workstationId: station.id });
  await page.reload();
  await page.getByLabel('Capacity from').fill(day);
  await expect(page.locator('[data-section="conflicts"]')).toContainText(station.name);
  await page.goto('/ppc/system-status');
  await expect(page.locator('[data-health]')).toHaveText('Error');
  await expect(page.locator('[data-section="status-conflicts"]')).toContainText(station.name);
  // put it right again: reschedule the work order off the maintenance day, and the conflict is gone
  const fresh = await a.get(`/api/ppc/work-orders/${first.id}`);
  await a.post(`/api/ppc/work-orders/${first.id}/schedule`, { version: fresh.version, reason: 'Maintenance on the kettle' });
  const moved = (await a.get(`/api/ppc/work-orders/${first.id}/schedule`)).operations[0];
  expect(moved.start.slice(0, 10) > day).toBeTruthy();
  const board = await a.get(`/api/ppc/capacity/board?from=${day}&to=${iso(new Date(new Date(`${day}T00:00:00Z`).getTime() + 3 * 86_400_000))}`);
  expect(board.conflicts.filter((c: { workstation: string }) => c.workstation === station.name)).toHaveLength(0);
});

test('the system status page shows the automatic synchronisation service and lets a planner run it', async ({ page }) => {
  await signIn(page);
  await page.goto('/ppc/system-status');
  await expect(page.getByRole('heading', { name: 'System Status' })).toBeVisible();
  await expect(page.locator('[data-sync-mode]')).toContainText('Automatic');
  await expect(page.locator('[data-table="sync-runs"] tr[data-run="Schedule"]').first()).toBeVisible();   // the background service has run
  await expect(page.locator('[data-last-success]')).not.toHaveText('—');
  await page.getByRole('button', { name: 'Synchronise now' }).click();
  await expect(page.locator('[data-table="sync-runs"] tr[data-run="Manual"]').first()).toBeVisible();
  await page.goto('/ppc/mrp-workspace');
  await expect(page.locator('[data-section="sync-line"]')).toContainText('Automatic');
});
