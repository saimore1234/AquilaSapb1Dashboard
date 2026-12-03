import { expect, test } from '@playwright/test';
import { api, signIn, tradeBom, unique } from './helpers';

// The headline journey: open an active BOM, Create -> Work Order, and the order is already filled from the BOM.
test('Create -> Work Order from an active BOM fills the order, scales the materials and saves a draft', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  const { bom } = await tradeBom(a, unique());
  const code = bom.code as string;

  // 1-2. BOM list: search, open the active BOM
  await page.goto('/ppc/bom');
  await page.getByLabel('Search BOMs').fill(code);
  await page.locator(`tr[data-bom="${code}"]`).getByRole('link').first().click();
  await expect(page).toHaveURL(/\/ppc\/bom\/portal\/\d+/);

  // 3. Create -> Work Order
  await page.getByRole('button', { name: /^Create/ }).click();
  await expect(page.getByRole('menuitem', { name: 'Work Order' })).toBeEnabled();
  await page.getByRole('menuitem', { name: 'Work Order' }).click();

  // 4-6. the BOM, item, components and operations arrive without choosing anything; the wizard opens at the quantity
  await expect(page).toHaveURL(/\/ppc\/work-orders\/new\?.*bomRef=/);
  const source = page.locator('[data-section="order-source"]');
  await expect(source).toContainText(`${code} v1`);
  await expect(source.locator('[data-field="item"]')).toHaveText('TRADE');
  await expect(page.locator('[data-table="required-materials"] tbody tr')).toHaveCount(2);
  await expect(page.getByText(/operations come from the BOM/i)).toBeVisible();
  await expect(page.getByLabel('Routing', { exact: true })).toHaveCount(0);

  // 7-8. change the quantity: requirements and cost follow (BOM is per 1 unit, RM1 x1 rate 2, RM2 x1 rate 1)
  await page.getByLabel('Quantity', { exact: true }).fill('25');
  await expect(page.locator('tr[data-material="RM1"] [data-cell="required"]')).toHaveText('25');
  await expect(page.locator('tr[data-material="RM2"] [data-cell="required"]')).toHaveText('25');
  await expect(page.locator('[data-cell="material-cost"]')).toHaveText('75');
  await page.getByLabel('Quantity', { exact: true }).fill('40');
  await expect(page.locator('tr[data-material="RM1"] [data-cell="required"]')).toHaveText('40');
  await expect(page.locator('[data-cell="material-cost"]')).toHaveText('120');
  await page.getByRole('button', { name: 'Next' }).click();

  await page.getByLabel('Finished goods warehouse').selectOption('W1');
  await page.getByLabel('Source warehouse').selectOption('W1');
  await page.getByLabel('WIP warehouse').selectOption('W2');
  await page.getByRole('button', { name: 'Review', exact: true }).click();
  await expect(page.locator('[data-review="bom"]')).toContainText(`${code} v1`);
  await expect(page.locator('[data-table="materials"] tbody tr').filter({ hasText: 'RM1' })).toContainText('40');

  // 9-10. save as a draft; reload shows the same
  await page.getByRole('button', { name: 'Create work order' }).click();
  await expect(page).toHaveURL(/\/ppc\/work-orders\/\d+$/);
  const id = Number(page.url().split('/').pop());
  await page.reload();
  const draft = await a.get(`/api/ppc/work-orders/${id}`);
  expect(draft.status).toBe('Draft');
  expect(draft.quantity).toBe(40);
  expect(draft.bomRef).toBe(code);
  expect(draft.operations).toHaveLength(2);

  // 11-13. release it and generate job cards: exactly one per operation, none twice
  page.once('dialog', (d) => d.accept());
  await page.getByRole('button', { name: 'Release', exact: true }).click();
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${id}`)).status).toBe('Released');
  await page.getByRole('tab', { name: 'Job Cards' }).click();
  await page.getByRole('button', { name: 'Generate job cards for all operations' }).click();
  await expect(page.getByText(/JC-\d{6}/)).toHaveCount(2);
  await expect(page.getByRole('button', { name: 'Generate job cards for all operations' })).toHaveCount(0);
  expect((await a.get(`/api/ppc/work-orders/${id}`)).jobCards).toHaveLength(2);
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
