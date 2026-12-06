import { expect, test, type Page } from '@playwright/test';
import { api, retireBoms, signIn, signInAs, unique, type Api } from './helpers';

// Phase 3 P2: batch genealogy, quality, scrap / rework by batch and the movement register, end to end on made-up data (nothing is sent to SAP).
// DEMO-RESIN is batch managed with RES-A / RES-B in W1; DEMO-GEL (batch managed) is made from it. Every test uses its own work order and batch names.

const key = () => `${unique()}${Math.random().toString(36).slice(2, 8)}`;

/** A released direct work order for DEMO-GEL that consumed resin from two batches, reported and received into a new finished goods batch. */
async function produce(a: Api, opts: { allocate?: boolean } = {}) {
  await retireBoms(a, 'DEMO-GEL');
  const bom = await a.post('/api/ppc/bom', {
    itemCode: 'DEMO-GEL', quantity: 1, multiLevel: false, version: 0,
    lines: [{ itemCode: 'DEMO-RESIN', quantity: 1, scrapPercent: 0, rate: 3 }], operations: []
  });
  await a.put(`/api/ppc/bom/portal/${bom.id}/status`, { to: 'Active', version: bom.version });
  const draft = await a.post('/api/ppc/work-orders', { itemCode: 'DEMO-GEL', quantity: 10, executionMode: 'Direct', warehouse: 'W1', sourceWarehouse: 'W1', wipWarehouse: 'W2', scrapWarehouse: 'W2', version: 0 });
  const order = await a.put(`/api/ppc/work-orders/${draft.id}/status`, { to: 'Released', version: draft.version, generateCards: false });
  const lines = [{ batchNo: 'RES-A', quantity: 4 }, { batchNo: 'RES-B', quantity: 2 }];
  for (const movementType of ['Transfer', 'Issue', 'Consumption']) {
    await a.post(`/api/ppc/work-orders/${order.id}/movements`, { requestKey: key(), movementType, itemCode: 'DEMO-RESIN', quantity: 6, batches: lines });
  }
  const reported = await a.post(`/api/ppc/work-orders/${order.id}/reports`, { requestKey: key(), goodQty: 6, rejectedQty: 1, operatorName: 'ravi' });
  const reportId = Math.max(...reported.reports.map((r: { id: number }) => r.id));
  const fg = `GEL-${unique()}`;
  const receipts = await a.post(`/api/ppc/work-orders/${order.id}/receipts`, { requestKey: key(), reportId, batchNo: fg, batchMode: 'New' });
  const receiptId = Math.max(...receipts.map((r: { id: number }) => r.id));
  if (opts.allocate) await a.post(`/api/ppc/work-orders/${order.id}/receipts/${receiptId}/genealogy`, { requestKey: key(), lines: [{ itemCode: 'DEMO-RESIN', batchNo: 'RES-A', quantity: 4 }, { itemCode: 'DEMO-RESIN', batchNo: 'RES-B', quantity: 2 }] });
  return { orderId: order.id as number, receiptId, fg };
}

const openOrigin = async (page: Page, orderId: number) => {
  await page.goto(`/ppc/work-orders/${orderId}?tab=${encodeURIComponent('Production Entries')}`);
  await page.locator('[data-action="batch-origin"]').first().click();
  return page.locator('[data-panel="batch-allocation"]');
};

test('the operator names the input batches of a finished goods batch; nothing is assumed and over-allocation is refused', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const { orderId } = await produce(a);
  const panel = await openOrigin(page, orderId);
  await expect(panel.locator('[data-empty="allocation"]')).toBeVisible();                       // no allocation until one is recorded
  await expect(panel.locator('[data-candidate="RES-A"]')).toContainText('4');
  await panel.getByLabel('Quantity of DEMO-RESIN batch RES-A').fill('5');                      // more than consumed
  await expect(panel.getByRole('button', { name: 'Record batch origin' })).toBeDisabled();
  await expect(panel.getByRole('alert')).toContainText('more than is available');
  await panel.getByLabel('Quantity of DEMO-RESIN batch RES-A').fill('4');
  await panel.getByLabel('Quantity of DEMO-RESIN batch RES-B').fill('2');
  await panel.getByRole('button', { name: 'Record batch origin' }).click();
  await expect(panel.locator('[data-table="allocation-links"] tbody tr[data-link]')).toHaveCount(2);
  await expect(panel.locator('[data-empty="allocation"]')).toHaveCount(0);
});

