import { expect, test, type Page } from '@playwright/test';
import { api, signIn, submitSalesOrder, tradeBom, unique } from './helpers';

const SHOTS = process.env.E2E_SHOTS;
const shot = async (page: Page, name: string) => { if (SHOTS) await page.screenshot({ path: `${SHOTS}/${name}.png`, fullPage: true }); };

// The headline journey: open an active BOM, Create -> Work Order opens a dialog already filled from the BOM; the quantity drives the materials.
test('Create -> Work Order from an active BOM opens a dialog, scales the materials and saves a draft linked back to the BOM', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const { bom } = await tradeBom(a, unique());
  const code = bom.code as string;

  // 1-2. BOM list: search, open the active BOM
  await page.goto('/ppc/bom');
  await page.getByLabel('Search BOMs').fill(code);
  await page.locator(`tr[data-bom="${code}"]`).getByRole('link').first().click();
  await expect(page).toHaveURL(/\/ppc\/bom\/portal\/\d+/);
  const bomUrl = page.url();

  // 3. Create -> Work Order opens the dialog (not another page)
  await page.getByRole('button', { name: /^Create/ }).click();
  await expect(page.getByRole('menuitem', { name: 'Work Order' })).toBeEnabled();
  await page.getByRole('menuitem', { name: 'Work Order' }).click();
  const dialog = page.getByRole('dialog', { name: 'Create work order' });
  await expect(dialog).toBeVisible();
  await expect(page).toHaveURL(bomUrl);

  // 4-6. item, BOM, status and the BOM's operations come from the BOM
  const source = dialog.locator('[data-section="order-source"]');
  await expect(source.locator('[data-field="bom"]')).toHaveText(`${code} v1`);
  await expect(source.locator('[data-field="item"]')).toHaveText('TRADE');
  await expect(source).toContainText('Active');
  await expect(source).toContainText('2 from the BOM');
  await expect(dialog.locator('[data-table="required-materials"] tbody tr')).toHaveCount(2);

  // 7-8. change the quantity: the server's preview follows (BOM is per 1 unit, RM1 x1 rate 2, RM2 x1 rate 1)
  await dialog.getByLabel('Quantity to manufacture').fill('25');
  await expect(dialog.locator('tr[data-material="RM1"] [data-cell="required"]')).toHaveText('25');
  await expect(dialog.locator('tr[data-material="RM2"] [data-cell="required"]')).toHaveText('25');
  await expect(dialog.locator('[data-cell="material-cost"]')).toHaveText('75');
  await dialog.getByLabel('Quantity to manufacture').fill('0');
  await expect(dialog.locator('[data-error="quantity"]')).toContainText('above zero');
  await expect(dialog.getByRole('button', { name: 'Create work order' })).toBeDisabled();
  await dialog.getByLabel('Quantity to manufacture').fill('40');
  await expect(dialog.locator('tr[data-material="RM1"] [data-cell="required"]')).toHaveText('40');
  await expect(dialog.locator('[data-cell="material-cost"]')).toHaveText('120');

  await dialog.getByLabel('Finished goods warehouse').selectOption('W1');
  await dialog.getByLabel('Source warehouse').selectOption('W1');
  await dialog.getByLabel('WIP warehouse').selectOption('W2');
  await shot(page, 'wo-01-create-dialog');

  // 9-10. save as a draft; it opens, and a reload shows the same
  await dialog.getByRole('button', { name: 'Create work order' }).click();
  await expect(page).toHaveURL(/\/ppc\/work-orders\/\d+$/);
  const id = Number(page.url().split('/').pop());
  await page.reload();
  const draft = await a.get(`/api/ppc/work-orders/${id}`);
  expect(draft.status).toBe('Draft');
  expect(draft.quantity).toBe(40);
  expect(draft.bomRef).toBe(code);
  expect(draft.bomVersion).toBe(1);
  expect(draft.wipWarehouse).toBe('W2');
  expect(draft.operations).toHaveLength(2);
  expect(draft.operations.map((o: { sequence: number }) => o.sequence)).toEqual([10, 20]);

  // 11. connections: the BOM link opens this BOM version
  await page.getByRole('tab', { name: 'Connections' }).click();
  const links = page.locator('[data-panel="connections"]');
  await expect(links.locator('[data-connection="Sales order"]')).toContainText('Planned without a sales order');
  await shot(page, 'wo-02-connections');
  await links.locator('[data-connection="BOM"]').getByRole('link', { name: `${code} v1` }).click();
  await expect(page).toHaveURL(bomUrl);

  // 12. the BOM shows its work order and its quantities
  await expect(page.locator('[data-section="bom-quantities"] [data-total="planned"]')).toHaveText('40');
  await page.getByRole('tab', { name: /Work Orders/ }).click();
  const row = page.locator(`[data-table="bom-work-orders"] tr[data-work-order="${draft.number}"]`);
  await expect(row).toContainText('Draft');
  await expect(page.locator('[data-table="bom-demand"]')).toContainText('Without a sales order');
  await shot(page, 'wo-03-bom-work-orders');
  await row.getByRole('link', { name: draft.number }).click();
  await expect(page).toHaveURL(new RegExp(`/ppc/work-orders/${id}$`));

  // 13. release it: the job cards are made with it, exactly one per operation, none twice
  page.once('dialog', (d) => d.accept());
  await page.getByRole('button', { name: 'Release', exact: true }).click();
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${id}`)).status).toBe('Released');
  await expect(page.getByRole('tab', { name: 'Job Cards', selected: true })).toBeVisible();
  await expect(page.getByText(/JC-\d{6}/)).toHaveCount(2);
  await expect(page.getByRole('button', { name: 'Generate job cards for all operations' })).toHaveCount(0);
  expect((await a.get(`/api/ppc/work-orders/${id}`)).jobCards).toHaveLength(2);
});

// Quantity control: work orders planned against one sales order line never exceed what is open, in the dialog and on the server.
test('work orders from a BOM against one sales order line stop at its open quantity', async ({ page }) => {
  test.setTimeout(150_000);
  await signIn(page);
  const a = await api(page);
  const { bom } = await tradeBom(a, unique());
  const so = await submitSalesOrder(page, a, [{ itemCode: 'TRADE', quantity: 100, days: 20 }]);
  // the demo MRP of every new sales order covers it; the planner plans it from the BOM instead, so that MRP is rejected first
  await a.put(`/api/ppc/mrp-runs/${so.mrp.id}/status?to=Rejected`, { version: so.mrp.version, comment: 'Planned from the BOM instead' });

  const create = async (quantity: string) => {
    await page.goto(`/ppc/bom/portal/${bom.id}`);
    await page.getByRole('button', { name: /^Create/ }).click();
    await page.getByRole('menuitem', { name: 'Work Order' }).click();
    const dialog = page.getByRole('dialog', { name: 'Create work order' });
    await dialog.getByLabel('Sales order line').selectOption(`${so.docEntry}:0`);
    await dialog.getByLabel('Quantity to manufacture').fill(quantity);
    return dialog;
  };

  // 100 open: 60, then 30, leave 10
  let dialog = await create('60');
  await expect(dialog.locator('[data-section="demand"] [data-cell="remaining"]')).toHaveText('100');
  await dialog.getByLabel('Finished goods warehouse').selectOption('W1');
  await dialog.getByRole('button', { name: 'Create work order' }).click();
  await expect(page).toHaveURL(/\/ppc\/work-orders\/\d+$/);
  const first = await a.get(`/api/ppc/work-orders/${page.url().split('/').pop()}`);
  expect(first.salesOrderNum).toBe(so.docNum);

  dialog = await create('30');
  await expect(dialog.locator('[data-section="demand"] [data-cell="on-work-orders"]')).toHaveText('60');
  await dialog.getByLabel('Finished goods warehouse').selectOption('W1');
  await dialog.getByRole('button', { name: 'Create work order' }).click();
  await expect(page).toHaveURL(/\/ppc\/work-orders\/\d+$/);

  // 50 more: the dialog says only 10 is left and will not create it
  dialog = await create('50');
  await expect(dialog.locator('[data-section="demand"] [data-cell="remaining"]')).toHaveText('10');
  await expect(dialog.locator('[data-error="quantity"]')).toContainText(`Only 10 of SO ${so.docNum} line 1 is left to plan`);
  await expect(dialog.getByRole('button', { name: 'Create work order' })).toBeDisabled();
  await shot(page, 'wo-04-over-planning-blocked');

  // the server refuses it too, whatever a screen sends
  await expect(a.post('/api/ppc/work-orders', {
    itemCode: 'TRADE', quantity: 50, executionMode: 'Direct', warehouse: 'W1', bomSource: 'Portal', bomRef: bom.code, bomVersion: 1, salesOrderEntry: so.docEntry, salesOrderLine: 0, version: 0
  })).rejects.toThrow(/only 10 of the open 100 is left/);

  // the BOM's Work Orders tab shows the demand with what is left
  await page.keyboard.press('Escape');
  await page.goto(`/ppc/bom/portal/${bom.id}`);
  await page.getByRole('tab', { name: /Work Orders/ }).click();
  const line = page.locator(`[data-table="bom-demand"] tr[data-demand="SO ${so.docNum} line 1"]`);
  await expect(line.locator('[data-cell="remaining"]')).toHaveText('10');
  await expect(page.locator('[data-section="bom-quantities"] [data-total="planned"]')).toHaveText('90');
});

test('Create -> Work Order is disabled, with the reason, for a BOM that is not active', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());
  const draft = await a.post('/api/ppc/bom', { itemCode: 'TRADE', quantity: 1, multiLevel: false, version: 0, lines: [{ itemCode: 'RM1', quantity: 1, scrapPercent: 0, rate: 2 }], operations: [] });

  await page.goto(`/ppc/bom/portal/${draft.id}`);
  await page.getByRole('button', { name: /^Create/ }).click();
  await expect(page.getByRole('menuitem', { name: 'Work Order' })).toBeDisabled();
  await expect(page.locator('[data-section="create-blocked"]')).toContainText(/draft/i);

  // the server refuses it as well, whatever the screen says
  await expect(a.post('/api/ppc/work-orders', { itemCode: 'TRADE', quantity: 5, executionMode: 'Direct', warehouse: 'W1', bomSource: 'Portal', bomRef: draft.code, bomVersion: draft.versionNo, version: 0 })).rejects.toThrow(/-> 4\d\d/);
  await a.del(`/api/ppc/bom/portal/${draft.id}?version=${draft.version}`);
});
