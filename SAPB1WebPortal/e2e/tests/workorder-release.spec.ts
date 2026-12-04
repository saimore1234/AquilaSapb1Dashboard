import { expect, test, type Page } from '@playwright/test';
import { api, makeOperation, retireBoms, signIn, unique } from './helpers';

const SHOTS = process.env.E2E_SHOTS;
const shot = async (page: Page, name: string) => { if (SHOTS) await page.screenshot({ path: `${SHOTS}/${name}.png`, fullPage: true }); };

// Manufacturing phase 2: an approved BOM with three operations -> a work order -> Release makes one job card per operation, in sequence.
// Each card opens and links back; the second operation cannot start until the first is completed (button and server agree); nothing is made twice.
test('release makes one job card per operation and the operations run only in sequence', async ({ page }) => {
  test.setTimeout(150_000);
  await signIn(page);
  const a = await api(page);
  const sfx = unique();
  await retireBoms(a, 'TRADE');
  const cut = await makeOperation(a, `CU${sfx}`, `Cutting ${sfx}`, 10, 1);
  const weld = await makeOperation(a, `WE${sfx}`, `Welding ${sfx}`, 5, 2);
  const paint = await makeOperation(a, `PA${sfx}`, `Painting ${sfx}`, 0, 1);
  const op = (sequence: number, o: typeof cut) => ({ sequence, operationId: o.op.id, workstationId: o.station.id, setupMinutes: 5, runMinutes: 1, batchSize: 1, hourRate: 30, mandatory: true, qualityCheck: false });
  const draftBom = await a.post('/api/ppc/bom', {
    itemCode: 'TRADE', quantity: 1, multiLevel: false, version: 0,
    lines: [{ itemCode: 'RM2', quantity: 1, scrapPercent: 0, rate: 1, operationSeq: 30 }],   // material is used at painting only
    operations: [op(10, cut), op(20, weld), op(30, paint)]
  });
  const bom = await a.put(`/api/ppc/bom/portal/${draftBom.id}/status`, { to: 'Active', version: draftBom.version });

  // 1-2. open the approved BOM and create a work order from it
  await page.goto(`/ppc/bom/portal/${bom.id}`);
  await page.getByRole('button', { name: /^Create/ }).click();
  await page.getByRole('menuitem', { name: 'Work Order' }).click();
  const dialog = page.getByRole('dialog', { name: 'Create work order' });
  await expect(dialog.locator('[data-section="order-source"]')).toContainText('3 from the BOM');
  await dialog.getByLabel('Quantity to manufacture').fill('20');
  await dialog.getByLabel('Finished goods warehouse').selectOption('W1');
  await dialog.getByLabel('Source warehouse').selectOption('W1');
  await dialog.getByLabel('WIP warehouse').selectOption('W2');
  await expect(dialog.locator('tr[data-material="RM2"] [data-cell="required"]')).toHaveText('20');
  await dialog.getByRole('button', { name: 'Create work order' }).click();
  await expect(page).toHaveURL(/\/ppc\/work-orders\/\d+$/);
  const orderId = Number(new URL(page.url()).pathname.split('/').pop());

  // 3. release: one job card per operation, in sequence, made with the release
  await expect(page.getByRole('button', { name: 'Release without job cards' })).toBeVisible();
  page.once('dialog', (d) => d.accept());
  await page.locator('[data-action="release"]').click();
  await expect(page.getByRole('tab', { name: 'Job Cards', selected: true })).toBeVisible();
  await expect(page.locator('tr[data-card^="JC-"]')).toHaveCount(3);
  await shot(page, 'p2-01-released-job-cards');
  const order = await a.get(`/api/ppc/work-orders/${orderId}`);
  expect(order.status).toBe('Released');
  const cards = [...order.jobCards].sort((x: { sequence: number }, y: { sequence: number }) => x.sequence - y.sequence);
  expect(cards.map((c: { sequence: number; quantity: number }) => [c.sequence, c.quantity])).toEqual([[10, 20], [20, 20], [30, 20]]);

  // 4. a refresh or a retried release makes nothing twice
  await page.reload();
  await expect(page.locator('tr[data-card^="JC-"]')).toHaveCount(3);
  await expect(page.locator('[data-action="release"]')).toHaveCount(0);
  await expect(a.put(`/api/ppc/work-orders/${orderId}/status`, { to: 'Released', version: order.version })).rejects.toThrow(/409/);
  expect((await a.get(`/api/ppc/work-orders/${orderId}`)).jobCards).toHaveLength(3);

  // operators are assigned and the cards released (the existing job card steps)
  for (const c of cards) {
    const assigned = await a.put(`/api/ppc/job-cards/${c.id}`, { workOrderId: orderId, operationRowId: c.operationRowId, quantity: c.quantity, workstationId: null, operatorName: 'ravi', supervisorName: null, version: c.version });
    await a.put(`/api/ppc/job-cards/${c.id}/status`, { to: 'Released', version: assigned.version });
  }

  // 5. the welding card: its work order, finished item and sequence; it cannot start before cutting is completed
  await page.goto(`/ppc/job-cards/${cards[1].id}`);
  await expect(page.locator('[data-field="wo-quantity"]')).toHaveText('20');
  await expect(page.locator('[data-step="previous"]')).toContainText(`Cutting ${sfx}`);
  await expect(page.locator('[data-step="next"]')).toContainText(`Painting ${sfx}`);
  await expect(page.locator('[data-eligibility]')).toContainText(`cannot start before step 10 Cutting ${sfx} is completed`);
  await expect(page.getByRole('button', { name: 'Start' })).toBeDisabled();
  await expect(a.put(`/api/ppc/job-cards/${cards[1].id}/status`, { to: 'InProgress', version: (await a.get(`/api/ppc/job-cards/${cards[1].id}`)).version })).rejects.toThrow(/409/);
  await shot(page, 'p2-02-job-card-waiting');

  // 6. its connections: the work order, the BOM version and the card before it, each a real page
  await page.getByRole('tab', { name: 'Connections' }).click();
  const links = page.locator('[data-panel="connections"]');
  await expect(links.locator('[data-connection="Work order"]').getByRole('link')).toHaveAttribute('href', `/ppc/work-orders/${orderId}`);
  await expect(links.locator('[data-connection="BOM"]').getByRole('link')).toHaveAttribute('href', `/ppc/bom/portal/${bom.id}`);
  await links.locator('[data-connection="Previous job cards"]').getByRole('link').click();
  await expect(page).toHaveURL(new RegExp(`/ppc/job-cards/${cards[0].id}`));

  // 7. the cutting card: start and complete it through the completion form
  await expect(page.locator('[data-eligibility]')).toHaveText('Ready to start');
  await page.getByRole('button', { name: 'Start' }).click();
  await expect(page.getByText('In progress').first()).toBeVisible();
  await page.getByRole('button', { name: 'Complete' }).click();
  const form = page.locator('[data-dialog="complete"]');
  await form.getByLabel('Completed quantity').fill('20');
  await form.getByRole('button', { name: 'Complete job card' }).click();
  await expect(page.locator('[data-qty="Completed"]')).toHaveText('20');
  await shot(page, 'p2-03-first-operation-completed');

  // 8. welding is now eligible and starts; painting still waits for welding
  await page.locator('[data-step="next"]').getByRole('link').first().click();
  await expect(page).toHaveURL(new RegExp(`/ppc/job-cards/${cards[1].id}`));
  await expect(page.locator('[data-step="previous"] [data-step-state]')).toHaveText('Completed');
  await expect(page.locator('[data-eligibility]')).toHaveText('Ready to start');
  await page.getByRole('button', { name: 'Start' }).click();
  await expect(page.getByText('In progress').first()).toBeVisible();
  await shot(page, 'p2-04-next-operation-started');
  await page.goto(`/ppc/job-cards/${cards[2].id}`);
  await expect(page.locator('[data-eligibility]')).toContainText(`step 20 Welding ${sfx} is completed`);
  await expect(page.getByRole('button', { name: 'Start' })).toBeDisabled();

  // 9. the work order lists every job card in its connections
  await page.goto(`/ppc/work-orders/${orderId}?tab=Connections`);
  await expect(page.locator('[data-connection="Job cards"]').getByRole('link')).toHaveCount(3);
  await shot(page, 'p2-05-work-order-connections');
});
