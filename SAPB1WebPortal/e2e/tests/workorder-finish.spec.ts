import { expect, test, type Page } from '@playwright/test';
import { api, makeOperation, retireBoms, signIn, signInAs, unique } from './helpers';

const SHOTS = process.env.E2E_SHOTS;
const shot = async (page: Page, name: string) => { if (SHOTS) await page.screenshot({ path: `${SHOTS}/${name}.png`, fullPage: true }); };

// Transfer against job cards, ERPNext style: the work order page carries Material Consumption and Finish. Material transferred to each of three
// job cards is consumed from one list on the work order, straight from WIP (no issue step), each quantity stored on its own card and batch.
// Finish lists what is still open, with links, and completes the work order only when nothing is. Made-up data; nothing is sent to SAP.
test('the work order consumes job card material from one list and finishes only when every step is done', async ({ page }) => {
  test.setTimeout(180_000);
  await signIn(page);
  const a = await api(page);
  const sfx = unique();
  await retireBoms(a, 'TRADE');
  const cut = await makeOperation(a, `FC${sfx}`, `Cutting ${sfx}`, 5, 1);
  const weld = await makeOperation(a, `FW${sfx}`, `Welding ${sfx}`, 5, 1);
  const paint = await makeOperation(a, `FP${sfx}`, `Painting ${sfx}`, 5, 1);
  const op = (sequence: number, o: typeof cut) => ({ sequence, operationId: o.op.id, workstationId: o.station.id, setupMinutes: 5, runMinutes: 1, batchSize: 1, hourRate: 30, mandatory: true, qualityCheck: false });
  const draftBom = await a.post('/api/ppc/bom', {
    itemCode: 'TRADE', quantity: 1, multiLevel: false, version: 0,
    lines: [
      { itemCode: 'DEMO-RESIN', quantity: 1, scrapPercent: 0, rate: 3, operationSeq: 10 },   // batch managed
      { itemCode: 'RM2', quantity: 1, scrapPercent: 0, rate: 1, operationSeq: 20 },
      { itemCode: 'RM1', quantity: 1, scrapPercent: 0, rate: 2, operationSeq: 30 }
    ],
    operations: [op(10, cut), op(20, weld), op(30, paint)]
  });
  await a.put(`/api/ppc/bom/portal/${draftBom.id}/status`, { to: 'Active', version: draftBom.version });
  const draft = await a.post('/api/ppc/work-orders', { itemCode: 'TRADE', quantity: 2, executionMode: 'JobCard', warehouse: 'W1', sourceWarehouse: 'W1', wipWarehouse: 'W2', scrapWarehouse: 'W2', bomSource: 'Portal', bomRef: draftBom.code, version: 0 });
  const set = await a.put(`/api/ppc/work-orders/${draft.id}/manufacturing-settings`, { transferAgainst: 'JobCard', skipTransfer: false, backflush: 'Manual', fgPerOperation: false, outputItems: null, version: draft.version });
  const order = await a.put(`/api/ppc/work-orders/${draft.id}/status`, { to: 'Released', version: set.version });
  const cards = [...order.jobCards].sort((x: { sequence: number }, y: { sequence: number }) => x.sequence - y.sequence);
  expect(cards).toHaveLength(3);
  for (const c of cards) {
    const assigned = await a.put(`/api/ppc/job-cards/${c.id}`, { workOrderId: order.id, operationRowId: c.operationRowId, quantity: c.quantity, workstationId: null, operatorName: 'ravi', supervisorName: null, version: c.version });
    await a.put(`/api/ppc/job-cards/${c.id}/status`, { to: 'Released', version: assigned.version });
  }
  const [cutCard, weldCard, paintCard] = cards as { id: number }[];
  const jc = (id: number) => `JC-${String(id).padStart(6, '0')}`;

  // 1. material is transferred against each job card (the resin from two batches)
  await a.post(`/api/ppc/job-cards/${cutCard.id}/transfers`, { requestKey: `${unique()}T1`, lines: [{ itemCode: 'DEMO-RESIN', quantity: 2, batches: [{ batchNo: 'RES-A', quantity: 1 }, { batchNo: 'RES-B', quantity: 1 }] }] });
  await a.post(`/api/ppc/job-cards/${weldCard.id}/transfers`, { requestKey: `${unique()}T2`, lines: [{ itemCode: 'RM2', quantity: 2 }] });
  await a.post(`/api/ppc/job-cards/${paintCard.id}/transfers`, { requestKey: `${unique()}T3`, lines: [{ itemCode: 'RM1', quantity: 2 }] });

  // 2 and 8. the work order page shows Material Consumption and Finish in its action bar (Finish replaces the plain Complete)
  await page.goto(`/ppc/work-orders/${order.id}`);
  await expect(page.locator('[data-action="material-consumption"]')).toBeVisible();
  await expect(page.locator('[data-action="finish"]')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Complete', exact: true })).toHaveCount(0);
  await shot(page, 'mc-01-work-order-actions');

  // 9. Finish now: blocked, with the open job cards listed and linked; nothing is closed
  await page.locator('[data-action="finish"]').click();
  const finish = page.getByRole('dialog', { name: 'Finish work order' });
  await expect(finish.locator('[data-finish="blocked"]')).toBeVisible();
  await expect(finish.locator('[data-section="finish-blocking"]')).toContainText(`${jc(cutCard.id)}`);
  await expect(finish.locator('[data-section="finish-blocking"]').getByRole('link', { name: jc(weldCard.id) })).toHaveAttribute('href', `/ppc/job-cards/${weldCard.id}`);
  await expect(finish.locator('[data-action="confirm-finish"]')).toBeDisabled();
  await shot(page, 'mc-02-finish-blocked');
  await finish.getByRole('button', { name: 'Close', exact: true }).click();
  expect((await a.get(`/api/ppc/work-orders/${order.id}`)).status).toBe('Released');

  // 3. Material Consumption: one list of every card's material, the resin per batch, available in WIP straight after the transfer
  await a.put(`/api/ppc/job-cards/${cutCard.id}/status`, { to: 'InProgress', version: (await a.get(`/api/ppc/job-cards/${cutCard.id}`)).version });
  await page.reload();
  await page.locator('[data-action="material-consumption"]').click();
  const dialog = page.getByRole('dialog', { name: 'Material Consumption' });
  const table = dialog.locator('[data-table="wo-card-consumption"]');
  await expect(table.locator(`tr[data-row="${jc(cutCard.id)}:DEMO-RESIN:RES-A"] [data-cell="available"]`)).toHaveText('1');
  await expect(table.locator(`tr[data-row="${jc(cutCard.id)}:DEMO-RESIN:RES-B"] [data-cell="available"]`)).toHaveText('1');
  await expect(table.locator(`tr[data-row="${jc(weldCard.id)}:RM2"] [data-cell="available"]`)).toHaveText('2');
  await expect(table.locator(`tr[data-row="${jc(paintCard.id)}:RM1"] [data-cell="available"]`)).toHaveText('2');
  // the welding card has not started: its line cannot be consumed yet
  await expect(table.locator(`tr[data-row="${jc(weldCard.id)}:RM2"] input`)).toHaveCount(0);

  // 4-6. consume 1 of RES-A only (partial): it is stored on the cutting card and batch RES-A
  await dialog.getByLabel(`Consume ${jc(cutCard.id)} DEMO-RESIN RES-A`).fill('2');
  await expect(dialog.locator('[data-section="consumption-over"]')).toContainText('at most 1');
  await dialog.getByLabel(`Consume ${jc(cutCard.id)} DEMO-RESIN RES-A`).fill('1');
  await shot(page, 'mc-03-consumption-dialog');
  await dialog.getByRole('button', { name: /Record consumption/ }).click();
  await expect(table.locator(`tr[data-row="${jc(cutCard.id)}:DEMO-RESIN:RES-A"] [data-cell="consumed"]`)).toHaveText('1');
  await expect(table.locator(`tr[data-row="${jc(cutCard.id)}:DEMO-RESIN:RES-A"] [data-cell="available"]`)).toHaveText('0');
  await expect(table.locator(`tr[data-row="${jc(cutCard.id)}:DEMO-RESIN:RES-B"] [data-cell="available"]`)).toHaveText('1');
  const consumed = (await a.get(`/api/ppc/work-orders/${order.id}/materials`)).movements.filter((m: { movementType: string; status: string }) => m.movementType === 'Consumption' && m.status === 'Posted');
  expect(consumed.map((m: { jobCardId: number; batchNo: string; quantity: number }) => [m.jobCardId, m.batchNo, m.quantity])).toEqual([[cutCard.id, 'RES-A', 1]]);

  // 7. the same submission sent twice is stored once; more than is in WIP is refused by the server
  const body = { requestKey: `${unique()}D`, lines: [{ jobCardId: cutCard.id, itemCode: 'DEMO-RESIN', batchNo: 'RES-B', quantity: 1 }], reason: null };
  await a.post(`/api/ppc/work-orders/${order.id}/card-consumption`, body);
  await a.post(`/api/ppc/work-orders/${order.id}/card-consumption`, body);
  const over = await page.request.post(`/api/ppc/work-orders/${order.id}/card-consumption`, { headers: a.headers, data: { ...body, requestKey: `${unique()}O` } });
  expect(over.status()).toBe(409);
  const resin = (await a.get(`/api/ppc/work-orders/${order.id}/card-consumption`)).lines.find((l: { itemCode: string }) => l.itemCode === 'DEMO-RESIN');
  expect([resin.consumed, resin.available]).toEqual([2, 0]);
  await dialog.getByRole('button', { name: 'Close', exact: true }).click();

  // the operations run in sequence; each card's consumption is entered on the work order
  const run = async (card: { id: number }, item: string) => {
    const fresh = await a.get(`/api/ppc/job-cards/${card.id}`);
    if (fresh.status !== 'InProgress') await a.put(`/api/ppc/job-cards/${card.id}/status`, { to: 'InProgress', version: fresh.version });
    if (item) await a.post(`/api/ppc/work-orders/${order.id}/card-consumption`, { requestKey: `${unique()}C`, lines: [{ jobCardId: card.id, itemCode: item, batchNo: null, quantity: 2 }], reason: null });
    await a.post(`/api/ppc/job-cards/${card.id}/reports`, { requestKey: `${unique()}R`, goodQty: 2, rejectedQty: 0, productionDate: new Date().toISOString().slice(0, 10), operatorName: 'ravi' });
    await a.put(`/api/ppc/job-cards/${card.id}/status`, { to: 'Completed', version: (await a.get(`/api/ppc/job-cards/${card.id}`)).version });
  };
  await run(cutCard, '');
  await run(weldCard, 'RM2');
  await run(paintCard, 'RM1');

  // 11. every step is done: Finish completes the work order
  await page.reload();
  await page.locator('[data-action="finish"]').click();
  await expect(finish.locator('[data-finish="ready"]')).toBeVisible();
  await shot(page, 'mc-04-finish-ready');
  await finish.locator('[data-action="confirm-finish"]').click();
  await expect(page.getByRole('dialog', { name: 'Finish work order' })).toHaveCount(0);
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${order.id}`)).status).toBe('Completed');
  await expect(page.locator('[data-action="finish"]')).toHaveCount(0);
  await shot(page, 'mc-05-work-order-finished');
});

/** A released TRADE work order of 2 with three released job cards and material transferred to each (resin from RES-A and RES-B); made through the API. */
async function threeCardOrder(a: Awaited<ReturnType<typeof api>>) {
  const sfx = unique();
  await retireBoms(a, 'TRADE');
  const ops = [await makeOperation(a, `GC${sfx}`, `Cutting ${sfx}`, 5, 1), await makeOperation(a, `GW${sfx}`, `Welding ${sfx}`, 5, 1), await makeOperation(a, `GP${sfx}`, `Painting ${sfx}`, 5, 1)];
  const draftBom = await a.post('/api/ppc/bom', {
    itemCode: 'TRADE', quantity: 1, multiLevel: false, version: 0,
    lines: [{ itemCode: 'DEMO-RESIN', quantity: 1, scrapPercent: 0, rate: 3, operationSeq: 10 }, { itemCode: 'RM2', quantity: 1, scrapPercent: 0, rate: 1, operationSeq: 20 }, { itemCode: 'RM1', quantity: 1, scrapPercent: 0, rate: 2, operationSeq: 30 }],
    operations: ops.map((o, i) => ({ sequence: (i + 1) * 10, operationId: o.op.id, workstationId: o.station.id, setupMinutes: 5, runMinutes: 1, batchSize: 1, hourRate: 30, mandatory: true, qualityCheck: false }))
  });
  await a.put(`/api/ppc/bom/portal/${draftBom.id}/status`, { to: 'Active', version: draftBom.version });
  const draft = await a.post('/api/ppc/work-orders', { itemCode: 'TRADE', quantity: 2, executionMode: 'JobCard', warehouse: 'W1', sourceWarehouse: 'W1', wipWarehouse: 'W2', scrapWarehouse: 'W2', bomSource: 'Portal', bomRef: draftBom.code, version: 0 });
  const set = await a.put(`/api/ppc/work-orders/${draft.id}/manufacturing-settings`, { transferAgainst: 'JobCard', skipTransfer: false, backflush: 'Manual', fgPerOperation: false, outputItems: null, version: draft.version });
  const order = await a.put(`/api/ppc/work-orders/${draft.id}/status`, { to: 'Released', version: set.version });
  const cards = [...order.jobCards].sort((x: { sequence: number }, y: { sequence: number }) => x.sequence - y.sequence) as { id: number; operationRowId: number; quantity: number; version: number }[];
  for (const c of cards) {
    const assigned = await a.put(`/api/ppc/job-cards/${c.id}`, { workOrderId: order.id, operationRowId: c.operationRowId, quantity: c.quantity, workstationId: null, operatorName: 'ravi', supervisorName: null, version: c.version });
    await a.put(`/api/ppc/job-cards/${c.id}/status`, { to: 'Released', version: assigned.version });
  }
  await a.post(`/api/ppc/job-cards/${cards[0].id}/transfers`, { requestKey: `${unique()}T1`, lines: [{ itemCode: 'DEMO-RESIN', quantity: 2, batches: [{ batchNo: 'RES-A', quantity: 1 }, { batchNo: 'RES-B', quantity: 1 }] }] });
  await a.post(`/api/ppc/job-cards/${cards[1].id}/transfers`, { requestKey: `${unique()}T2`, lines: [{ itemCode: 'RM2', quantity: 2 }] });
  await a.post(`/api/ppc/job-cards/${cards[2].id}/transfers`, { requestKey: `${unique()}T3`, lines: [{ itemCode: 'RM1', quantity: 2 }] });
  return { order, cards };
}

// Store managers return unused job card material from the work order's Material Consumption, and nothing else; the company setting
// "Require finished goods receipt before work order finish" makes Finish wait for the receipt, with the exact quantity and a link.
test('a store manager returns unused job card material; Finish waits for the finished goods receipt when the setting is on', async ({ page }) => {
  test.setTimeout(180_000);
  await signIn(page);
  let a = await api(page);
  const { order, cards } = await threeCardOrder(a);
  const jc = (id: number) => `JC-${String(id).padStart(6, '0')}`;
  // every card runs; cutting uses only RES-A, so RES-B is left unused in WIP; painting reports 1 + 1
  for (const [i, c] of cards.entries()) {
    await a.put(`/api/ppc/job-cards/${c.id}/status`, { to: 'InProgress', version: (await a.get(`/api/ppc/job-cards/${c.id}`)).version });
    const line = [{ jobCardId: c.id, itemCode: 'DEMO-RESIN', batchNo: 'RES-A', quantity: 1 }, { jobCardId: c.id, itemCode: 'RM2', batchNo: null, quantity: 2 }, { jobCardId: c.id, itemCode: 'RM1', batchNo: null, quantity: 2 }][i];
    await a.post(`/api/ppc/work-orders/${order.id}/card-consumption`, { requestKey: `${unique()}C`, lines: [line], reason: null });
    for (const good of i === 2 ? [1, 1] : [2])
      await a.post(`/api/ppc/job-cards/${c.id}/reports`, { requestKey: `${unique()}R`, goodQty: good, rejectedQty: 0, productionDate: new Date().toISOString().slice(0, 10), operatorName: 'ravi' });
    await a.put(`/api/ppc/job-cards/${c.id}/status`, { to: 'Completed', version: (await a.get(`/api/ppc/job-cards/${c.id}`)).version });
  }

  // ---- the store manager: Material Consumption with only the return side; no Finish, no status actions
  await signInAs(page, 'StoreManager');
  a = await api(page);
  await page.goto(`/ppc/work-orders/${order.id}`);
  await expect(page.locator('[data-action="material-consumption"]')).toBeVisible();
  await expect(page.locator('[data-action="finish"]')).toHaveCount(0);
  await page.locator('[data-action="material-consumption"]').click();
  const dialog = page.getByRole('dialog', { name: 'Material Consumption' });
  await expect(dialog.getByRole('tab', { name: 'Actual consumption' })).toHaveCount(0);
  await expect(dialog.getByRole('tab', { name: 'Return unused', selected: true })).toBeVisible();
  const row = dialog.locator(`tr[data-row="${jc(cards[0].id)}:DEMO-RESIN:RES-B"]`);
  await expect(row.locator('[data-cell="available"]')).toHaveText('1');
  await expect(dialog.locator(`tr[data-row="${jc(cards[0].id)}:DEMO-RESIN:RES-A"] input`)).toHaveCount(0);   // all of RES-A was used
  await dialog.getByLabel(`Return ${jc(cards[0].id)} DEMO-RESIN RES-B`).fill('2');
  await expect(dialog.locator('[data-section="consumption-over"]')).toContainText('at most 1');
  await dialog.getByLabel(`Return ${jc(cards[0].id)} DEMO-RESIN RES-B`).fill('1');
  await expect(dialog.getByRole('button', { name: /^Return/ })).toBeDisabled();   // a reason is required
  await dialog.getByLabel('Return reason').fill('Left over after cutting');
  await dialog.getByRole('button', { name: /^Return \(1 line\)/ }).click();
  const history = dialog.locator(`[data-table="card-returns"] tr[data-return="${jc(cards[0].id)}:DEMO-RESIN:RES-B"]`);
  await expect(history.locator('[data-cell="quantity"]')).toHaveText('1');
  await expect(history.locator('[data-cell="from"]')).toHaveText('W2');
  await expect(history.locator('[data-cell="to"]')).toHaveText('W1');
  await expect(row.locator('[data-cell="returned"]')).toHaveText('1');
  await shot(page, 'mc-06-store-manager-return');
  // the server refuses the store manager's work order actions whatever the page shows
  for (const call of [
    page.request.post(`/api/ppc/work-orders/${order.id}/finish`, { headers: a.headers, data: { version: order.version, reason: null } }),
    page.request.put(`/api/ppc/work-orders/${order.id}/status`, { headers: a.headers, data: { to: 'Completed', version: order.version, reason: 'x' } }),
    page.request.post(`/api/ppc/work-orders/${order.id}/card-consumption`, { headers: a.headers, data: { requestKey: `${unique()}S`, lines: [{ jobCardId: cards[1].id, itemCode: 'RM2', batchNo: null, quantity: 1 }], reason: null } })
  ]) expect((await call).status()).toBe(403);

  // ---- the administrator switches the setting on in Manufacturing Settings
  await signIn(page);
  a = await api(page);
  try {
    await page.goto('/ppc/manufacturing-settings');
    const box = page.getByLabel('Require finished goods receipt before work order finish');
    await expect(box).not.toBeChecked();
    await box.click();   // saved at once; the box shows the stored value
    await expect(box).toBeChecked();
    await page.reload();
    await expect(box).toBeChecked();
    await shot(page, 'mc-07-manufacturing-settings');

    // Finish now lists the 2 units still to receive, with the receipt link, and refuses
    await page.goto(`/ppc/work-orders/${order.id}`);
    await page.locator('[data-action="finish"]').click();
    const finish = page.getByRole('dialog', { name: 'Finish work order' });
    const blocking = finish.locator('[data-section="finish-blocking"]');
    await expect(blocking.locator('[data-kind="FinishedGoods"]')).toContainText('2 good units are not yet received into W1');
    await expect(blocking.getByRole('link', { name: 'Receive finished goods' })).toHaveAttribute('href', `/ppc/finished-goods?workOrder=${order.id}`);
    await expect(finish.locator('[data-action="confirm-finish"]')).toBeDisabled();
    await shot(page, 'mc-08-finish-waits-for-receipt');

    // the link leaves the dialog for the Finished Goods Receipt screen with this work order already chosen (nothing is submitted)
    await blocking.getByRole('link', { name: 'Receive finished goods' }).click();
    await expect(page).toHaveURL(`/ppc/finished-goods?workOrder=${order.id}`);
    await expect(page.getByRole('heading', { name: 'Finished Goods Receipt' })).toBeVisible();
    await expect(page.getByLabel('Work order')).toHaveValue(String(order.id));
    await expect(page.locator('[data-section="to-receive"]')).toContainText('Ready to receive into W1');
    await shot(page, 'mc-08b-receive-finished-goods-opened');
    await page.goto(`/ppc/work-orders/${order.id}`);

    // one painting report received: exactly 1 left; both received: Finish completes it
    const reports = (await a.get(`/api/ppc/work-orders/${order.id}`)).reports.filter((r: { jobCardId: number | null }) => r.jobCardId === cards[2].id);
    expect(reports).toHaveLength(2);
    await a.post(`/api/ppc/work-orders/${order.id}/receipts`, { requestKey: `${unique()}F1`, reportId: reports[0].id, reworkId: null, warehouse: null, batchNo: null });
    expect((await a.get(`/api/ppc/work-orders/${order.id}/finish-check`)).pendingReceiptQty).toBe(1);
    await a.post(`/api/ppc/work-orders/${order.id}/receipts`, { requestKey: `${unique()}F2`, reportId: reports[1].id, reworkId: null, warehouse: null, batchNo: null });
    await page.reload();
    await page.locator('[data-action="finish"]').click();
    await expect(finish.locator('[data-finish="ready"]')).toBeVisible();
    await finish.locator('[data-action="confirm-finish"]').click();
    await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${order.id}`)).status).toBe('Completed');
  } finally {
    // the made-up company is shared by every test: back to the default
    const now = await a.get('/api/ppc/manufacturing-settings');
    if (now.requireFgReceiptBeforeFinish) await a.put('/api/ppc/manufacturing-settings', { requireFgReceiptBeforeFinish: false, version: now.version });
  }
});