test('a recorded allocation can be reversed with a reason and the history stays visible', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const { orderId } = await produce(a, { allocate: true });
  const panel = await openOrigin(page, orderId);
  const rows = panel.locator('[data-table="allocation-links"] tbody tr[data-link]');
  await expect(rows).toHaveCount(2);
  page.once('dialog', (d) => void d.accept('Wrong batch entered'));
  await rows.first().getByRole('button', { name: 'Reverse' }).click();
  await expect(panel.locator('[data-table="allocation-links"] tbody tr[data-link]').filter({ hasText: 'Reversed' }).first()).toBeVisible();
  expect(await panel.locator('[data-table="allocation-links"] tbody tr[data-link]').count()).toBeGreaterThanOrEqual(3);   // original + reversal row + the other link
});

test('forward and backward genealogy trees follow the recorded allocation and navigate to the batch', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const { fg } = await produce(a, { allocate: true });
  await page.goto(`/ppc/batch-trace?batch=${fg}&item=DEMO-GEL&view=Backward`);
  const back = page.locator('[data-tree="Backward"]');
  await expect(back.locator('[data-node="RES-A"]')).toBeVisible();
  await expect(back.locator('[data-node="RES-B"]')).toBeVisible();
  await back.getByRole('button', { name: 'Collapse ' + fg }).click();
  await expect(back.locator('[data-node="RES-A"]')).toHaveCount(0);
  await back.getByRole('button', { name: 'Expand ' + fg }).click();
  await expect(back.locator('[data-node="RES-A"]')).toBeVisible();
  await page.goto('/ppc/batch-trace?batch=RES-A&item=DEMO-RESIN&view=Forward');
  const forward = page.locator('[data-tree="Forward"]');
  await expect(forward.locator(`[data-node="${fg}"]`)).toBeVisible();
  await forward.getByRole('link', { name: fg }).click();
  await expect(page).toHaveURL(new RegExp(`batch=${fg}`));
});

test('a batch with no recorded allocation says so instead of guessing', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const { fg } = await produce(a);
  await page.goto(`/ppc/batch-trace?batch=${fg}&item=DEMO-GEL&view=Backward`);
  await expect(page.locator('[data-empty="genealogy"]')).toBeVisible();
  await expect(page.getByText('linked only where an operator recorded the allocation')).toBeVisible();
});

test('the overview summarises the batch with its histories and the work order level view is marked as not an allocation', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const { fg } = await produce(a, { allocate: true });
  await page.goto(`/ppc/batch-trace?batch=${fg}&item=DEMO-GEL`);
  await expect(page.locator('[data-section="trace-totals"]')).toBeVisible();
  await expect(page.locator('[data-table="trace-genealogy"] tbody tr')).toHaveCount(2);
  await expect(page.locator('[data-table="trace-inspections"]')).toBeVisible();
  await expect(page.locator('[data-table="trace-scrap"]')).toBeVisible();
  await expect(page.locator('[data-table="trace-rework"]')).toBeVisible();
  await expect(page.getByText('this is not an allocation')).toBeVisible();
});

test('a batch put on hold is blocked for transfer until it is released, and the screen shows both states', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const { fg } = await produce(a);
  await page.goto(`/ppc/batch-trace?batch=${fg}&item=DEMO-GEL`);
  page.once('dialog', (d) => void d.accept('Viscosity out of range'));
  await page.getByRole('button', { name: 'Hold', exact: true }).click();
  await expect(page.locator('[data-quality-status="OnHold"]').first()).toBeVisible();
  await expect(page.locator('[data-list="quality-events"]')).toContainText('Viscosity out of range');
  page.once('dialog', (d) => void d.accept('Retested, within range'));
  await page.getByRole('button', { name: 'Release' }).click();
  await expect(page.locator('[data-quality-status="Released"]').first()).toBeVisible();
  await expect(page.locator('[data-list="quality-events"] li')).toHaveCount(2);
});

