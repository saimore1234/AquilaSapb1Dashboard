import { expect, test } from '@playwright/test';
import { api, signIn } from './helpers';

// Sales order -> automatic MRP -> notification -> review, edit, recalculate -> approve -> hand-off to PPC (plan + draft work orders) -> work order
// carries the MRP; then the sales order is cancelled in "SAP" and the MRP says so. Made-up data; nothing is sent to SAP.
test('a submitted sales order is planned automatically, approved by the MRP approver and handed to PPC', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);

  // "SAP": a sales order with a manufactured item (SAP BOM, multi-level) and a bought item is submitted
  const res = await page.request.post('/demo/sales-orders', { data: { customerCode: 'C3', customerName: 'Demo Aromatics', lines: [{ itemCode: 'DEMO-MUSK', quantity: 200, days: 30 }, { itemCode: 'DEMO-DRUM', quantity: 40, days: 30 }] } });
  expect(res.ok(), await res.text()).toBeTruthy();
  const so = (await res.json()).data as { docEntry: number; docNum: number };

  // nobody presses anything: the automatic trigger plans it
  await expect.poll(async () => (await a.get(`/api/ppc/mrp-runs?search=${so.docNum}`)).items.length, { timeout: 40_000 }).toBe(1);
  const doc = (await a.get(`/api/ppc/mrp-runs?search=${so.docNum}`)).items[0];
  expect(doc.status).toBe('PendingReview');

  // the MRP approver is notified and opens the preview from the notification
  await page.goto('/ppc/mrp-workspace');
  await expect(page.getByRole('heading', { name: 'MRP Dashboard' })).toBeVisible();
  await expect(page.locator(`[data-mrp="${so.docNum}"]`).first()).toBeVisible();
  await page.locator(`[data-section="notifications"] [data-notification="${doc.id}"]`).click();
  await expect(page).toHaveURL(new RegExp(`/ppc/mrp-runs/${doc.id}$`));
  await expect(page.getByRole('heading', { name: new RegExp(`SO ${so.docNum}`) })).toBeVisible();
  await expect(page.locator('[data-section="mrp-decision"] [data-version-status]')).toContainText('Pending review');

  // classification and BOM explosion: the musk is made, the drum and the oil are bought, the base blend is a made sub-assembly
  await page.getByRole('tab', { name: /Production Requirements/ }).click();
  await expect(page.locator('[data-table="production"] tr[data-req="DEMO-MUSK"]')).toContainText('Manufacture');
  await page.getByRole('tab', { name: 'Material Requirements' }).click();
  await expect(page.locator('[data-table="materials"] tr[data-material="DEMO-BASE"]').first()).toContainText('DEMO-MUSK');   // why it is needed
  await expect(page.locator('[data-table="materials"] tr[data-material="DEMO-OIL"]').first()).toBeVisible();
  await page.getByRole('tab', { name: /Purchase Requirements/ }).click();
  await expect(page.locator('[data-table="purchase"] tr[data-req="DEMO-DRUM"][data-direct="yes"]')).toBeVisible();
  await page.getByRole('tab', { name: 'BOM Explosion' }).click();
  await expect(page.locator('[data-tree-item="DEMO-MUSK"]').first()).toBeVisible();
  await page.getByRole('tab', { name: 'Stock Availability' }).click();
  await expect(page.locator('[data-table="stock"]')).toBeVisible();

  // the planner edits a purchase proposal (more than net needs no reason)
  await page.getByRole('tab', { name: /Purchase Requirements/ }).click();
  const drum = page.locator('[data-table="purchase"] tr[data-req="DEMO-DRUM"][data-direct="yes"]');
  const net = Number((await drum.locator('[data-cell="net"]').innerText()).replace(/[^\d.]/g, ''));
  await drum.getByRole('button', { name: 'Edit' }).click();
  await page.getByLabel('Proposed quantity').fill(String(net + 10));
  await page.getByRole('button', { name: 'Save requirement' }).click();
  await expect(drum.locator('[data-cell="proposed"]')).toContainText(String(net + 10));
  await expect(drum).toContainText('edited by');

  // recalculate: a new version; the old one is kept
  await page.getByRole('button', { name: 'Recalculate' }).click();
  await page.getByLabel('Recalculation reason').fill('Checked with stores');
  await page.getByRole('button', { name: 'Recalculate now' }).click();
  await expect(page.getByLabel('MRP version')).toHaveValue('2');
  await page.getByRole('tab', { name: 'Versions' }).click();
  await expect(page.locator('[data-table="versions"] tbody tr')).toHaveCount(2);

  // approve: authorises; it starts no production
  page.once('dialog', (d) => d.accept('Plan it'));
  await page.getByRole('button', { name: 'Approve MRP' }).click();
  await expect(page.locator('[data-section="mrp-decision"] [data-version-status]')).toContainText('Approved');
  await expect(page.locator('[data-decision]')).toContainText('Approved by');
  const handoff = page.locator('[data-section="handoff"]');
  await expect(handoff).toBeVisible();
  await expect(handoff.locator('tr[data-wo="DEMO-MUSK"]')).toBeVisible();
  await expect(handoff.locator('tr[data-wo="DEMO-MUSK"]')).toContainText('Draft');
  await expect(page.getByRole('button', { name: 'Approve MRP' })).toHaveCount(0);   // an approved version is not decided again
  const after = await a.get(`/api/ppc/mrp-runs/${doc.id}`);
  expect(after.doc.approvedVersionNo).toBe(2);
  expect(after.handoff.planIds).toHaveLength(1);
  expect(after.handoff.purchaseProposals).toBeGreaterThan(0);
  const orders = after.handoff.workOrders.length;

  // "make missing work orders" again creates nothing new
  await page.getByRole('button', { name: 'Make any missing draft work orders' }).click();
  await expect.poll(async () => (await a.get(`/api/ppc/mrp-runs/${doc.id}`)).handoff.workOrders.length).toBe(orders);

  // the work order shows where its quantity comes from; PPC cannot change it
  await handoff.locator('tr[data-wo="DEMO-MUSK"]').getByRole('link').click();
  await expect(page).toHaveURL(/\/ppc\/work-orders\/\d+$/);
  const mrpLink = page.locator('[data-section="mrp-link"]');
  await expect(mrpLink).toContainText(doc.number);
  await expect(mrpLink).toContainText(`SO ${so.docNum}`);
  await expect(mrpLink.getByRole('button', { name: 'Request MRP revision' })).toBeVisible();
  const woId = Number(page.url().split('/').pop());
  const wo = await a.get(`/api/ppc/work-orders/${woId}`);
  const refused = await page.request.put(`/api/ppc/work-orders/${woId}`, {
    headers: { Authorization: `Bearer ${await page.evaluate(() => localStorage.getItem('sapb1_token'))}` },
    data: { planId: wo.planId, planLineId: wo.planLineId, quantity: wo.quantity + 1, executionMode: wo.executionMode, version: wo.version }
  });
  expect(refused.status()).toBe(409);
  expect(await refused.text()).toContain('revision');

  // the sales order is cancelled in "SAP": the MRP is flagged, the work order stays and cannot be released
  expect((await page.request.post(`/demo/sales-orders/${so.docEntry}/cancel`)).ok()).toBeTruthy();
  await expect.poll(async () => (await a.get(`/api/ppc/mrp-runs/${doc.id}`)).doc.status, { timeout: 40_000 }).toBe('Cancelled');
  await page.goto(`/ppc/mrp-runs/${doc.id}`);
  await page.getByRole('tab', { name: /Exceptions/ }).click();
  await expect(page.locator('[data-table="exceptions"] tr[data-exception="SalesOrderCancelled"]')).toContainText('not deleted');
  expect((await a.get(`/api/ppc/work-orders/${woId}`)).status).toBe('Draft');
});

