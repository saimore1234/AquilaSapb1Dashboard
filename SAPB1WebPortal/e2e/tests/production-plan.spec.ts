import { expect, test, type Page } from '@playwright/test';
import { api, signIn, submitSalesOrder } from './helpers';

// The production plan screen (ERPNext-style): open sales orders → finished goods → sub-assemblies → raw materials → save → submit → approve.
// DEMO-ROSE is made from 60 DEMO-BASE + 40 DEMO-OIL + 4 DEMO-DRUM per 100; DEMO-BASE from 90 DEMO-ETHANOL + 10 DEMO-OIL per 100 (SAP BOMs in the
// demo host). Approval makes draft portal work orders and purchase requests only. Made-up data in the demo host; nothing is sent to SAP.
const SHOTS = process.env.E2E_SHOTS;
const shot = async (page: Page, name: string) => { if (SHOTS) await page.screenshot({ path: `${SHOTS}/${name}.png`, fullPage: true }); };

test('sales order to production plan: finished goods, sub-assemblies, raw materials, approval and hand-off', async ({ page }) => {
  test.setTimeout(240_000);
  await signIn(page);
  const a = await api(page);
  const so = await submitSalesOrder(page, a, [{ itemCode: 'DEMO-ROSE', quantity: 100, days: 30 }]);

  // the plan list leads to the new screen
  await page.goto('/ppc/plans');
  await page.getByRole('link', { name: 'New Production Plan' }).first().click();
  await expect(page).toHaveURL(/\/ppc\/plans\/new$/);
  const view = page.locator('[data-page="production-plan"]');
  await view.getByLabel('Name', { exact: true }).fill(`Plan for SO ${so.docNum}`);

  // 1. Get Sales Orders: open orders from SAP; choose only ours
  await view.getByRole('button', { name: 'Get Sales Orders' }).click();
  const orders = view.locator('[data-table="sales-orders"]');
  await expect(orders.locator(`tr[data-so="${so.docNum}"]`)).toBeVisible();
  await orders.getByLabel('Choose all sales orders').check();
  await orders.getByLabel('Choose all sales orders').uncheck();
  await orders.getByLabel(`Choose sales order ${so.docNum}`).check();
  await shot(page, 'pp-01-sales-orders');

  // 2. Get Finished Goods for Manufacture: DEMO-ROSE with its SAP BOM, 100 to plan
  await view.getByRole('button', { name: 'Get Finished Goods for Manufacture' }).click();
  const assembly = view.locator('[data-table="assembly-items"] tr[data-assembly="DEMO-ROSE"]');
  await expect(assembly).toBeVisible();
  await expect(assembly.getByLabel('Planned qty for DEMO-ROSE')).toHaveValue('100');
  await expect(assembly).toContainText('DEMO-ROSE');   // BOM No
  await expect(assembly).toContainText(`SO ${so.docNum}`);
  await expect(assembly.getByLabel('Planned start for DEMO-ROSE')).not.toHaveValue('');

  // 3. Get Sub Assembly Items: DEMO-BASE, 60 for 100 DEMO-ROSE (stock not used here)
  await view.getByLabel(/Skip available sub assembly items/).uncheck();
  await view.getByRole('button', { name: 'Get Sub Assembly Items' }).click();
  const sub = view.locator('[data-table="sub-assemblies"] tr[data-sub="DEMO-BASE"]');
  await expect(sub.getByLabel('Required qty for DEMO-BASE')).toHaveValue('60');
  await expect(sub.getByLabel('Manufacturing type for DEMO-BASE')).toHaveValue('In House');

  // 4. Get Raw Materials for Purchase: oil from both BOMs (40 + 6), drums 4, ethanol 54, each with its calculation
  await view.getByRole('button', { name: 'Get Raw Materials for Purchase' }).click();
  const raw = view.locator('[data-table="raw-materials"]');
  await expect(raw.locator('tr[data-material="Purchase:DEMO-OIL"]')).toContainText('46');
  await expect(raw.locator('tr[data-material="Purchase:DEMO-DRUM"]')).toBeVisible();
  await expect(raw.locator('tr[data-material="Purchase:DEMO-ETHANOL"]')).toContainText('54');
  await expect(raw.locator('tr[data-material="Purchase:DEMO-OIL"] [data-calculation]')).toContainText('BOM 46');
  // for transfer as well: the purchase rows stay
  await view.getByRole('button', { name: 'Get Raw Materials for Transfer' }).click();
  await expect(raw.locator('tr[data-material="Transfer:DEMO-OIL"]')).toBeVisible();
  await expect(raw.locator('tr[data-material="Purchase:DEMO-OIL"]')).toBeVisible();
  await shot(page, 'pp-02-calculated');

  // 5. save: a draft plan in the portal
  await view.getByRole('button', { name: 'Save' }).click();
  await expect(page).toHaveURL(/\/ppc\/plans\/\d+\/production$/);
  await expect(view).toHaveAttribute('data-status', 'Draft');
  const id = Number(/plans\/(\d+)\/production/.exec(page.url())![1]);
  const saved = (await a.get(`/api/ppc/production-plans/${id}`)).plan;
  expect(saved.lines.map((l: { itemCode: string; lineType: string }) => `${l.lineType}:${l.itemCode}`).sort()).toEqual(['Assembly:DEMO-ROSE', 'SubAssembly:DEMO-BASE']);
  expect(saved.options.skipAvailableSubAssemblies).toBe(false);

  // the sales order line is planned now: Get Finished Goods on another plan says so
  const again = await a.post('/api/ppc/production-plans/finished-goods', { salesOrders: [so.docEntry] });
  expect(again.items).toHaveLength(0);
  expect(again.skipped[0].reason).toContain('Already fully planned');

  // 6. submit and approve: draft work orders for DEMO-ROSE and DEMO-BASE
  await view.getByRole('button', { name: 'Submit' }).click();
  await expect(view).toHaveAttribute('data-status', 'Review');
  await view.getByRole('button', { name: 'Approve' }).click();
  await expect(view).toHaveAttribute('data-status', 'Approved');
  const handoff = view.locator('[data-section="handoff"]');
  await expect(handoff.locator('[data-wo="DEMO-ROSE"]')).toContainText('Draft');
  await expect(handoff.locator('[data-wo="DEMO-BASE"]')).toContainText('Draft');
  await shot(page, 'pp-03-approved');
  const done = await a.get(`/api/ppc/production-plans/${id}`);
  expect(done.handoff.workOrders.find((w: { itemCode: string }) => w.itemCode === 'DEMO-ROSE').quantity).toBe(100);
  expect(done.handoff.workOrders.find((w: { itemCode: string }) => w.itemCode === 'DEMO-BASE').quantity).toBe(60);
  // purchase requests only for what is short; every one a portal draft linked to its material row
  for (const p of done.handoff.purchaseRequests) expect(p.status).toBe('Draft');
  for (const m of done.plan.materials.filter((x: { materialType: string; planQty: number }) => x.materialType === 'Purchase' && x.planQty > 0)) expect(m.purchaseRequestId).toBeTruthy();

  // the work order opens from the hand-off and belongs to the plan
  await handoff.locator('[data-wo="DEMO-ROSE"] a').click();
  await expect(page).toHaveURL(/\/ppc\/work-orders\/\d+/);
  await expect(page.getByText(`PP-${String(id).padStart(6, '0')}`).first()).toBeVisible();
});

test('the production plan page keeps one layout on a laptop and on a phone', async ({ page }) => {
  test.setTimeout(90_000);
  await signIn(page);
  for (const [name, size] of [['laptop', { width: 1366, height: 768 }], ['phone', { width: 390, height: 844 }]] as const) {
    await page.setViewportSize(size);
    await page.goto('/ppc/plans/new');
    await expect(page.locator('[data-page="production-plan"]')).toBeVisible();
    await expect(page.getByRole('navigation', { name: 'Breadcrumb' })).toContainText('Production Plans');
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
    expect(overflow, `${name}: page wider than the screen`).toBeLessThanOrEqual(1);
    await shot(page, `pp-04-layout-${name}`);
  }
});
