import { expect, test, type Page } from '@playwright/test';
import { api, signIn, tradeBom, unique, workOrder, type Api } from './helpers';

// Distillation Sheet and Batch Sheet tabs on a work order: inherited work order data, editable tables, calculated balance and variance, save and reopen,
// submit / approve rules, revision, print, and the six masters. Made-up data; nothing is sent to SAP and no stock is posted.
const SHOTS = process.env.E2E_SHOTS;
const shot = async (page: Page, name: string) => { if (SHOTS) await page.screenshot({ path: `${SHOTS}/${name}.png`, fullPage: true }); };
const pdf = async (page: Page, name: string) => {
  if (!SHOTS) return;
  await page.emulateMedia({ media: 'print' });
  await page.pdf({ path: `${SHOTS}/${name}.pdf`, format: 'A4', printBackground: true, margin: { top: '12mm', bottom: '12mm', left: '10mm', right: '10mm' } });
  await page.emulateMedia({ media: 'screen' });
};

async function masters(a: Api, s: string) {
  // categories and instructions of this run only (codes differ per run); they apply to TRADE only so other products are untouched
  await a.post('/api/ppc/distillation-categories', { code: `DIN${s}`, name: `Input quantity ${s}`, kind: 'Input', sequenceNo: 1 });
  await a.post('/api/ppc/distillation-categories', { code: `DFR${s}`, name: `Fraction I ${s}`, kind: 'Output', sequenceNo: 2 });
  await a.post('/api/ppc/distillation-categories', { code: `DRS${s}`, name: `Residue ${s}`, kind: 'Residue', sequenceNo: 3 });
  await a.post('/api/ppc/distillation-categories', { code: `DVL${s}`, name: `Vapour loss ${s}`, kind: 'VapourLoss', sequenceNo: 4 });
  await a.post('/api/ppc/distillation-vessels', { code: `DV${s}`, name: `Vessel ${s}`, capacity: 500, capacityUom: 'Ltr' });
  await a.post('/api/ppc/batch-safety-instructions', { code: `SF1${s}`, description: `Wear goggles ${s}`, sequenceNo: 1, applicableItemCode: 'TRADE' });
  await a.post('/api/ppc/batch-safety-instructions', { code: `SF2${s}`, description: `Check earthing ${s}`, sequenceNo: 2, applicableItemCode: 'TRADE' });
  await a.post('/api/ppc/batch-parameters', { code: `AT${s}`, name: `Addition Temperature ${s}`, uom: 'C', normValue: 60, minValue: 55, maxValue: 65, sequenceNo: 1, applicableItemCode: 'TRADE' });
  await a.post('/api/ppc/batch-process-steps', { code: `ST${s}`, description: `Charge reactor ${s}`, sequenceNo: 1, stdQty: 2, uom: 'Kg', qtyBasis: 'PerUnit', applicableItemCode: 'TRADE' });
  await a.post('/api/ppc/batch-material-categories', { code: `BIN${s}`, name: `Total input ${s}`, kind: 'Input', sequenceNo: 1 });
  await a.post('/api/ppc/batch-material-categories', { code: `BOUT${s}`, name: `Output ${s}`, kind: 'Output', sequenceNo: 2 });
}

