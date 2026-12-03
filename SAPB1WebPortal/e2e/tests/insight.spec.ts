import { expect, test } from '@playwright/test';
import { api, signIn, tradeBom, unique, workOrder } from './helpers';

const iso = (d: Date) => d.toISOString().slice(0, 10);
const plusDays = (s: string, n: number) => iso(new Date(new Date(`${s}T00:00:00Z`).getTime() + n * 86_400_000));

test('the dashboard and the reports show what is saved', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());
  const order = await workOrder(a, { mode: 'Direct', quantity: 4 });
  await a.post(`/api/ppc/work-orders/${order.id}/reports`, { requestKey: `e2e-${unique()}`, goodQty: 3, rejectedQty: 1, operationRowId: order.operations[0].id, operatorName: 'ravi' });

  // dashboard: each tile on the screen is the figure the server counted
  const served = await a.get('/api/ppc/production-dashboard?days=14');
  await page.goto('/ppc/production');
  await expect(page.getByRole('heading', { name: 'Production Dashboard' })).toBeVisible();
  for (const t of served.kpis) {
    const shown = (await page.locator(`[data-value="${t.key}"]`).innerText()).replace(/[^\d.]/g, '');
    expect(Number(shown), `tile ${t.key}`).toBeCloseTo(t.value, 1);
  }
  await expect(page.locator('[data-tile="total"]')).toBeVisible();
  expect(served.kpis.find((t: { key: string }) => t.key === 'total').value).toBeGreaterThan(0);
  // a tile opens the list it counts
  await page.locator('[data-tile="total"]').click();
  await expect(page).toHaveURL(/\/ppc\/work-orders/);

  // reports: every one answers, the register shows the report just made, filters and export work
  await page.goto('/ppc/reports?report=production-register');
  await expect(page.getByRole('heading', { name: 'Manufacturing Reports' })).toBeVisible();
  const table = page.locator('[data-table="report"][data-report-key="production-register"]');
  await expect(table.locator('tbody tr').first()).toBeVisible();
  await expect(table).toContainText('TRADE');
  await page.getByLabel('Search report').fill('no-such-operator-xyz');
  await expect(page.getByText('This report has no rows for these filters.')).toBeVisible();
  await page.getByLabel('Search report').fill('');
  const catalog = await a.get('/api/ppc/reports');
  expect(catalog.length).toBeGreaterThanOrEqual(15);
  for (const r of catalog) {
    await page.locator(`[data-report="${r.key}"]`).click();
    await expect(page.locator(`[data-table="report"][data-report-key="${r.key}"], [data-testid="none"]`).or(page.getByText('This report has no rows for these filters.'))).toBeVisible();
  }
  await page.locator('[data-report="work-orders"]').click();
  await expect(page.locator('[data-table="report"] tbody tr').first()).toBeVisible();
  const download = page.waitForEvent('download');
  await page.getByRole('button', { name: 'CSV' }).click();
  expect((await download).suggestedFilename()).toMatch(/^work-orders-\d{4}-\d{2}-\d{2}\.csv$/);
  // a row links through to its work order
  await page.locator('[data-table="report"] tbody tr').first().getByRole('link').first().click();
  await expect(page).toHaveURL(/\/ppc\/work-orders\/\d+/);
});

test('the production Gantt shows operations and workstation load, and refuses a schedule that cannot be worked', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());
  const order = await workOrder(a, { mode: 'Direct', quantity: 10, release: false });
  const step = order.operations[1];   // step 20
  const start = String(step.plannedStart).slice(0, 10);

  await page.goto(`/ppc/gantt-production?view=orders&scale=week&from=${start}`);
  await expect(page.getByRole('heading', { name: 'Production Gantt' })).toBeVisible();
  const bar = page.locator(`[data-op][data-wo="${order.number}"][data-seq="20"]`);
  await expect(bar).toBeVisible();
  await expect(page.locator(`[data-op][data-wo="${order.number}"][data-seq="10"]`)).toBeVisible();

  // a Sunday is not a working day: the check says why, the save button stays off and nothing is saved
  const nextSunday = (() => { let d = plusDays(start, 1); while (new Date(`${d}T00:00:00Z`).getUTCDay() !== 0) d = plusDays(d, 1); return d; })();
  await bar.click();
  const drawer = page.getByRole('dialog', { name: 'Operation details' });
  await drawer.getByRole('button', { name: 'Reschedule' }).click();
  await drawer.getByLabel('New start').fill(`${nextSunday}T09:00`);
  await drawer.getByRole('button', { name: 'Preview' }).click();
  const dialog = page.locator('[data-dialog="schedule-change"]');
  await expect(dialog.locator('[data-section="conflicts-blocking"]')).toBeVisible();
  await expect(dialog.getByRole('button', { name: 'Confirm and save' })).toBeDisabled();
  expect((await a.get(`/api/ppc/work-orders/${order.id}`)).operations[1].plannedStart.slice(0, 10)).toBe(start);   // unchanged
  await dialog.getByRole('button', { name: 'Cancel' }).click();

  // the same day next week is fine: saved, and the server has it (the drawer stays open after Cancel)
  await expect(drawer.getByLabel('New start')).toBeVisible();
  await drawer.getByLabel('New start').fill(`${plusDays(start, 7)}T09:00`);
  await drawer.getByRole('button', { name: 'Preview' }).click();
  await dialog.getByRole('button', { name: 'Confirm and save' }).click();
  await expect(dialog).toHaveCount(0);
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${order.id}`)).operations[1].plannedStart.slice(0, 10)).toBe(plusDays(start, 7));

  // the workstation view shows one lane per machine with its availability, and the change is in the schedule history
  await page.getByRole('tab', { name: 'Workstations' }).click();
  await expect(page.locator('[data-lane-station]').first()).toBeVisible();
  const history = await a.get(`/api/ppc/scheduling/history?workOrderId=${order.id}`);
  expect(history.filter((h: { sequence: number }) => h.sequence === 20).length).toBe(1);
});