test('item planning shows how each item is planned and saves an explicit setting', async ({ page }) => {
  await signIn(page);
  await page.goto('/ppc/item-planning');
  await expect(page.getByRole('heading', { name: 'Item Planning' })).toBeVisible();
  await page.getByLabel('Search items').fill('DEMO-DRUM');
  const row = page.locator('tr[data-item="DEMO-DRUM"]');
  await expect(row.locator('[data-cell="effective"]')).toContainText('Purchase');
  await row.getByRole('button', { name: /Set|Edit/ }).click();
  await page.getByLabel('Planning method').selectOption('Purchase');
  await page.getByLabel('Order multiple').fill('10');
  // the preferred supplier is chosen from a list (the supplier master), not typed from memory
  await page.getByRole('button', { name: 'Choose supplier for DEMO-DRUM' }).click();
  const list = page.getByRole('dialog', { name: 'Suppliers for DEMO-DRUM' });
  await expect(list.locator('[data-supplier]').first()).toBeVisible();
  const code = (await list.locator('[data-supplier]').first().getAttribute('data-supplier'))!;
  await list.locator('[data-supplier]').first().click();
  await expect(page.getByLabel('Preferred supplier')).toHaveValue(code);
  await page.getByRole('button', { name: 'Save planning' }).click();
  await expect(row.locator('[data-cell="effective"]')).toContainText('portal setting');
  await expect(row).toContainText('10');
});