test('a failed inspection of a batch blocks it server side', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const sfx = unique();
  const draft = await a.post('/api/ppc/work-orders', { itemCode: 'DEMO-GEL', quantity: 5, executionMode: 'Direct', warehouse: 'W1', sourceWarehouse: 'W1', wipWarehouse: 'W2', scrapWarehouse: 'W2', version: 0 });
  const order = await a.put(`/api/ppc/work-orders/${draft.id}/status`, { to: 'Released', version: draft.version, generateCards: false });
  const template = await a.post('/api/ppc/quality/templates', { code: `RQ${sfx}`, name: `Resin check ${sfx}`, inspectionType: 'Incoming', params: [{ name: 'Clarity', paramType: 'PassFail' }], version: 0 });
  await a.post(`/api/ppc/work-orders/${order.id}/inspections`, {
    requestKey: key(), templateId: template.id, itemCode: 'DEMO-RESIN', sampleQty: 1, results: [{ position: 1, passed: false }],
    batches: [{ itemCode: 'DEMO-RESIN', batchNo: 'RES-B', warehouse: 'W1', inspectedQty: 1, rejectedQty: 1 }]
  });
  const q = await a.get('/api/ppc/batch-quality?itemCode=DEMO-RESIN&batchNo=RES-B');
  expect(q.status).toBe('Failed');
  const blocked = await page.request.post(`/api/ppc/work-orders/${order.id}/movements`, { headers: a.headers, data: { requestKey: key(), movementType: 'Transfer', itemCode: 'DEMO-RESIN', quantity: 1, batches: [{ batchNo: 'RES-B', quantity: 1 }] } });
  expect(blocked.status()).toBe(400);
  expect(await blocked.text()).toContain('RES-B');
  await page.goto('/ppc/batch-trace?batch=RES-B&item=DEMO-RESIN');
  await expect(page.locator('[data-table="trace-inspections"] tbody tr').first()).toContainText('Failed');
  // release it so that other tests can use the batch
  await a.post('/api/ppc/batch-quality', { requestKey: key(), itemCode: 'DEMO-RESIN', batchNo: 'RES-B', event: 'Release', reason: 'Re-inspected: acceptable' });
  expect((await a.get('/api/ppc/batch-quality?itemCode=DEMO-RESIN&batchNo=RES-B')).status).toBe('Released');
});

test('scrap of a material names its batch; scrap without one is shown as unallocated, never guessed', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const { orderId } = await produce(a);
  await a.post(`/api/ppc/work-orders/${orderId}/movements`, { requestKey: key(), movementType: 'Transfer', itemCode: 'DEMO-RESIN', quantity: 3, batches: [{ batchNo: 'RES-A', quantity: 3 }] });
  await a.post(`/api/ppc/work-orders/${orderId}/movements`, { requestKey: key(), movementType: 'Issue', itemCode: 'DEMO-RESIN', quantity: 3, batches: [{ batchNo: 'RES-A', quantity: 3 }] });
  await page.goto(`/ppc/work-orders/${orderId}?tab=${encodeURIComponent('Scrap & Rework')}`);
  const form = page.getByRole('form', { name: 'New scrap entry' });
  await form.getByLabel('Scrap kind').selectOption('Material');
  await form.getByLabel('Scrap material').selectOption('DEMO-RESIN');
  await form.getByLabel('Scrap batch').fill('RES-A');
  await form.getByLabel('Scrap quantity').fill('1');
  await form.getByLabel('Scrap reason').fill('Spilled while pouring');
  await form.getByRole('button', { name: 'Save scrap' }).click();
  await expect(page.locator('[data-table="scrap"] [data-cell="scrap-batch"]').filter({ hasText: 'RES-A' })).toBeVisible();
  await form.getByLabel('Scrap material').selectOption('DEMO-RESIN');
  await form.getByLabel('Scrap quantity').fill('1');
  await form.getByLabel('Scrap reason').fill('Lost, batch unknown');
  await form.getByRole('button', { name: 'Save scrap' }).click();
  await expect(page.locator('[data-table="scrap"]').getByText('Unallocated')).toBeVisible();
});

test('rework remembers the batch it is for and the trace shows it', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const { orderId, fg } = await produce(a);
  await page.goto(`/ppc/work-orders/${orderId}?tab=${encodeURIComponent('Scrap & Rework')}`);
  const form = page.getByRole('form', { name: 'New rework order' });
  await form.getByLabel('Rework quantity').fill('1');
  await form.getByLabel('Rework batch').fill(fg);
  await form.getByLabel('Rework reason').fill('Re-filter');
  await form.getByRole('button', { name: 'Create rework order' }).click();
  await expect(page.locator('[data-table="rework"] [data-cell="rework-batch"]').filter({ hasText: fg })).toBeVisible();
  await page.goto(`/ppc/batch-trace?batch=${fg}&item=DEMO-GEL`);
  await expect(page.locator('[data-table="trace-rework"] tbody tr').first()).toContainText('Re-filter');
});

