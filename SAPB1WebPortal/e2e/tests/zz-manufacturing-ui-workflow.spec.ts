import { expect, test, type Page } from '@playwright/test';
import { api, signIn, signInAs, tradeBom, unique, type Api } from './helpers';

/**
 * The whole manufacturing flow driven through the browser with clicks and form entries (the earlier audit used the API for much of it):
 * BOM -> Create work order dialog -> Release -> material transfer / issue / consumption screens -> Production entry -> Batch Sheet and
 * Distillation Sheet typed in by a planner and approved by a different user -> Finish -> Finished goods receipt -> Closure review -> Close.
 * The inventory / MRP snapshot is taken before and after the sheets are used. Made-up data on the demo host; nothing is sent to SAP.
 */
const SHOTS = process.env.E2E_SHOTS;
const shot = async (page: Page, name: string) => { if (SHOTS) await page.screenshot({ path: `${SHOTS}/${name}.png`, fullPage: true }); };
const today = () => new Date().toISOString().slice(0, 10);

async function snapshot(a: Api, orderId: number) {
  const pick = async (p: string) => { try { return JSON.stringify(await a.get(p)); } catch (e) { return `ERR ${String(e).slice(0, 50)}`; } };
  return { availability: await pick('/api/ppc/materials/availability'), materials: await pick(`/api/ppc/work-orders/${orderId}/materials`), movements: await pick('/api/ppc/movements?pageSize=200'), mrp: await pick('/api/ppc/mrp-runs?pageSize=100') };
}

/** Only this test's masters apply to the sheets: the other specs' leftovers are switched off so the screens show exactly what was set up. */
async function onlyMine(a: Api, s: string) {
  for (const m of ['distillation-categories', 'distillation-vessels', 'batch-safety-instructions', 'batch-parameters', 'batch-process-steps', 'batch-material-categories']) {
    const list = await a.get(`/api/ppc/${m}?pageSize=200`);
    for (const row of list.items ?? list) if (row.status !== 'Inactive' && !String(row.code).startsWith('TEST_')) await a.put(`/api/ppc/${m}/${row.id}`, { ...row, status: 'Inactive', version: row.version });
  }
  await a.post('/api/ppc/distillation-categories', { code: `TEST_UI_IN${s}`, name: `TEST_ Charge ${s}`, kind: 'Input', sequenceNo: 1 });
  await a.post('/api/ppc/distillation-categories', { code: `TEST_UI_OUT${s}`, name: `TEST_ Pure ${s}`, kind: 'Output', sequenceNo: 2 });
  await a.post('/api/ppc/distillation-categories', { code: `TEST_UI_RES${s}`, name: `TEST_ Residue ${s}`, kind: 'Residue', sequenceNo: 3 });
  await a.post('/api/ppc/distillation-vessels', { code: `TEST_UI_V${s}`, name: `TEST_ Vessel ${s}`, capacity: 500, capacityUom: 'Kg' });
  await a.post('/api/ppc/batch-safety-instructions', { code: `TEST_UI_S1${s}`, description: `TEST_ Wear goggles ${s}`, sequenceNo: 1, applicableItemCode: 'TRADE' });
  await a.post('/api/ppc/batch-safety-instructions', { code: `TEST_UI_S2${s}`, description: `TEST_ Check earthing ${s}`, sequenceNo: 2, applicableItemCode: 'TRADE' });
  await a.post('/api/ppc/batch-parameters', { code: `TEST_UI_P${s}`, name: `TEST_ Addition temperature ${s}`, uom: 'C', normValue: 60, minValue: 55, maxValue: 65, sequenceNo: 1, applicableItemCode: 'TRADE' });
  await a.post('/api/ppc/batch-process-steps', { code: `TEST_UI_T${s}`, description: `TEST_ Charge reactor ${s}`, sequenceNo: 1, stdQty: 2, uom: 'Kg', qtyBasis: 'PerUnit', applicableItemCode: 'TRADE' });
  await a.post('/api/ppc/batch-material-categories', { code: `TEST_UI_BI${s}`, name: `TEST_ Total input ${s}`, kind: 'Input', sequenceNo: 1 });
  await a.post('/api/ppc/batch-material-categories', { code: `TEST_UI_BO${s}`, name: `TEST_ Output ${s}`, kind: 'Output', sequenceNo: 2 });
}

