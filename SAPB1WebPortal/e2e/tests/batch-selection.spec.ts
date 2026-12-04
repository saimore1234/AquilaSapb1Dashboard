import { expect, test } from '@playwright/test';
import { api, makeOperation, retireBoms, signIn, unique } from './helpers';

// Batch selection, end to end on made-up data (nothing is sent to SAP). DEMO-RESIN is batch managed in the demo SAP tables with three batches in W1:
// RES-A (expires in 40 days), RES-B (in 120 days) and RES-OLD (expired). A job card based work order for DEMO-AMBER transfers the resin to its card
// from two batches, consumes and returns it by batch, and the batches survive a refresh and show up in the traceability report.
test('a job card transfers, consumes and returns a batch-managed material by batch, with traceability', async ({ page }) => {
  test.setTimeout(150_000);
  await signIn(page);
  const a = await api(page);
  const sfx = unique();

  // the store list: earliest expiry first, the expired batch listed but not selectable, the free-text batch of the screenshot impossible
  const store = await a.get('/api/ppc/batches?itemCode=DEMO-RESIN&warehouse=W1');
  expect(store.batchManaged).toBe(true);
  const names = store.batches.map((b: { batchNo: string }) => b.batchNo);
  expect(names.indexOf('RES-A')).toBeLessThan(names.indexOf('RES-B'));
  expect(store.batches.find((b: { batchNo: string }) => b.batchNo === 'RES-OLD').selectable).toBe(false);

  // a one-step product made from 1 kg of resin per kg
  await retireBoms(a, 'DEMO-AMBER');
  const op = await makeOperation(a, `B${sfx}`, `Blend ${sfx}`, 5, 1);
  const bom = await a.post('/api/ppc/bom', {
    itemCode: 'DEMO-AMBER', quantity: 1, multiLevel: false, version: 0,
    lines: [{ itemCode: 'DEMO-RESIN', quantity: 1, scrapPercent: 0, rate: 3 }],
    operations: [{ sequence: 10, operationId: op.op.id, workstationId: op.station.id, setupMinutes: 5, runMinutes: 1, batchSize: 1, hourRate: 30, mandatory: true, qualityCheck: false }]
  });
  await a.put(`/api/ppc/bom/portal/${bom.id}/status`, { to: 'Active', version: bom.version });
  const draft = await a.post('/api/ppc/work-orders', { itemCode: 'DEMO-AMBER', quantity: 6, executionMode: 'JobCard', warehouse: 'W1', sourceWarehouse: 'W1', wipWarehouse: 'W2', scrapWarehouse: 'W2', version: 0 });
  const set = await a.put(`/api/ppc/work-orders/${draft.id}/manufacturing-settings`, { transferAgainst: 'JobCard', skipTransfer: false, backflush: 'Manual', fgPerOperation: false, outputItems: null, version: draft.version });
  const order = await a.put(`/api/ppc/work-orders/${draft.id}/status`, { to: 'Released', version: set.version, generateCards: false });
  const made = await a.post(`/api/ppc/work-orders/${order.id}/job-cards/generate`, { version: order.version });
  const card = made.jobCards[0];
  const assigned = await a.put(`/api/ppc/job-cards/${card.id}`, { workOrderId: order.id, operationRowId: card.operationRowId, quantity: card.quantity, workstationId: null, operatorName: 'ravi', supervisorName: null, version: card.version });
  await a.put(`/api/ppc/job-cards/${card.id}/status`, { to: 'Released', version: assigned.version });

  // the server refuses what the list would never offer: an expired batch, a batch typed as free text, more than a batch holds
  for (const [batches, text] of [[[{ batchNo: 'RES-OLD', quantity: 6 }], 'expired'], [[{ batchNo: 'DEMO-RESIN', quantity: 6 }], 'DEMO-RESIN'], [[{ batchNo: 'RES-A', quantity: 2 }], '6']] as const) {
    const r = await page.request.post(`/api/ppc/job-cards/${card.id}/transfers`, { headers: a.headers, data: { requestKey: `${unique()}X`, lines: [{ itemCode: 'DEMO-RESIN', quantity: 6, batches }] } });
    expect(r.ok(), await r.text()).toBe(false);
    expect(await r.text()).toContain(text);
  }

  // transfer 6 to the card from two batches, chosen in the batch list
  await page.goto(`/ppc/job-cards/${card.id}?tab=${encodeURIComponent('Material Requirements')}`);
  await page.getByRole('button', { name: 'Transfer without request' }).click();
  const transfer = page.locator('[data-dialog="card-transfer"]');
  const cell = transfer.locator('[data-batch-cell="DEMO-RESIN"]');
  await expect(cell.locator('[data-batch-summary]')).toContainText('RES-A 6');       // earliest expiry proposed
  await cell.getByRole('button', { name: 'Batches for DEMO-RESIN' }).click();
  const list = page.locator('[data-dialog="batch-selection"]');
  await expect(list.getByText('Select batches for DEMO-RESIN')).toBeVisible();
  await expect(list.locator('[data-batch-row="RES-OLD"]')).toHaveAttribute('data-selectable', 'no');
  await expect(list.locator('[data-batch-row="RES-OLD"]')).toContainText('Expired');
  await list.getByLabel('Quantity from batch RES-A').fill('4');
  await expect(list.locator('[data-batch-remaining]')).toHaveText('2');
  await expect(list.getByText('Confirming moves only 4')).toBeVisible();              // a transfer may move less: confirming now would lower the line to 4
  await list.getByLabel('Select batch RES-B').check();
  await expect(list.locator('[data-batch-total]')).toHaveText('6');
  await expect(list.locator('[data-batch-remaining]')).toHaveText('0');
  await list.getByLabel('Quantity from batch RES-B').fill('9');
  await expect(list.locator('[data-batch-remaining]')).toHaveText('7');
  await expect(list.getByRole('button', { name: 'Confirm batches' })).toBeDisabled();
  await list.getByLabel('Quantity from batch RES-B').fill('2');
  await list.getByRole('button', { name: 'Confirm batches' }).click();
  await expect(list).toHaveCount(0);
  await expect(transfer).toBeVisible();                                                // the transfer dialog stays open under the list
  await expect(cell.getByRole('button', { name: 'Batches for DEMO-RESIN' })).toHaveText('2 batches');
  await transfer.getByRole('button', { name: 'Transfer', exact: true }).click();
  await expect(transfer).toHaveCount(0);

  // the card is ready: start it, consume 5 (earliest-expiring batch in WIP first), return 1 with a reason
  await page.goto(`/ppc/job-cards/${card.id}?tab=${encodeURIComponent('Material Balance')}`);
  await expect(page.locator('[data-card-ready="yes"]')).toBeVisible();
  await page.getByRole('button', { name: 'Start' }).click();
  await expect(page.getByText('In progress').first()).toBeVisible();
  await page.getByRole('tab', { name: 'Material Balance' }).click();
  await page.getByRole('button', { name: 'Material Consumption' }).click();
  await page.getByLabel('Consume quantity for DEMO-RESIN').fill('5');
  const consumeCell = page.locator('[data-table="card-material-balance"] [data-batch-cell="DEMO-RESIN"]');
  await expect(consumeCell.locator('[data-batch-summary]')).toContainText('RES-A 4');
  await expect(consumeCell.locator('[data-batch-summary]')).toContainText('RES-B 1');
  await page.getByRole('button', { name: 'Consume 1 item' }).click();
  await expect(page.locator('[data-table="card-movements"] [data-movement="Consumption"]').first()).toBeVisible();

  await page.getByRole('button', { name: 'Return material' }).click();
  await page.getByLabel('Return quantity for DEMO-RESIN').fill('1');
  const returnCell = page.locator('[data-table="card-material-balance"] [data-batch-cell="DEMO-RESIN"]');
  await expect(returnCell.locator('[data-batch-summary]')).toContainText('RES-B 1');   // only RES-B is still held unissued
  await page.getByLabel('Return reason').fill('Spare resin');
  await page.getByRole('button', { name: 'Return 1 item' }).click();
  await expect(page.locator('[data-table="card-movements"] [data-movement="Return"]')).toBeVisible();

  // refresh: every movement keeps its batch, from the database
  await page.reload();
  const moves = page.locator('[data-table="card-movements"]');
  await expect(moves.locator('[data-movement="Return"]')).toBeVisible();
  const rows = async (type: string) => (await moves.locator(`[data-movement="${type}"] [data-cell="batch"]`).allTextContents()).sort();
  expect(await rows('Transfer')).toEqual(['RES-A', 'RES-B']);
  expect(await rows('Consumption')).toEqual(['RES-A', 'RES-B']);
  expect(await rows('Return')).toEqual(['RES-B']);
  const view = await a.get(`/api/ppc/job-cards/${card.id}/material-balance`);
  const resin = view.lines.find((l: { itemCode: string }) => l.itemCode === 'DEMO-RESIN');
  expect([resin.transferred, resin.consumed, resin.returned]).toEqual([6, 5, 1]);

  // traceability: from the card's movement to the batch report, with this work order and card on it
  await moves.locator('[data-movement="Return"] [data-cell="batch"] a').click();
  await expect(page).toHaveURL(/\/ppc\/batch-trace\?batch=RES-B&item=DEMO-RESIN/);
  const trace = page.locator('[data-trace-item="DEMO-RESIN"]');
  await expect(trace.locator('[data-table="trace-movements"]')).toContainText(order.number);
  await expect(trace.locator('[data-table="trace-movements"] [data-trace-movement="Return"]').first()).toBeVisible();
  await expect(trace.locator('[data-total="stock"]')).toHaveText('250');                 // SAP's figure, untouched: nothing was posted
});
