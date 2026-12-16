import { expect, test } from '@playwright/test';
import { api, signIn } from './helpers';

const num = (s: string) => Number(s.replace(/[^\d.]/g, ''));

// Make / Buy / Both per requirement inside the MRP preview: split, recalculate (only the make quantity explodes), submit, approve; the make part becomes a
// draft work order, the buy part a draft purchase request that a purchase manager approves and converts to a draft portal purchase order. Refresh keeps it all.
// Made-up data; nothing is sent to SAP.
test('the planner splits an item between make and buy and the buy part becomes a purchase request and then a draft purchase order', async ({ page }) => {
  test.setTimeout(180_000);
  await signIn(page);
  const a = await api(page);

  const res = await page.request.post('/demo/sales-orders', { data: { customerCode: 'C2', customerName: 'Demo Perfumes', lines: [{ itemCode: 'DEMO-MUSK', quantity: 100, days: 30 }] } });
  expect(res.ok(), await res.text()).toBeTruthy();
  const so = (await res.json()).data as { docEntry: number; docNum: number };
  await expect.poll(async () => (await a.get(`/api/ppc/mrp-runs?search=${so.docNum}`)).items.length, { timeout: 40_000 }).toBe(1);
  const doc = (await a.get(`/api/ppc/mrp-runs?search=${so.docNum}`)).items[0];

  await page.goto(`/ppc/mrp-runs/${doc.id}`);
  await page.getByRole('tab', { name: /Make \/ Buy Decisions/ }).click();
  const musk = page.locator('[data-table="decisions"] tr[data-decision-row="DEMO-MUSK"][data-level="0"]');
  await expect(musk).toBeVisible();
  const net = num(await musk.locator('[data-cell="net"]').innerText());
  expect(net).toBeGreaterThan(0);
  const make = Math.floor(net / 2);

  // split: make + buy always equals the net quantity; the supplier is a real business partner
  await musk.getByLabel('Decision for DEMO-MUSK').selectOption('Both');
  await musk.getByLabel('Make quantity for DEMO-MUSK').fill(String(net + 1));
  await expect(page.getByText('does not add up')).toBeVisible();
  await musk.getByLabel('Make quantity for DEMO-MUSK').fill(String(make));
  await expect(musk.locator('[data-cell="buy"]')).toHaveText(String(net - make));
  // no free text: the supplier is resolved (or Missing Supplier) and the planner chooses another one from SAP's supplier master
  await expect(musk.locator('[data-cell="supplier"]')).not.toContainText('Supplier code');
  await musk.getByRole('button', { name: /Choose supplier for DEMO-MUSK|Change/ }).click();
  await page.getByLabel('Search suppliers for DEMO-MUSK').fill('V2');
  await page.getByRole('dialog', { name: 'Suppliers for DEMO-MUSK' }).locator('[data-supplier="V2"]').first().click();
  await expect(musk.locator('[data-cell="supplier"] [data-supplier-code="V2"]')).toBeVisible();
  await page.getByLabel('Reason for DEMO-MUSK').fill('Half the batch from Demo Chemicals');
  await page.getByRole('button', { name: /Save decisions \(1\)/ }).click();
  await expect(musk.locator('[data-cell="decision"], select')).toBeVisible();

  // the make quantity changed, so the version must be recalculated before it can be submitted
  await page.getByRole('button', { name: 'Recalculate' }).click();
  await page.getByLabel('Recalculation reason').fill('Split make and buy');
  await page.getByRole('button', { name: 'Recalculate now' }).click();
  await expect(page.getByLabel('MRP version')).toHaveValue('2');
  await page.getByRole('tab', { name: /Make \/ Buy Decisions/ }).click();
  await expect(musk.getByLabel('Make quantity for DEMO-MUSK')).toHaveValue(String(make));   // the split was carried into the new version
  await page.getByRole('button', { name: 'Submit decisions' }).click();
  await expect.poll(async () => (await a.get(`/api/ppc/mrp-runs/${doc.id}`)).decisions.find((d: { itemCode: string; level: number }) => d.itemCode === 'DEMO-MUSK' && d.level === 0).status).toBe('Submitted');

  page.once('dialog', (d) => d.accept('Split approved'));
  await page.getByRole('button', { name: 'Approve MRP' }).click();
  await expect(page.locator('[data-section="mrp-decision"] [data-version-status]')).toContainText('Approved');

  // hand-off: a draft work order for the make part, a draft purchase request for the buy part
  const handoff = page.locator('[data-section="handoff"]');
  await expect(handoff.locator('tr[data-wo="DEMO-MUSK"]')).toBeVisible();
  const prqRow = handoff.locator('[data-table="handoff-purchase"] tr[data-prq]').first();
  await expect(prqRow).toContainText('Draft');
  const after = await a.get(`/api/ppc/mrp-runs/${doc.id}`);
  const wo = await a.get(`/api/ppc/work-orders/${after.handoff.workOrders.find((w: { itemCode: string }) => w.itemCode === 'DEMO-MUSK').id}`);
  expect(wo.quantity).toBe(make);
  const prq = after.handoff.purchaseRequests[0];
  expect(prq.quantity).toBe(net - make);

  // retry: making missing documents again creates no second request
  await page.getByRole('button', { name: 'Make any missing draft work orders' }).click();
  await expect.poll(async () => (await a.get(`/api/ppc/mrp-runs/${doc.id}`)).handoff.purchaseRequests.length).toBe(1);

  // the purchase manager reviews and approves the request, then converts it into a draft portal purchase order
  await prqRow.getByRole('link').first().click();
  await expect(page).toHaveURL(/\/purchase\/mrp-requests\/\d+$/);
  await expect(page.locator('[data-page="mrp-purchase-request"]')).toContainText(`SO ${so.docNum}`);
  await expect(page.locator('[data-page="mrp-purchase-request"]')).toContainText(doc.number);
  await expect(page.locator('[data-line="DEMO-MUSK"]').getByLabel(/Supplier for line/)).toHaveValue('V2');   // the planner's supplier, still editable while Draft
  page.once('dialog', (d) => d.accept('Price checked'));
  await page.getByRole('button', { name: 'Approve request' }).click();
  await expect(page.getByRole('button', { name: 'Convert to purchase order' })).toBeVisible();
  await page.getByRole('button', { name: 'Convert to purchase order' }).click();
  const poLink = page.getByRole('link', { name: /^PPO-\d+/ }).first();
  await expect(poLink).toBeVisible();

  // refresh: the request is Converted and the order keeps its trace back to the request, the MRP and the sales order
  await page.reload();
  await expect(page.locator('[data-page="mrp-purchase-request"]')).toContainText('Converted');
  await page.getByRole('link', { name: /^PPO-\d+/ }).first().click();
  await expect(page).toHaveURL(/\/purchase\/mrp-orders\/\d+$/);
  const po = page.locator('[data-page="mrp-purchase-order"]');
  await expect(po).toContainText('Draft');
  await expect(po).toContainText(prq.number);
  await expect(po).toContainText(String(net - make));
  await page.reload();
  await expect(po).toContainText(prq.number);

  // converting again creates nothing new
  const converted = await a.get(`/api/purchase/portal/requests/${prq.id}`);
  const again = await a.post(`/api/purchase/portal/requests/${prq.id}/convert`, { version: converted.version - 1, comment: null });
  expect(again.status).toBe('Converted');
  const orders = await a.get(`/api/purchase/portal/requests/${prq.id}`);
  expect(new Set(orders.lines.map((l: { orderId: number }) => l.orderId)).size).toBe(1);
});