async function move(page: Page, material: string, quantity: string, button: RegExp) {
  await page.getByLabel('Material', { exact: true }).selectOption(material);
  await page.getByLabel('Movement quantity').fill(quantity);
  await page.getByRole('button', { name: button }).click();
}

/** Types the balance quantities by CATEGORY NAME (rows also come from the fractions and from other masters, so a row position proves nothing); every other row is set to 0. */
async function fillBalance(page: Page, byName: Record<string, string>) {
  const names = await page.locator('[aria-label^="Material balance row"][aria-label$="Category"]').evaluateAll((els) => els.map((e) => (e as HTMLInputElement).value));
  for (let i = 0; i < names.length; i++) {
    const hit = Object.keys(byName).find((k) => names[i].includes(k));
    await page.getByLabel(`Material balance row ${i + 1} Quantity`).fill(hit ? byName[hit] : '0');
  }
}

test('UI-WF: the full manufacturing flow by clicks, with the sheets typed in by one user and approved by another', async ({ page }) => {
  test.setTimeout(420_000);
  const problems: string[] = [];
  page.on('console', (m) => { if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) problems.push(m.text()); });
  page.on('pageerror', (e) => problems.push(String(e)));
  await page.addInitScript(() => { window.print = () => undefined; });

  await signIn(page);
  let a = await api(page);
  const s = unique();
  const { bom } = await tradeBom(a, s);
  await onlyMine(a, s);
  const settings = await a.get('/api/ppc/manufacturing-settings');

  // ------------------------------------------------------------ 1. BOM -> Create -> Work Order (dialog), then Release
  await page.goto('/ppc/bom');
  await page.getByLabel('Search BOMs').fill(bom.code);
  await page.locator(`tr[data-bom="${bom.code}"]`).getByRole('link').first().click();
  await page.getByRole('button', { name: /^Create/ }).click();
  await page.getByRole('menuitem', { name: 'Work Order' }).click();
  const dialog = page.getByRole('dialog', { name: 'Create work order' });
  await dialog.getByLabel('Execution').selectOption('Direct');
  await dialog.getByLabel('Quantity to manufacture').fill('6');
  await dialog.getByLabel('Finished goods warehouse').selectOption('W1');
  await dialog.getByLabel('Source warehouse').selectOption('W1');
  await dialog.getByLabel('WIP warehouse').selectOption('W2');
  await dialog.getByRole('button', { name: 'Create work order' }).click();
  await expect(page).toHaveURL(/\/ppc\/work-orders\/\d+$/);
  const id = Number(page.url().split('/').pop());
  page.once('dialog', (x) => x.accept());
  await page.getByRole('button', { name: 'Release', exact: true }).click();
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${id}`)).status).toBe('Released');
  await shot(page, 'ui-wf-01-released');

  // ------------------------------------------------------------ 2. materials through the screens: transfer, issue
  const pick = (n: number) => page.getByLabel('Work order', { exact: true }).selectOption(String(n));
  const cell = (item: string, name: string) => page.locator(`tr[data-material="${item}"] [data-cell="${name}"]`);
  await page.goto('/ppc/materials/transfer'); await pick(id);
  await move(page, 'RM1', '6', /Save transfer/); await expect(cell('RM1', 'transferred')).toHaveText('6');
  await move(page, 'RM2', '6', /Save transfer/); await expect(cell('RM2', 'transferred')).toHaveText('6');
  await page.goto('/ppc/materials/issue'); await pick(id);
  await move(page, 'RM1', '6', /Save issue/); await expect(cell('RM1', 'issued')).toHaveText('6');
  await move(page, 'RM2', '6', /Save issue/); await expect(cell('RM2', 'issued')).toHaveText('6');

  // ------------------------------------------------------------ 3. production entry: step 10, step 20; then consumption
  await page.goto('/ppc/production-entry'); await pick(id);
  const entry = page.locator('[data-table="entry-operations"]');
  await entry.locator('[data-step="10"]').getByRole('button', { name: 'Report production' }).click();
  let d = page.getByRole('dialog');
  await d.getByLabel('Good quantity').fill('6'); await d.getByLabel('Rejected quantity').fill('0'); await d.getByLabel('Operator').selectOption('ravi');
  await d.getByRole('button', { name: 'Report', exact: true }).click();
  await expect(entry.locator('[data-step="10"]')).toContainText('Done');
  await page.goto('/ppc/materials/consumption'); await pick(id);
  await move(page, 'RM1', '6', /Save consumption/); await expect(cell('RM1', 'consumed')).toHaveText('6');
  await move(page, 'RM2', '6', /Save consumption/); await expect(cell('RM2', 'consumed')).toHaveText('6');
  await page.goto('/ppc/production-entry'); await pick(id);
  await entry.locator('[data-step="20"]').getByRole('button', { name: 'Report production' }).click();
  d = page.getByRole('dialog');
  await d.getByLabel('Good quantity').fill('6'); await d.getByLabel('Rejected quantity').fill('0'); await d.getByLabel('Operator').selectOption('ravi');
  await d.getByRole('button', { name: 'Report', exact: true }).click();
  await expect(entry.locator('[data-step="20"]')).toContainText('Done');
  await shot(page, 'ui-wf-02-production-done');

  // ------------------------------------------------------------ 4. the inventory / MRP picture BEFORE any sheet is touched
  const before = await snapshot(a, id);

  // ------------------------------------------------------------ 5. Batch Sheet and Distillation Sheet typed in by the planner (submitter)
  await signInAs(page, 'Planner'); a = await api(page);
  await page.goto(`/ppc/work-orders/${id}`);
  await page.getByRole('tab', { name: 'Distillation Sheet' }).click();
  await page.getByRole('button', { name: 'New distillation sheet' }).click();
  await page.getByLabel('Batch number', { exact: true }).fill(`TEST_DB-${s}`);
  await page.getByLabel('Distillation vessel number').selectOption(`TEST_UI_V${s}`);
  await page.getByLabel('Distilled by').fill('Ravi');
  await page.getByLabel('Charge material').fill('TEST_ aldehyde');
  await page.getByLabel('Distillation started time').fill(`${today()}T09:00`);
  await page.getByLabel('Distillation completed time').fill(`${today()}T11:30`);
  await expect(page.locator('[data-cycle]')).toHaveText('2 h 30 min');
  await page.locator('[data-grid="Readings"]').getByRole('button', { name: 'Add row' }).click();
  await page.getByLabel('Readings row 1 Top temp').fill('80'); await page.getByLabel('Readings row 1 Bottom temp').fill('120'); await page.getByLabel('Readings row 1 Actual qty (net weight)').fill('9');
  await page.locator('[data-grid="Fractions"]').getByRole('button', { name: 'Add row' }).click();
  await page.getByLabel('Fractions row 1 Fraction name').fill('Fraction I'); await page.getByLabel('Fractions row 1 Quantity').fill('9');
  await fillBalance(page, { [`Charge ${s}`]: '10', [`Pure ${s}`]: '9', [`Residue ${s}`]: '1' });
  await expect(page.locator('[data-balance="Difference"]')).toHaveText('0');
  await page.getByRole('button', { name: 'Save draft' }).click(); await expect(page.getByText('Draft saved')).toBeVisible();
  page.once('dialog', (x) => x.accept()); await page.getByRole('button', { name: 'Submit', exact: true }).click();
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${id}/distillation-sheets`))[0]?.status).toBe('Submitted');

  await page.getByRole('tab', { name: 'Batch Sheet' }).click();
  await page.getByRole('button', { name: 'New batch sheet' }).click();
  await expect(page.getByLabel('Raw materials row 1 BOM / proportional qty')).toHaveValue('6');
  await page.getByLabel('Batch number', { exact: true }).fill(`TEST_BN-${s}`); await page.getByLabel('Reactor number').fill('R-9');
  await page.getByLabel('Raw materials row 1 Actual qty').fill('6'); await page.getByLabel('Raw materials row 2 Actual qty').fill('6');
  await page.getByLabel('Parameters row 1 Actual value').fill('60');
  await page.getByLabel('Process steps row 1 Actual qty').fill('12'); await page.getByLabel('Process steps row 1 Operator').fill('Ravi');
  const safetyCount = await page.locator('select[aria-label^="Safety instruction"][aria-label$="status"]').count();
  for (let i = 1; i <= safetyCount; i++) await page.getByLabel(`Safety instruction ${i} status`).selectOption('Checked');
  await fillBalance(page, { [`Total input ${s}`]: '12', [`Output ${s}`]: '12' });
  await page.getByRole('button', { name: 'Save draft' }).click(); await expect(page.getByText('Draft saved')).toBeVisible();
  page.once('dialog', (x) => x.accept()); await page.getByRole('button', { name: 'Submit', exact: true }).click();
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${id}/batch-sheets`))[0]?.status).toBe('Submitted');
  await shot(page, 'ui-wf-03-batch-submitted');

  // the submitter's own Approve is refused (the planner has no Approve right at all; the screen offers no button)
  await expect(page.getByRole('button', { name: 'Approve', exact: true })).toHaveCount(0);

  // ------------------------------------------------------------ 6. a different user (production manager) approves both, by clicking
  await signInAs(page, 'ProductionManager'); a = await api(page);
  await page.goto(`/ppc/work-orders/${id}`);
  for (const tab of ['Batch Sheet', 'Distillation Sheet']) {
    await page.getByRole('tab', { name: tab }).click();
    page.once('dialog', (x) => x.accept());
    await page.getByRole('button', { name: 'Approve', exact: true }).click();
    await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${id}/${tab === 'Batch Sheet' ? 'batch' : 'distillation'}-sheets`))[0]?.status).toBe('Approved');
  }
  await shot(page, 'ui-wf-04-approved');
  const batch = (await a.get(`/api/ppc/work-orders/${id}/batch-sheets`))[0]; const dist = (await a.get(`/api/ppc/work-orders/${id}/distillation-sheets`))[0];
  const bFull = await a.get(`/api/ppc/work-orders/${id}/batch-sheets/${batch.id}`); const dFull = await a.get(`/api/ppc/work-orders/${id}/distillation-sheets/${dist.id}`);
  expect([bFull.status, bFull.submittedBy, bFull.approvedBy]).toEqual(['Approved', 'planner-user', 'productionmanager-user']);
  expect([dFull.status, dFull.submittedBy, dFull.approvedBy]).toEqual(['Approved', 'planner-user', 'productionmanager-user']);

  // ------------------------------------------------------------ 7. the sheets left stock, reservations, movements and MRP exactly as they were
  const after = await snapshot(a, id);
  expect(after).toEqual(before);

  // ------------------------------------------------------------ 8. Finish, receive the finished goods, review and close
  await signIn(page); a = await api(page);
  await page.goto(`/ppc/work-orders/${id}`);
  // a Direct order (no job cards) is completed with the Complete button; the Finish dialog belongs to job card orders
  page.once('dialog', (x) => x.accept());
  await page.getByRole('button', { name: 'Complete', exact: true }).click();
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${id}`)).status).toBe('Completed');
  await page.goto('/ppc/finished-goods'); await pick(id);
  await page.locator('[data-section="to-receive"]').getByRole('button', { name: 'Receive' }).click();
  await expect(page.locator('[data-table="receipts"] tbody tr').first()).toBeVisible();
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${id}/receipts`)).reduce((t: number, r: { quantity: number }) => t + r.quantity, 0)).toBe(6);
  await a.put('/api/ppc/manufacturing-settings', { approveCostVariance: false, version: settings.version });
  try {
    await page.goto(`/ppc/work-orders/${id}`); await page.locator('[data-action="closure-review"]').click();
    const review = page.getByRole('dialog', { name: 'Closure review' });
    await expect(review.locator('[data-closure-state]')).toBeVisible();
    await review.locator('[data-tab="Notes"]').click(); await review.getByLabel('Closure remarks').fill('TEST_ UI workflow closure');
    await review.locator('[data-action="confirm-close"]').click();
    await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${id}`)).status).toBe('Closed');
  } finally { const cur = await a.get('/api/ppc/manufacturing-settings'); await a.put('/api/ppc/manufacturing-settings', { ...settings, version: cur.version }); }
  await shot(page, 'ui-wf-05-closed');

  // ------------------------------------------------------------ 9. the closed order: its sheets can be viewed and printed, nothing else
  await page.reload();
  await page.getByRole('tab', { name: 'Batch Sheet' }).click();
  await expect(page.locator('[data-sheet-frozen]')).toContainText('Closed');
  for (const name of ['New batch sheet', 'Save draft', 'Submit', 'Approve', 'Revise', 'Cancel sheet']) await expect(page.getByRole('button', { name, exact: true })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Print / Save as PDF' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'History', exact: true })).toBeVisible();
  expect(problems, problems.join(' | ')).toEqual([]);
});
