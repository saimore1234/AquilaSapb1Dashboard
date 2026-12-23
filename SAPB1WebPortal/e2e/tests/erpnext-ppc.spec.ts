import { expect, test } from '@playwright/test';
import { api, signIn, tradeBom, unique, workOrder } from './helpers';

const pad = (n: number) => String(n).padStart(6, '0');

test('the MRP dashboard shows the figures the server counted, and every list puts status second', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  const served = await a.get('/api/ppc/mrp-dashboard');
  await page.goto('/ppc/mrp-workspace');
  await expect(page.getByRole('heading', { name: 'MRP Dashboard' })).toBeVisible();
  expect(served.kpis.length).toBe(10);
  for (const k of served.kpis) {
    const shown = (await page.locator(`[data-value="${k.key}"]`).innerText()).replace(/[^\d.]/g, '');
    expect(Number(shown), `kpi ${k.key}`).toBeCloseTo(k.value, 1);
  }
  await expect(page.locator('[data-section="mrp-charts"] section')).toHaveCount(8);
  await expect(page.locator('[data-section="sync-line"]')).toContainText('MRP calculation');

  // a KPI opens the filtered MRP list
  await page.locator('[data-tile="approved"]').click();
  await expect(page).toHaveURL(/\/ppc\/mrp-runs\?status=Approved/);
  await expect(page.locator('[data-table="doc"] thead th').nth(1)).toHaveText(/Status/i);

  for (const [path, table] of [['/ppc/work-orders', 'work-orders'], ['/ppc/quality/rework', 'rework-register'], ['/ppc/bom', 'boms']]) {
    await page.goto(path);
    await expect(page.locator(`[data-table="${table}"] thead th`).nth(1), path).toHaveText(/Status/i);
  }
});

test('manufacturing settings, process loss and the document pages of a work order', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());

  // ---- a draft is configured on its Overview tab: method A with BOM backflush
  const draft = await workOrder(a, { mode: 'Direct', quantity: 2, release: false });
  await page.goto(`/ppc/work-orders/${draft.id}`);
  await expect(page.locator('[data-tabs="work-order"] [role="tab"]')).toHaveCount(14);   // 12 + Distillation Sheet and Batch Sheet
  const settings = page.locator('[data-section="manufacturing-settings"]');
  await expect(settings).toHaveAttribute('data-method', 'A');
  await page.getByRole('button', { name: 'Configure' }).click();
  await page.getByLabel('Backflush').selectOption('BOM');
  await page.getByRole('button', { name: 'Save settings' }).click();
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${draft.id}`)).backflush).toBe('BOM');
  // a job card transfer cannot be chosen for an order without job cards
  await expect(a.put(`/api/ppc/work-orders/${draft.id}/manufacturing-settings`, { transferAgainst: 'JobCard', skipTransfer: false, backflush: 'Manual', fgPerOperation: false, outputItems: {}, version: (await a.get(`/api/ppc/work-orders/${draft.id}`)).version })).rejects.toThrow(/400/);

  // ---- production is reported on both steps, then received with a process loss
  const order = await workOrder(a, { mode: 'Direct', quantity: 4 });
  for (const step of order.operations)
    await a.post(`/api/ppc/work-orders/${order.id}/reports`, { requestKey: `e2e-${unique()}`, goodQty: 4, rejectedQty: 0, operationRowId: step.id, operatorName: 'ravi' });
  await page.goto(`/ppc/work-orders/${order.id}?tab=${encodeURIComponent('Production Entries')}`);
  const toReceive = page.locator('[data-section="to-receive"] [data-receive-report]').first();
  await toReceive.getByLabel('Process loss').fill('1');
  await toReceive.getByRole('button', { name: 'Receive' }).click();
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${order.id}/receipts`)).length).toBe(1);
  const [receipt] = await a.get(`/api/ppc/work-orders/${order.id}/receipts`);
  expect([receipt.quantity, receipt.processLossQty]).toEqual([3, 1]);
  await expect(page.locator('[data-table="receipts"] [data-cell="process-loss"]').first()).toHaveText('1');

  // ---- the receipt number opens its document, which links back to the work order
  await page.locator('[data-table="receipts"]').getByRole('link', { name: `FG-${pad(receipt.id)}` }).click();
  await expect(page).toHaveURL(new RegExp(`/ppc/finished-goods/${receipt.id}$`));
  await expect(page.locator('[data-doc-number]')).toHaveText(`FG-${pad(receipt.id)}`);
  await page.getByRole('link', { name: 'Open work order' }).click();
  await expect(page).toHaveURL(new RegExp(`/ppc/work-orders/${order.id}`));

  // ---- the production entry document shows its quantities and a portal cost estimate
  await page.goto(`/ppc/production-entries/${receipt.reportId}`);
  await expect(page.locator('[data-doc-number]')).toHaveText(`PE-${pad(receipt.reportId)}`);
  await expect(page.locator('[data-page="document"]')).toContainText('not a SAP valuation');

  // ---- transfer and consumption are separate tabs
  await page.goto(`/ppc/work-orders/${order.id}?tab=${encodeURIComponent('Material Transfer')}`);
  await expect(page.locator('[data-section="transfer-actions"]')).toBeVisible();
  await page.getByRole('tab', { name: 'Material Consumption' }).click();
  await expect(page.locator('[data-table="material-progress"]')).toBeVisible();

  // ---- the reconciliation report accounts for every good unit: 3 received + 1 lost = 4 good
  await page.goto('/ppc/reports?report=production-reconciliation');
  const row = page.locator('[data-table="report"] tbody tr').filter({ hasText: `WO-${pad(order.id)}` });
  await expect(row).toContainText('Balanced');
});
