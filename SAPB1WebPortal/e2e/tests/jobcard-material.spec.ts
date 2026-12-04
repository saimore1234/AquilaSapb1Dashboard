import { expect, test } from '@playwright/test';
import { api, signIn, tradeBom, unique, workOrder } from './helpers';

const MESSAGE = 'Material transfer is configured against Job Cards for this Work Order. Please open the relevant Job Card to perform material transfer.';

// Transfer against job cards: the work order level is closed for every material action (page and server), and the job card transfers, consumes and
// returns its own material; the quantities and document references survive a refresh. Made-up data; nothing is sent to SAP.
test('a job card based work order moves material only through its job cards', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());
  // TRADE: RM2 (no operation, so step 10) and RM1 (step 20); 2 units
  const draft = await workOrder(a, { mode: 'JobCard', quantity: 2, release: false });
  const set = await a.put(`/api/ppc/work-orders/${draft.id}/manufacturing-settings`, { transferAgainst: 'JobCard', skipTransfer: false, backflush: 'Manual', fgPerOperation: false, outputItems: null, version: draft.version });
  const order = await a.put(`/api/ppc/work-orders/${draft.id}/status`, { to: 'Released', version: set.version, generateCards: false });
  const made = await a.post(`/api/ppc/work-orders/${order.id}/job-cards/generate`, { version: order.version });
  const first = made.jobCards.sort((x: { sequence: number }, y: { sequence: number }) => x.sequence - y.sequence)[0];
  const assigned = await a.put(`/api/ppc/job-cards/${first.id}`, { workOrderId: order.id, operationRowId: first.operationRowId, quantity: first.quantity, workstationId: null, operatorName: 'ravi', supervisorName: null, version: first.version });
  await a.put(`/api/ppc/job-cards/${first.id}/status`, { to: 'Released', version: assigned.version });

  // the work order transfer page shows the message and the way to the job cards, never the transfer form
  await page.goto(`/ppc/work-orders/${order.id}/transfer`);
  await expect(page.locator('[data-guard="job-card-mode"]')).toContainText(MESSAGE);
  await expect(page.getByRole('button', { name: 'Transfer All' })).toHaveCount(0);
  await page.getByRole('link', { name: new RegExp(`Open the job cards of ${order.number}`) }).click();
  await expect(page).toHaveURL(/\/ppc\/job-cards\?workOrder=/);
  await expect(page.getByText(first.number ?? `JC-${String(first.id).padStart(6, '0')}`).first()).toBeVisible();

  // the work order page: indicator, no material actions, the per-card summary with a way into each card
  await page.goto(`/ppc/work-orders/${order.id}?tab=${encodeURIComponent('Material Consumption')}`);
  await expect(page.locator('[data-material-mode="JobCard"]')).toBeVisible();
  await expect(page.locator('[data-guard="job-card-mode"]')).toContainText(MESSAGE);
  await expect(page.locator('form[aria-label="New material movement"]')).toHaveCount(0);
  await expect(page.locator('[data-section="bulk-moves"]')).toHaveCount(0);
  await expect(page.locator(`a[href="/ppc/work-orders/${order.id}/transfer"]`)).toHaveCount(0);
  const row = page.locator(`[data-table="job-card-readiness"] [data-card="JC-${String(first.id).padStart(6, '0')}"]`);
  await expect(row.locator('[data-ready="no"]')).toBeVisible();

  // the server refuses the work order level too, whatever the page shows
  for (const movementType of ['Transfer', 'Issue', 'Consumption', 'Return']) {
    const r = await page.request.post(`/api/ppc/work-orders/${order.id}/movements`, { headers: a.headers, data: { requestKey: `${unique()}${movementType}`, movementType, itemCode: 'RM2', quantity: 1, reason: 'test' } });
    expect(r.status()).toBe(409);
    expect(await r.text()).toContain('configured against Job Cards');
  }

  // into the card: not ready, so it cannot start; stores transfer to the card; then it starts
  await row.getByRole('link', { name: 'Open Job Card' }).click();
  await expect(page).toHaveURL(new RegExp(`/ppc/job-cards/${first.id}`));
  const balance = page.locator('[data-table="card-material-balance"]');
  await expect(balance.locator('[data-item="RM2"]')).toContainText('Pending');
  await expect(page.locator('[data-card-ready="no"]')).toBeVisible();
  const refused = await page.request.put(`/api/ppc/job-cards/${first.id}/status`, { headers: a.headers, data: { to: 'InProgress', version: (await a.get(`/api/ppc/job-cards/${first.id}`)).version } });
  expect(refused.status()).toBe(409);
  await a.post(`/api/ppc/job-cards/${first.id}/transfers`, { requestKey: `${unique()}T`, lines: [{ itemCode: 'RM2', quantity: 2 }] });
  await page.reload();
  await expect(page.locator('[data-card-ready="yes"]')).toBeVisible();
  await page.getByRole('button', { name: 'Start' }).click();
  await expect(page.getByText('In progress').first()).toBeVisible();

  // consume 1 through the card straight from WIP (no issue step), then return the other 1 with a reason
  await page.getByRole('tab', { name: 'Material Balance' }).click();
  await expect(page.locator('[data-card-ready="yes"]')).toHaveText('Material transferred — ready for consumption');
  await expect(balance.locator('[data-item="RM2"] [data-cell="in-wip"]')).toHaveText('2');
  await expect(page.getByRole('button', { name: /Issue/ })).toHaveCount(0);
  await page.getByRole('button', { name: 'Material Consumption' }).click();
  await page.getByLabel('Consume quantity for RM2').fill('3');
  await expect(page.locator('[data-section="card-consume-form"]')).toContainText('RM2: at most 2');
  await page.getByLabel('Consume quantity for RM2').fill('1');
  await page.getByRole('button', { name: 'Consume 1 item' }).click();
  await expect(balance.locator('[data-item="RM2"]')).toContainText('Partly consumed');
  await page.getByRole('button', { name: 'Return material' }).click();
  await page.getByLabel('Return quantity for RM2').fill('1');
  await expect(page.getByRole('button', { name: 'Return 1 item' })).toBeDisabled();   // a reason is required
  await page.getByLabel('Return reason').fill('Spare after the trial');
  await page.getByRole('button', { name: 'Return 1 item' }).click();
  await expect(page.locator('[data-table="card-movements"] [data-movement="Return"]')).toBeVisible();

  // refresh: every quantity and document reference is still there, from the database
  await page.reload();
  await page.getByRole('tab', { name: 'Material Balance' }).click();
  const cell = (k: string) => balance.locator(`[data-item="RM2"] [data-cell="${k}"]`);
  await expect(cell('required')).toHaveText('2');
  await expect(cell('transferred')).toHaveText('2');
  await expect(cell('consumed')).toHaveText('1');
  await expect(cell('returned')).toHaveText('1');
  await expect(cell('in-wip')).toHaveText('0');
  await expect(cell('remaining')).toHaveText('1');
  const moves = page.locator('[data-table="card-movements"]');
  await expect(moves.locator('[data-movement]')).toHaveCount(4);   // transfer, the card assignment recorded with the consumption, consumption, return
  await expect(moves.locator('[data-movement="Transfer"]').getByRole('link', { name: /^MT-/ })).toBeVisible();
  await expect(moves).toContainText('Portal only');

  // the work order totals agree with the card
  const wo = await a.get(`/api/ppc/work-orders/${order.id}/materials`);
  const rm2 = wo.materials.find((m: { itemCode: string }) => m.itemCode === 'RM2');
  expect([rm2.transferred, rm2.consumed, rm2.returned]).toEqual([2, 1, 1]);
});
