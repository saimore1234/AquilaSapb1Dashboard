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
  const end = String(step.plannedEnd).slice(0, 10);

  await page.goto('/ppc/gantt-production');
  await expect(page.getByRole('heading', { name: 'Production Gantt' })).toBeVisible();
  const row = page.locator(`[data-gantt-op="${order.number}-20"]`);
  await expect(row).toBeVisible();
  await expect(page.locator(`[data-gantt-op="${order.number}-10"]`)).toBeVisible();

  // a Sunday is not a working day: the dialog says why and nothing is saved
  const nextSunday = (() => { let d = start; while (new Date(`${d}T00:00:00Z`).getUTCDay() !== 0) d = plusDays(d, 1); return d; })();
  await row.getByRole('button').click();
  await page.getByLabel('Operation start').fill(nextSunday);
  await page.getByLabel('Operation end').fill(plusDays(nextSunday, 1));
  await page.getByRole('button', { name: 'Save schedule' }).click();
  await expect(page.locator('[data-section="schedule-problem"]')).toContainText(/does not work on/);
  expect((await a.get(`/api/ppc/work-orders/${order.id}`)).operations[1].plannedStart.slice(0, 10)).toBe(start);   // unchanged
  await page.getByRole('button', { name: 'Cancel' }).click();

  // the same day next week is fine: saved, and the server has it
  await row.getByRole('button').click();
  await page.getByLabel('Operation start').fill(plusDays(start, 7));
  await page.getByLabel('Operation end').fill(plusDays(end, 7));
  await page.getByRole('button', { name: 'Save schedule' }).click();
  await expect(page.getByRole('dialog', { name: 'Reschedule operation' })).toHaveCount(0);
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${order.id}`)).operations[1].plannedStart.slice(0, 10)).toBe(plusDays(start, 7));

  // drag the bar back to its first day: the same checks apply
  const bar = page.locator(`[data-gantt-op="${order.number}-20"] button`);
  const shown = (d: string) => d.split('-').reverse().join('-');
  await expect(bar).toHaveAttribute('aria-label', new RegExp(shown(plusDays(start, 7))));   // the screen has refreshed with the saved dates
  await bar.dragTo(page.locator(`[data-gantt-op="${order.number}-20"] [data-day="${start}"]`));
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${order.id}`)).operations[1].plannedStart.slice(0, 10)).toBe(start);

  // the workstation view shows the load per day
  await page.getByRole('tab', { name: 'Workstations' }).click();
  await expect(page.locator('[data-gantt-station]').first()).toBeVisible();
  const history = await a.get(`/api/ppc/work-orders/${order.id}/history`);
  expect(history.filter((h: { action: string }) => h.action === 'Schedule').length).toBe(2);
});