test('a distillation sheet and a batch sheet are filled in on a work order, saved, submitted, revised and printed', async ({ page }) => {
  test.setTimeout(180_000);
  const problems: string[] = [];
  page.on('console', (m) => { if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) problems.push(m.text()); });
  page.on('pageerror', (e) => problems.push(String(e)));
  // a failed request is reported by its address; the demo host has no sales dashboard endpoint, which the page shell asks for on every page
  page.on('response', (r) => { if ((r.status() === 404 || r.status() >= 500) && !r.url().endsWith('/api/dashboard')) problems.push(`${r.status()} ${r.url()}`); });

  await signIn(page);
  const a = await api(page);
  const s = unique();
  await tradeBom(a, s);
  await masters(a, s);
  const order = await workOrder(a, { mode: 'Direct', quantity: 6, release: false });

  // ---------------------------------------------------------------- the tabs and the inherited work order data
  await page.goto(`/ppc/work-orders/${order.id}`);
  await expect(page.getByRole('tab', { name: 'Distillation Sheet' })).toBeVisible();
  await expect(page.getByRole('tab', { name: 'Batch Sheet' })).toBeVisible();
  await page.getByRole('tab', { name: 'Distillation Sheet' }).click();
  await expect(page.getByText('No distillation sheet has been made for this work order yet.')).toBeVisible();
  await page.getByRole('button', { name: 'New distillation sheet' }).click();
  const facts = page.locator('[data-section="work-order-facts"]');
  await expect(facts).toContainText(order.number);
  await expect(facts).toContainText('TRADE');
  await expect(facts).toContainText('6');
  await expect(page.getByLabel('Batch quantity')).toHaveValue('6');

  // ---------------------------------------------------------------- distillation sheet
  await page.getByLabel('Batch number', { exact: true }).fill(`DB-${s}`);
  await page.getByLabel('Distillation vessel number').selectOption(`DV${s}`);
  await page.getByLabel('Distilled by').fill('Ravi');
  await page.getByLabel('Charge material').fill('Strawberry aldehyde');
  await page.getByLabel('Vacuum pump no.').fill('05');
  await page.getByLabel('Vacuum drop checked').selectOption('OK');
  await page.getByLabel('Distillation started time').fill('2026-12-17T09:00');
  await page.getByLabel('Distillation completed time').fill('2026-12-17T11:30');
  await expect(page.locator('[data-cycle]')).toHaveText('2 h 30 min');
  await page.getByLabel('Vacuum applied').check();
  await page.getByLabel('Vacuum unit').fill('mmHg');

  const readings = page.locator('[data-grid="Readings"]');
  await readings.getByRole('button', { name: 'Add row' }).click();
  await readings.getByRole('button', { name: 'Add row' }).click();
  await page.getByLabel('Readings row 1 Top temp').fill('80');
  await page.getByLabel('Readings row 1 Bottom temp').fill('120');
  await page.getByLabel('Readings row 1 Actual qty (net weight)').fill('5');
  await page.getByLabel('Readings row 2 Top temp').fill('85');
  await page.getByLabel('Readings row 2 Bottom temp').fill('125');
  await page.getByLabel('Readings row 2 Recorded by').fill('Ravi');
  await page.locator('[data-grid="Fractions"]').getByRole('button', { name: 'Add row' }).click();
  await page.getByLabel('Fractions row 1 Fraction name').fill('Fraction I');
  await page.getByLabel('Fractions row 1 Quantity').fill('4');
  await page.getByLabel('Fractions row 1 GC % / quality result').fill('98.5%');

  // material balance: rows came from the category master; 10 in, 9 out + 0.5 residue + 0.2 loss = 0.3 short, shown not corrected
  const balance = page.locator('[data-grid="Material balance"]');
  await expect(balance.locator('tbody tr')).toHaveCount(4);
  await page.getByLabel('Material balance row 1 Quantity').fill('10');
  await page.getByLabel('Material balance row 2 Quantity').fill('9');
  await page.getByLabel('Material balance row 3 Quantity').fill('0.5');
  await page.getByLabel('Material balance row 4 Quantity').fill('0.2');
  await expect(page.locator('[data-balance="Difference"]')).toHaveText('0.3');
  await expect(page.locator('[data-balance-warning]')).toContainText('Input is more than output');
  await expect(page.getByLabel('Material balance row 2 Quantity')).toHaveValue('9');

  await expect(page.locator('[data-unsaved]')).toBeVisible();
  await page.getByRole('button', { name: 'Save draft' }).click();
  await expect(page.getByText('Draft saved')).toBeVisible();
  await expect(page.locator('[data-unsaved]')).toHaveCount(0);

  // a mismatch blocks Submit until it is explained, and says why
  page.once('dialog', (d) => d.accept());
  await page.getByRole('button', { name: 'Submit', exact: true }).click();
  await expect(page.getByText(/does not reconcile/).first()).toBeVisible();
  await page.getByLabel('Remarks', { exact: true }).fill('0.3 kg held up in the condenser line');
  await shot(page, 'distillation-sheet-1920');

  // saved and reopened: everything is still there
  await page.reload();
  await page.getByRole('tab', { name: 'Distillation Sheet' }).click();
  await expect(page.getByLabel('Batch number', { exact: true })).toHaveValue(`DB-${s}`);
  await expect(page.getByLabel('Readings row 2 Top temp')).toHaveValue('85');
  await expect(page.getByLabel('Charge material')).toHaveValue('Strawberry aldehyde');
  await expect(page.getByLabel('Vacuum drop checked')).toHaveValue('OK');
  await expect(page.getByLabel('Fractions row 1 GC % / quality result')).toHaveValue('98.5%');
  await expect(page.locator('[data-cycle]')).toHaveText('2 h 30 min');

  await page.getByLabel('Remarks', { exact: true }).fill('0.3 kg held up in the condenser line');
  page.once('dialog', (d) => d.accept());
  await page.getByRole('button', { name: 'Submit', exact: true }).click();
  await expect(page.getByText('Submitted', { exact: true }).first()).toBeVisible();
  await expect(page.getByLabel('Batch number', { exact: true })).toBeDisabled();           // locked
  await expect(page.getByRole('button', { name: 'Save draft' })).toHaveCount(0);
  // the submitter cannot approve their own sheet
  page.once('dialog', (d) => d.accept());
  await page.getByRole('button', { name: 'Approve', exact: true }).click();
  await expect(page.getByText(/cannot approve it/)).toBeVisible();
  // revise: a new draft revision, the submitted one is kept
  page.once('dialog', (d) => d.accept());
  await page.getByRole('button', { name: 'Revise' }).click();
  await expect(page.getByText('New revision made')).toBeVisible();
  await expect(page.getByText('Revision 1')).toBeVisible();
  await expect(page.getByLabel('Choose distillation sheet').locator('option')).toHaveCount(2);
  await pdf(page, 'distillation-sheet');

  // ---------------------------------------------------------------- batch sheet
  await page.getByRole('tab', { name: 'Batch Sheet' }).click();
  await page.getByRole('button', { name: 'New batch sheet' }).click();
  await expect(page.getByLabel('Production quantity')).toHaveValue('6');
  const safety = page.locator('[data-grid="Safety instructions"]');
  await expect(safety).toContainText(`Wear goggles ${s}`);
  await expect(safety.locator('tbody tr')).toHaveCount(2);
  // raw materials from the work order BOM: 1 per unit x 6
  const materials = page.locator('[data-grid="Raw materials"]');
  await expect(materials.locator('tbody tr')).toHaveCount(2);
  await expect(page.getByLabel('Raw materials row 1 BOM / proportional qty')).toHaveValue('6');
  await page.getByLabel('Raw materials row 1 Actual qty').fill('5.5');
  await expect(materials.locator('[data-variance="-0.5"]')).toBeVisible();
  // proportional quantity follows the production quantity
  await page.getByLabel('Production quantity').fill('10');
  await expect(page.getByLabel('Raw materials row 1 BOM / proportional qty')).toHaveValue('10');
  await page.getByLabel('Production quantity').fill('6');

  await page.getByLabel('Batch number', { exact: true }).fill(`BN-${s}`);
  await page.getByLabel('Reactor number').fill('R-2');
  await page.getByLabel('Parameters row 1 Actual value').fill('70');
  await expect(page.locator('[data-out-of-range]')).toBeVisible();
  await page.getByLabel('Parameters row 1 Actual value').fill('60');
  await expect(page.locator('[data-out-of-range]')).toHaveCount(0);
  await expect(page.getByLabel('Process steps row 1 Proportional qty')).toHaveValue('12');      // 2 per unit x 6
  await page.getByLabel('Process steps row 1 Actual qty').fill('12');
  await page.getByLabel('Process steps row 1 Operator').fill('Ravi');
  const bb = page.locator('[data-grid="Material balance"]');
  await expect(bb.locator('tbody tr')).toHaveCount(2);
  await page.getByLabel('Material balance row 1 Quantity').fill('12');
  await page.getByLabel('Material balance row 2 Quantity').fill('12');
  await expect(page.locator('[data-balance="Difference"]')).toHaveText('0');
  await expect(page.locator('[data-balance-warning]')).toHaveCount(0);

  // submit is refused while safety instructions are pending
  await page.getByRole('button', { name: 'Save draft' }).click();
  await expect(page.getByText('Draft saved')).toBeVisible();
  page.once('dialog', (d) => d.accept());
  await page.getByRole('button', { name: 'Submit', exact: true }).click();
  await expect(page.getByText(/not yet checked/).first()).toBeVisible();
  await page.getByLabel('Safety instruction 1 status').selectOption('Checked');
  await page.getByLabel('Safety instruction 2 status').selectOption('NotApplicable');
  await page.getByLabel('Safety instruction 2 remarks').fill('no hot work');
  await page.getByRole('button', { name: 'Save draft' }).click();
  await expect(page.getByText('Draft saved')).toBeVisible();
  await expect(safety.locator('tbody tr').first()).toContainText('administrator');            // who checked it, from the server
  await shot(page, 'batch-sheet-1920');
  await pdf(page, 'batch-sheet');

  await page.reload();
  await page.getByRole('tab', { name: 'Batch Sheet' }).click();
  await expect(page.getByLabel('Batch number', { exact: true })).toHaveValue(`BN-${s}`);
  await expect(page.getByLabel('Raw materials row 1 Actual qty')).toHaveValue('5.5');
  await expect(page.getByLabel('Safety instruction 2 remarks')).toHaveValue('no hot work');
  page.once('dialog', (d) => d.accept());
  await page.getByRole('button', { name: 'Submit', exact: true }).click();
  await expect(page.getByText('Submitted', { exact: true }).first()).toBeVisible();

  // ---------------------------------------------------------------- what the API holds is what the screen showed
  const saved = await a.get(`/api/ppc/work-orders/${order.id}/batch-sheets`);
  expect(saved.length).toBe(1);
  const sheet = await a.get(`/api/ppc/work-orders/${order.id}/batch-sheets/${saved[0].id}`);
  expect([sheet.status, sheet.batchNo, sheet.materials[0].actualQty, sheet.materials[0].difference]).toEqual(['Submitted', `BN-${s}`, 5.5, -0.5]);
  const unchanged = await a.get(`/api/ppc/work-orders/${order.id}`);
  expect([unchanged.status, unchanged.quantity, unchanged.version]).toEqual([order.status, 6, order.version]);   // the work order is untouched

  // narrow screens: still usable (tables scroll inside their own box, the page does not)
  for (const [w, h] of [[1536, 864], [1024, 768], [390, 844]] as const) {
    await page.setViewportSize({ width: w, height: h });
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow, `page overflows at ${w}px`).toBeLessThanOrEqual(1);
    await shot(page, `batch-sheet-${w}`);
  }
  expect(problems.join('\n')).toBe('');
});

