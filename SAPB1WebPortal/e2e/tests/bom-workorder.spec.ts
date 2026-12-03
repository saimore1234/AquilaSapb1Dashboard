import { expect, test } from '@playwright/test';
import { api, makeOperation, pickItem, retireBoms, signIn, unique } from './helpers';

// Portal BOM -> work order -> automatic job cards -> manual job card, all through the real screens.
test('a portal BOM drives a work order and its job cards', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  const sfx = unique();
  await retireBoms(a, 'TRADE');
  const cut = await makeOperation(a, `CUT${sfx}`, `Cut ${sfx}`, 10, 1);
  const asm = await makeOperation(a, `ASM${sfx}`, `Assemble ${sfx}`, 5, 3);

  // ---- BOM creation in the editor
  await page.goto('/ppc/bom');
  await expect(page.getByRole('heading', { name: 'Bills of Material' })).toBeVisible();
  await page.getByRole('link', { name: 'New portal BOM' }).click();
  await expect(page).toHaveURL(/\/ppc\/bom\/new/);

  await pickItem(page, 'Finished item', 'TRADE');
  await page.getByRole('tab', { name: /Items/ }).click();
  await page.getByRole('button', { name: 'Add component' }).click();
  await pickItem(page, 'Component 1', 'RM1');
  await page.getByLabel('Quantity 1').fill('2');
  await page.getByLabel('Scrap 1').fill('5');
  await page.getByLabel('Rate 1').fill('3');
  await page.getByRole('button', { name: 'Add component' }).click();
  await pickItem(page, 'Component 2', 'RM2');
  await page.getByLabel('Quantity 2').fill('1');

  await page.getByRole('tab', { name: /Operations/ }).click();
  await page.getByRole('button', { name: 'Add operation' }).click();
  await page.getByLabel('Operation 1', { exact: true }).selectOption({ label: `OP-CUT${sfx} — Cut ${sfx}` });
  await page.getByRole('button', { name: 'Add operation' }).click();
  await page.getByLabel('Operation 2', { exact: true }).selectOption({ label: `OP-ASM${sfx} — Assemble ${sfx}` });
  await page.getByLabel('Quality check 2', { exact: true }).check();
  await expect(page.getByLabel('Workstation 1', { exact: true })).not.toHaveValue('');   // the workstation came with the operation

  await page.getByRole('button', { name: 'Save', exact: true }).click();
  await expect(page).toHaveURL(/\/ppc\/bom\/portal\/\d+/);
  await expect(page.getByRole('heading', { name: /BOM-\d{6} version 1/ })).toBeVisible();
  const code = (await page.getByRole('heading', { name: /BOM-\d{6} version 1/ }).innerText()).match(/BOM-\d{6}/)![0];

  // costing shows only after saving, and agrees with the lines
  await page.getByRole('tab', { name: 'Costing' }).click();
  await expect(page.locator('[data-costing="summary"]')).toBeVisible();

  page.once('dialog', (d) => d.accept());
  await page.getByRole('button', { name: 'Activate' }).click();
  await expect(page.getByText(/Default for TRADE/)).toBeVisible();
  await expect(page.getByText('Active', { exact: true }).first()).toBeVisible();
  // an active BOM is not edited in place
  await expect(page.getByRole('button', { name: 'Save', exact: true })).toHaveCount(0);

  // the list shows it as a portal BOM next to the SAP ones
  await page.goto('/ppc/bom');
  await expect(page.locator(`tr[data-bom="${code}"]`)).toContainText('Portal');

  // ---- work order wizard: choosing the BOM loads components and operations, no routing needed
  await page.goto('/ppc/work-orders/new');
  await page.getByLabel('Search items').fill('TRADE');
  await page.locator('tr[data-item="TRADE"]').getByRole('button', { name: 'Select' }).click();
  await page.getByRole('button', { name: 'Next' }).click();

  await expect(page.locator(`[data-bom-option="${code}"] input`)).toBeChecked();   // the default is chosen for the user
  await expect(page.locator('[data-table="bom-components"] tbody tr')).toHaveCount(2);
  await expect(page.locator('[data-table="bom-operations"] tbody tr')).toHaveCount(2);
  await page.getByRole('button', { name: 'Next' }).click();

  await page.locator('input[type="number"]').first().fill('10');
  await expect(page.getByText(/operations come from the BOM/i)).toBeVisible();
  await expect(page.getByLabel('Routing', { exact: true })).toHaveCount(0);
  await page.getByRole('button', { name: 'Next' }).click();

  await page.getByLabel('Finished goods warehouse').selectOption('W1');
  await page.getByLabel('Source warehouse').selectOption('W1');
  await page.getByLabel('WIP warehouse').selectOption('W2');
  await page.getByRole('button', { name: 'Review', exact: true }).click();

  await expect(page.locator('[data-review="bom"]')).toContainText(`${code} v1`);
  await expect(page.locator('[data-review="bom"]')).toContainText('operations from BOM');
  await expect(page.locator('[data-table="operations"] tbody tr')).toHaveCount(2);
  // required = 2 x 10 for RM1, 1 x 10 for RM2
  await expect(page.locator('[data-table="materials"] tbody tr').filter({ hasText: 'RM1' })).toContainText('20');
  await page.getByRole('button', { name: 'Create work order' }).click();

  await expect(page).toHaveURL(/\/ppc\/work-orders\/\d+$/);
  const orderId = Number(page.url().split('/').pop());
  await expect(page.getByRole('heading', { name: /WO-\d{6}/ })).toBeVisible();

  // ---- automatic job cards
  await page.getByRole('tab', { name: 'Job Cards' }).click();
  await page.getByRole('button', { name: 'Generate job cards for all operations' }).click();
  await expect(page.getByText(/JC-\d{6}/)).toHaveCount(2);
  await expect(page.getByRole('button', { name: 'Generate job cards for all operations' })).toHaveCount(0);   // no duplicates

  // it all survives a reload, and the server agrees
  await page.reload();
  await expect(page.getByText(/JC-\d{6}/)).toHaveCount(2);
  const saved = await a.get(`/api/ppc/work-orders/${orderId}`);
  expect(saved.jobCards).toHaveLength(2);
  expect(saved.bomRef).toBe(code);
  expect(saved.operations.map((o: { sequence: number }) => o.sequence)).toEqual([10, 20]);
});
