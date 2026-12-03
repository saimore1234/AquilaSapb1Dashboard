import { expect, test, type Page } from '@playwright/test';
import { api, releaseStock, signIn, tradeBom, unique, workOrder } from './helpers';

/** Chooses the work order on a register page and waits for its panel. */
async function pick(page: Page, orderId: number) {
  await page.getByLabel('Work order', { exact: true }).selectOption(String(orderId));
}

async function move(page: Page, material: string, quantity: string, button: RegExp, extra?: () => Promise<void>) {
  await page.getByLabel('Material', { exact: true }).selectOption(material);
  await page.getByLabel('Movement quantity').fill(quantity);
  if (extra) await extra();
  await page.getByRole('button', { name: button }).click();
}

test('materials, production, quality, finished goods, scrap and rework through the screens', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());
  const order = await workOrder(a, { mode: 'Direct', quantity: 10 });
  const cell = (item: string, name: string) => page.locator(`tr[data-material="${item}"] [data-cell="${name}"]`);

  try {
    // ---- material transfer: refused beyond what the work order needs, then saved
    await page.goto('/ppc/materials/transfer');
    await expect(page.getByRole('heading', { name: 'Material Transfer', exact: true })).toBeVisible();
    await pick(page, order.id);
    await move(page, 'RM1', '12', /Save transfer/);
    await expect(page.getByRole('alert')).toContainText(/exceed/i);
    await move(page, 'RM1', '3', /Save transfer/);
    await expect(cell('RM1', 'transferred')).toHaveText('3');
    await expect(page.locator('[data-table="movements"] tr[data-movement]')).toHaveCount(1);

    // ---- issue
    await page.goto('/ppc/materials/issue');
    await pick(page, order.id);
    await move(page, 'RM1', '5', /Save issue/);
    await expect(page.getByRole('alert')).toContainText(/in WIP to issue/);
    await move(page, 'RM1', '3', /Save issue/);
    await expect(cell('RM1', 'issued')).toHaveText('3');

    // ---- consumption is refused while the operation it belongs to is waiting
    await page.goto('/ppc/materials/consumption');
    await pick(page, order.id);
    await move(page, 'RM1', '1', /Save consumption/);
    await expect(page.getByRole('alert')).toContainText(/not ready/i);

    // ---- production entry: step 10 first, then step 20 becomes ready
    await page.goto('/ppc/production-entry');
    await pick(page, order.id);
    const entry = page.locator('[data-table="entry-operations"]');
    await expect(entry.locator('[data-step="10"]')).toContainText('Ready');
    await expect(entry.locator('[data-step="20"]')).toContainText('Waiting');
    await entry.locator('[data-step="10"]').getByRole('button', { name: 'Report production' }).click();
    let dialog = page.getByRole('dialog');
    await dialog.getByLabel('Good quantity').fill('8');
    await dialog.getByLabel('Rejected quantity').fill('2');
    await dialog.getByLabel('Operator').selectOption('ravi');
    await dialog.getByRole('button', { name: 'Report', exact: true }).click();
    await expect(entry.locator('[data-step="10"]')).toContainText('Done');
    await expect(entry.locator('[data-step="20"]')).toContainText('Ready');
    await entry.locator('[data-step="20"]').getByRole('button', { name: 'Report production' }).click();
    dialog = page.getByRole('dialog');
    await dialog.getByLabel('Good quantity').fill('6');
    await dialog.getByLabel('Rejected quantity').fill('1');
    await dialog.getByLabel('Operator').selectOption('ravi');
    await dialog.getByRole('button', { name: 'Report', exact: true }).click();
    await expect(entry.locator('[data-step="20"]')).toContainText('Ready');   // 1 unit is still pending

    // ---- consumption now works
    await page.goto('/ppc/materials/consumption');
    await pick(page, order.id);
    await move(page, 'RM1', '2', /Save consumption/);
    await expect(cell('RM1', 'consumed')).toHaveText('2');

    // ---- return: more is sent to WIP, then back, with a reason
    await page.goto('/ppc/materials/transfer');
    await pick(page, order.id);
    await move(page, 'RM1', '1', /Save transfer/);
    await page.goto('/ppc/materials/return');
    await pick(page, order.id);
    await page.getByLabel('Material', { exact: true }).selectOption('RM1');
    await page.getByLabel('Movement quantity').fill('1');
    await expect(page.getByRole('button', { name: /Save return/ })).toBeDisabled();   // a reason is required
    await page.getByLabel('Return reason').fill('Not needed after all');
    await page.getByRole('button', { name: /Save return/ }).click();
    await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${order.id}/materials`)).materials.find((m: { itemCode: string }) => m.itemCode === 'RM1').returned).toBe(1);
    const progress = (await a.get(`/api/ppc/work-orders/${order.id}/materials`)).materials.find((m: { itemCode: string }) => m.itemCode === 'RM1');
    expect([progress.transferred, progress.issued, progress.consumed, progress.returned, progress.inWip]).toEqual([4, 3, 2, 1, 0]);

    // ---- stock movement register shows all of it, and availability is a live page
    await page.goto('/ppc/materials/movements');
    await expect(page.locator('[data-table="movement-register"] tr[data-movement]').first()).toBeVisible();
    const register = await a.get(`/api/ppc/movements?workOrderId=${order.id}&pageSize=50`);
    expect(register.totalCount).toBe(5);   // transfer, issue, consumption, transfer, return
    await page.getByLabel('Search movements').fill('RM1');
    await expect(page.locator('[data-table="movement-register"] tr[data-movement]').first()).toContainText('RM1');
    await page.goto('/ppc/materials/availability');
    await expect(page.locator('[data-table="availability"] tr[data-material="RM1"]')).toBeVisible();

    // ---- quality: a template made in the screen, an inspection recorded against the work order
    const code = `QT${unique()}`;
    await page.goto('/ppc/quality/templates');
    await page.getByRole('button', { name: 'New template' }).click();
    await page.getByLabel('Template code', { exact: true }).fill(code);
    await page.getByLabel('Template name', { exact: true }).fill('Final visual check');
    await page.getByLabel('Inspection type', { exact: true }).selectOption('Final');
    await page.getByLabel('Parameter 1', { exact: true }).fill('Looks right');
    await page.getByLabel('Kind 1', { exact: true }).selectOption('PassFail');
    await page.getByRole('button', { name: 'Save template' }).click();
    await expect(page.locator(`tr[data-template="${code}"]`)).toContainText('Final');

    await page.goto('/ppc/quality/inspections');
    await pick(page, order.id);
    await page.getByLabel('Inspection template').selectOption({ label: `${code} — Final` });
    await page.getByLabel('Result Looks right').selectOption('pass');
    await page.getByRole('button', { name: 'Save inspection' }).click();
    await expect(page.locator('[data-table="inspections"] tr[data-inspection]').first()).toContainText('Passed');
    await page.reload();
    await expect(page.locator('[data-table="inspection-register"] tr[data-inspection]').first()).toContainText('Passed');

    // ---- finished goods: the last step's good quantity is received once
    await page.goto('/ppc/finished-goods');
    await pick(page, order.id);
    await page.locator('[data-section="to-receive"]').getByRole('button', { name: 'Receive' }).click();
    await expect(page.locator('[data-table="receipts"] tbody tr').first()).toContainText('Passed');
    await expect(page.locator('[data-section="to-receive"]')).toHaveCount(0);   // nothing left to receive: no duplicate
    const receipts = await a.get(`/api/ppc/work-orders/${order.id}/receipts`);
    expect(receipts).toHaveLength(1);
    expect(receipts[0].quantity).toBe(6);
    expect(receipts[0].sapStatus).toBe('NotPosted');   // the default adapter posts nothing to SAP, and says so

    // ---- scrap and rework: 3 rejected units, each used once
    await page.goto('/ppc/quality/scrap');
    await pick(page, order.id);
    await expect(page.locator('[data-pool="rejected"]')).toHaveText('3');
    await page.getByLabel('Scrap quantity').fill('1');
    await page.getByLabel('Scrap reason').fill('Cracked housing');
    await page.getByRole('button', { name: 'Save scrap' }).click();
    await expect(page.locator('[data-pool="scrapped"]')).toHaveText('1');
    await expect(page.locator('[data-pool="open"]')).toHaveText('2');
    await page.getByLabel('Rework quantity').fill('3');
    await page.getByLabel('Rework reason').fill('Re-weld');
    await page.getByRole('button', { name: 'Create rework order' }).click();
    await expect(page.getByRole('alert')).toContainText(/Only 2/);   // only the open units can be sent
    await page.getByLabel('Rework quantity').fill('2');
    await page.getByRole('button', { name: 'Create rework order' }).click();
    await expect(page.locator('[data-pool="open"]')).toHaveText('0');
    const rework = page.locator('[data-table="rework"] tr[data-rework]').first();
    await rework.getByRole('button', { name: 'Start' }).click();
    page.once('dialog', (d) => d.accept('2'));
    await rework.getByRole('button', { name: 'Complete' }).click();
    await expect(rework).toContainText('Completed');

    // recovered units are good output of the work order and can be received into stock
    const after = await a.get(`/api/ppc/work-orders/${order.id}`);
    expect(after.reworkedQty).toBe(2);
    await page.goto('/ppc/finished-goods');
    await pick(page, order.id);
    await page.locator('[data-section="to-receive"]').getByRole('button', { name: 'Receive' }).click();
    await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${order.id}/receipts`)).length).toBe(2);
    await page.goto('/ppc/quality/rework');
    await expect(page.locator('[data-table="rework-register"] tbody tr').first()).toContainText('Completed');

    // the work order page shows the same material progress and costing from the saved BOM copy
    await page.goto(`/ppc/work-orders/${order.id}?tab=${encodeURIComponent('Material Consumption')}`);
    await expect(page.locator('tr[data-material="RM1"] [data-cell="consumed"]')).toHaveText('2');
    await page.getByRole('tab', { name: 'Costing' }).click();
    await expect(page.locator('[data-panel="costing"]')).toContainText('Per unit');
  } finally {
    await releaseStock(a, order.id).catch(() => undefined);
  }
});
