import { expect, test, type Page } from '@playwright/test';
import { api, retireBoms, signIn, submitSalesOrder, unique } from './helpers';

// Machine recommendations from the sales order to the work order and the Gantt. Two mixers of one type and an oven of another type; DEMO-AMBER is made
// on the mixer (portal BOM, step 10). The sales order gives a preliminary recommendation, the MRP preview shows the ranked machines, the planner picks the
// other mixer with a reason, the oven is refused by the server, approval reserves nothing, and the work order and the Gantt check the MRP choice again.
// Made-up data in the demo host; nothing is sent to SAP.
const SHOTS = process.env.E2E_SHOTS;
const shot = async (page: Page, name: string) => { if (SHOTS) await page.screenshot({ path: `${SHOTS}/${name}.png`, fullPage: true }); };

test('sales order to MRP preview to work order: recommended and alternative machines, manual choice, rejection, recalculation and the Gantt', async ({ page }) => {
  test.setTimeout(240_000);
  await signIn(page);
  const a = await api(page);
  const sfx = unique();

  // the machines and the BOM (portal masters, made-up)
  const mixA = await a.post('/api/ppc/workstations', { code: `MXA${sfx}`, name: `Mixer A ${sfx}`, workstationType: `MIX${sfx}`, workingHours: 8, costRatePerHour: 60 });
  const mixB = await a.post('/api/ppc/workstations', { code: `MXB${sfx}`, name: `Mixer B ${sfx}`, workstationType: `MIX${sfx}`, workingHours: 8, costRatePerHour: 40 });
  const oven = await a.post('/api/ppc/workstations', { code: `OVN${sfx}`, name: `Oven ${sfx}`, workstationType: `OVEN${sfx}`, workingHours: 8, costRatePerHour: 30 });
  const op = await a.post('/api/ppc/operations', { code: `MIX${sfx}`, name: `Mix ${sfx}`, setupTime: 10, runTime: 2, timeUnit: 'Minutes', defaultWorkstationId: mixA.id });
  await retireBoms(a, 'DEMO-AMBER');
  const bom = await a.post('/api/ppc/bom', {
    itemCode: 'DEMO-AMBER', quantity: 1, multiLevel: false, version: 0,
    lines: [{ itemCode: 'DEMO-RESIN', quantity: 1, scrapPercent: 0 }],
    operations: [{ sequence: 10, operationId: op.id, workstationId: mixA.id, setupMinutes: 10, runMinutes: 2, batchSize: 1, hourRate: 60, mandatory: true, qualityCheck: false }]
  });
  await a.put(`/api/ppc/bom/portal/${bom.id}/status`, { to: 'Active', version: bom.version });

  // 1. the sales order is read from SAP; its MRP gets a preliminary recommendation without anyone asking
  const so = await submitSalesOrder(page, a, [{ itemCode: 'DEMO-AMBER', quantity: 20, days: 20 }]);
  const id = so.mrp.id;
  await expect.poll(async () => (await a.get(`/api/ppc/mrp-runs/${id}/machine-recommendations`)).state, { timeout: 60_000 }).toBe('Current');
  expect((await a.get(`/api/ppc/mrp-runs/${id}/machine-recommendations`)).trigger).toBe('SalesOrder');

  // 2. the MRP page links to the preview
  await page.goto(`/ppc/mrp-runs/${id}`);
  await page.getByRole('link', { name: 'Preview Machine Recommendations' }).click();
  await expect(page).toHaveURL(new RegExp(`/ppc/mrp-runs/${id}/machine-recommendations$`));
  const view = page.locator('[data-page="machine-recommendations"]');
  await expect(view).toHaveAttribute('data-state', 'Current');
  await expect(view).toContainText(so.mrp.number);
  await expect(view.locator('[data-fact="operations"]')).not.toHaveText('0');
  await expect(view.locator('[data-value="recommended"]')).not.toHaveText('0');
  await expect(view).toContainText('reserves no machine');

  // 3. recommended and alternative machine side by side, with the scores and the reasons
  const row = view.locator('tr[data-line="DEMO-AMBER:10"]');
  await expect(row).toHaveAttribute('data-status', 'RecommendationAvailable');
  const recommended = (await row.locator('[data-cell="machine"]').innerText()).trim();
  expect([mixA.name, mixB.name]).toContain(recommended);
  const other = recommended === mixA.name ? mixB : mixA;
  await expect(row.locator('[data-cell="alternatives"]')).toContainText(other.name);
  await expect(row).not.toContainText(oven.name);
  await shot(page, '01-preview');
  await row.getByRole('button', { name: 'Show details' }).click();
  const detail = view.locator('[data-detail="DEMO-AMBER:10"]');
  await expect(detail.locator('tr[data-candidate]')).toHaveCount(2);
  await expect(detail.locator('[data-explanation]').first()).toContainText('ranks first');
  await expect(detail.locator(`tr[data-candidate="${other.name}"]`)).not.toContainText('Ranks first');
  await expect(detail).toContainText('Quantity to make');
  await shot(page, '02-row-detail');

  // 4. the planner picks the alternative; the reason is required
  const pick = detail.locator('[data-section="manual-select"]');
  await pick.getByLabel('Machine').selectOption(String(other.id));
  await expect(pick.getByRole('button', { name: 'Use this machine' })).toBeDisabled();
  await pick.getByLabel('Reason').fill('Keep the first mixer free for rework');
  await pick.getByRole('button', { name: 'Use this machine' }).click();
  await expect(row.locator('[data-cell="machine"]')).toContainText(other.name);
  await expect(row.locator('[data-cell="machine"]')).toContainText('Manual');

  // 5. a machine that cannot do the operation is refused by the server, whatever a page sends
  const snap = await a.get(`/api/ppc/mrp-runs/${id}/machine-recommendations`);
  const line = snap.lines.find((l: { itemCode: string; operationSeq: number }) => l.itemCode === 'DEMO-AMBER' && l.operationSeq === 10);
  const refused = await page.request.put(`/api/ppc/machine-recommendations/lines/${line.id}/selection`, { headers: a.headers, data: { workstationId: oven.id, reason: 'try the oven', version: line.version } });
  expect(refused.status()).toBe(400);
  expect(await refused.text()).toContain('cannot be selected');

  // 6. recalculate: a new calculation, the planner's choice kept
  await page.getByRole('button', { name: 'Recalculate' }).click();
  await expect.poll(async () => (await a.get(`/api/ppc/mrp-runs/${id}/machine-recommendations/history`)).length).toBeGreaterThan(1);
  await expect(row.locator('[data-cell="machine"]')).toContainText(other.name);
  await page.getByRole('button', { name: 'Show', exact: true }).first().click();
  await expect(view.locator('[data-table="history"]')).toContainText('Superseded');

  // filters
  await view.getByLabel('Filter by status').selectOption('RecommendationAvailable');
  await expect(row).toBeVisible();
  await view.getByLabel('Filter by item').fill('NO-SUCH-ITEM');
  await expect(view).toContainText('No operation matches the filters.');
  await view.getByRole('button', { name: 'Clear filters' }).click();
  await expect(row).toBeVisible();

  // 7. approve: the MRP authorises the work; no machine is reserved and nothing is scheduled
  const doc = (await a.get(`/api/ppc/mrp-runs/${id}`)).doc;
  const approved = await a.put(`/api/ppc/mrp-runs/${id}/status?to=Approved`, { version: doc.version, comment: 'E2E' });
  const wo = approved.handoff.workOrders.find((w: { itemCode: string }) => w.itemCode === 'DEMO-AMBER');
  expect(wo).toBeTruthy();
  let order = await a.get(`/api/ppc/work-orders/${wo.id}`);
  expect(order.operations[0].workstationId).toBe(mixA.id);   // the work order keeps its BOM machine: the recommendation moved nothing

  // 8. the work order checks the MRP choice again; using it is the planner's normal machine change
  let check = await a.get(`/api/ppc/work-orders/${wo.id}/mrp-machine-check`);
  expect(check.operations[0].mrpWorkstationId).toBe(other.id);
  if (other.id === mixA.id) {
    // the planner chose the BOM machine itself, so the order already uses it; put the order on the other mixer to show the check offering the MRP choice
    expect(check.operations[0].result).toBe('InUse');
    await a.put(`/api/ppc/work-orders/${wo.id}/operations/${order.operations[0].id}/workstation`, { workstationId: mixB.id, reason: 'E2E: start from the other mixer', version: order.version });
    order = await a.get(`/api/ppc/work-orders/${wo.id}`);
    check = await a.get(`/api/ppc/work-orders/${wo.id}/mrp-machine-check`);
  }
  expect(check.operations[0].result).toBe('Valid');
  expect(check.operations[0].message).toContain('nothing is reserved');
  await page.goto(`/ppc/work-orders/${wo.id}?tab=${encodeURIComponent('Operations & Routing')}`);
  const mrpCheck = page.locator('[data-section="machines"] [data-section="mrp-machine-check"]');
  await expect(mrpCheck.locator('tr[data-check="10"]')).toHaveAttribute('data-result', 'Valid');
  await shot(page, '03-work-order-check');
  page.once('dialog', (d) => d.accept('As chosen in the MRP preview'));
  await mrpCheck.getByRole('button', { name: 'Use this machine' }).click();
  await expect(mrpCheck.locator('tr[data-check="10"]')).toHaveAttribute('data-result', 'InUse');
  expect((await a.get(`/api/ppc/work-orders/${wo.id}`)).operations[0].workstationId).toBe(other.id);

  // 9. released, the order's operation is on the Gantt (a bar, or a card in the unscheduled list), with the MRP recommendation in its detail
  const fresh = await a.get(`/api/ppc/work-orders/${wo.id}`);
  await a.put(`/api/ppc/work-orders/${wo.id}/status`, { to: 'Released', version: fresh.version, generateCards: false });
  // the operation is planned from the sales order's delivery date (today + 20 days), which is not always in the current month: open the month it is planned in
  const planned = String((await a.get(`/api/ppc/work-orders/${wo.id}`)).operations[0].plannedStart ?? '').slice(0, 10);
  await page.goto(`/ppc/gantt-production?view=orders&scale=month${planned ? `&from=${planned}` : ''}`);
  const card = page.locator(`[data-wo="${order.number}"][data-seq="10"]`).first();
  await expect(card).toBeVisible({ timeout: 20_000 });
  await card.focus();
  await card.press('Enter');
  const drawerCheck = page.locator('[data-section="op-mrp-recommendation"]');
  await expect(drawerCheck).toContainText(other.name);
  await expect(drawerCheck.locator('tr[data-check="10"]')).toHaveAttribute('data-result', 'InUse');
  await shot(page, '04-gantt-drawer');

  // 10. the dashboard and the list show the recommendation state
  await page.goto('/ppc');
  await expect(page.locator('[data-section="machine-recommendations"]')).toContainText(so.mrp.number);
  await page.goto('/ppc/mrp-runs');
  await expect(page.locator(`[data-machines]`).first()).toBeVisible();
});

test('the machine recommendation page keeps one layout on a laptop and on a phone', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  const run = (await a.get('/api/ppc/machine-recommendations/summary')).runs.find((r: { state: string }) => r.state !== 'NotEvaluated');
  test.skip(!run, 'needs a calculated recommendation (the first test makes one)');
  for (const [name, size] of [['laptop', { width: 1366, height: 768 }], ['desktop', { width: 1920, height: 1080 }], ['phone', { width: 390, height: 844 }]] as const) {
    await page.setViewportSize(size);
    await page.goto(`/ppc/mrp-runs/${run.mrpId}/machine-recommendations`);
    const view = page.locator('[data-page="machine-recommendations"]');
    await expect(view.getByRole('navigation', { name: 'Breadcrumb' })).toContainText('MRP Runs');
    await expect(view.locator('[data-table="recommendations"]')).toBeVisible();
    // the page itself never scrolls sideways: the wide table scrolls inside its own box
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
    expect(overflow, `${name}: page wider than the screen`).toBeLessThanOrEqual(1);
    await shot(page, `05-layout-${name}`);
  }
});