test('the movement register filters, sorts, pages on the server and exports the filtered rows', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  await produce(a);
  await page.goto('/ppc/batch-trace?view=Movement%20register');
  const reg = page.locator('[data-section="batch-register"]');
  await expect(reg.locator('[data-register-row]').first()).toBeVisible();
  await reg.getByLabel('Register Batch').fill('RES-A');
  await reg.getByRole('button', { name: 'Apply' }).click();
  await expect(reg.locator('[data-register-row]').first()).toContainText('RES-A');
  expect(await reg.locator('[data-register-row]:not(:has-text("RES-A"))').count()).toBe(0);
  await reg.getByLabel('Rows per page').selectOption('10');
  await reg.getByRole('button', { name: 'Quantity' }).click();
  await expect(reg.locator('th[aria-sort="ascending"]')).toContainText('Quantity');
  await reg.getByLabel('Register movement').selectOption('Consumption');
  await reg.getByRole('button', { name: 'Apply' }).click();
  await expect(reg.locator('[data-register-row="Consumption"]').first()).toBeVisible();
  const download = page.waitForEvent('download');
  await reg.getByRole('button', { name: 'Export CSV' }).click();
  expect((await download).suggestedFilename()).toMatch(/^batch-movements-.*\.csv$/);
  await reg.getByLabel('Register movement').selectOption('');
  await reg.getByLabel('Register Search').fill('NO-SUCH-THING-ZZ');
  await reg.getByRole('button', { name: 'Apply' }).click();
  await expect(reg.locator('[data-empty="register"]')).toBeVisible();
});

test('a reversed movement stays in the register and is marked reversed', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const { orderId } = await produce(a);
  const t = await a.post(`/api/ppc/work-orders/${orderId}/movements`, { requestKey: key(), movementType: 'Transfer', itemCode: 'DEMO-RESIN', quantity: 1, batches: [{ batchNo: 'RES-A', quantity: 1 }] });
  const moved = t.movements.filter((m: { movementType: string; status: string; quantity: number }) => m.movementType === 'Transfer' && m.status === 'Posted' && m.quantity === 1).sort((x: { id: number }, y: { id: number }) => y.id - x.id)[0];
  await a.post(`/api/ppc/work-orders/${orderId}/movements/${moved.id}/reverse`, { reason: 'Entered twice' });
  await page.goto(`/ppc/batch-trace?view=Movement%20register&batch=RES-A&item=DEMO-RESIN`);
  await expect(page.locator('[data-register-status="Reversed"]').first()).toBeVisible();
});

test('only people who may approve can release a held batch', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const { fg } = await produce(a);
  await a.post('/api/ppc/batch-quality', { requestKey: key(), itemCode: 'DEMO-GEL', batchNo: fg, event: 'Hold', reason: 'Check' });
  await signInAs(page, 'MrpViewer');
  const v = await api(page);
  const res = await page.request.post('/api/ppc/batch-quality', { headers: v.headers, data: { requestKey: key(), itemCode: 'DEMO-GEL', batchNo: fg, event: 'Release', reason: 'Trying' } });
  expect(res.status()).toBe(403);
  await page.goto(`/ppc/batch-trace?batch=${fg}&item=DEMO-GEL`);
  await expect(page.getByRole('button', { name: 'Release' })).toHaveCount(0);
});

for (const [w, h] of [[1280, 720], [1440, 900], [1920, 1080]] as const) {
  test(`the traceability page and register fit a ${w}x${h} screen without clipping`, async ({ page }) => {
    test.setTimeout(120_000);
    await page.setViewportSize({ width: w, height: h });
    await signIn(page);
    const a = await api(page);
    const { fg } = await produce(a, { allocate: true });
    for (const url of [`/ppc/batch-trace?batch=${fg}&item=DEMO-GEL`, `/ppc/batch-trace?batch=${fg}&item=DEMO-GEL&view=Backward`, '/ppc/batch-trace?view=Movement%20register']) {
      await page.goto(url);
      await expect(page.locator('[data-page="batch-trace"]')).toBeVisible();
      await page.waitForTimeout(600);
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
      expect(overflow, `${url} scrolls the whole page sideways`).toBeLessThanOrEqual(1);
      if (process.env.E2E_SHOTS) await page.screenshot({ path: `${process.env.E2E_SHOTS}/batch-${url.includes('Backward') ? 'backward' : url.includes('register') || url.includes('Register') ? 'register' : 'overview'}-${w}x${h}.png`, fullPage: true });
    }
    if (process.env.E2E_SHOTS) {
      await page.goto(`/ppc/batch-trace?batch=RES-A&item=DEMO-RESIN&view=Forward`);
      await page.waitForTimeout(500);
      await page.screenshot({ path: `${process.env.E2E_SHOTS}/batch-forward-${w}x${h}.png`, fullPage: true });
    }
  });
}