test('the six masters are managed from the Manufacturing menu', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const s = unique();
  for (const [path, single, code, fill] of [
    ['batch-safety-instructions', 'safety instruction', `MS${s}`, { Instruction: 'Keep the area ventilated' }],
    ['batch-parameters', 'batch parameter', `MP${s}`, { Name: `Addition Time ${s}` }],
    ['batch-process-steps', 'process step', `MT${s}`, { 'Process step': 'Heat to 60' }],
    ['batch-material-categories', 'category', `MC${s}`, { Name: `Residue ${s}` }],
    ['distillation-categories', 'category', `DC${s}`, { Name: `Fraction II ${s}` }],
    ['distillation-vessels', 'vessel', `MV${s}`, { Name: `Vessel ${s}` }]
  ] as [string, string, string, Record<string, string>][]) {
    await page.goto(`/ppc/${path}`);
    await page.getByRole('button', { name: `New ${single}` }).click();
    const dialog = page.getByRole('dialog');
    await dialog.getByLabel('Code', { exact: false }).first().fill(code);
    for (const [label, value] of Object.entries(fill)) await dialog.getByLabel(label, { exact: false }).first().fill(value);
    await dialog.getByRole('button', { name: 'Save' }).click();
    await page.getByRole('textbox', { name: 'Search' }).fill(code);
    const row = page.locator('tbody tr').filter({ hasText: code });
    await expect(row).toHaveCount(1);
    await expect(row).toContainText('Active');
  }
  await shot(page, 'masters-vessels');
});
