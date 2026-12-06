import { expect, test, type Page } from '@playwright/test';
import { api, makeOperation, retireBoms, signIn, signInAs, unique, type Api } from './helpers';

const SHOTS = process.env.E2E_SHOTS;
const shot = async (page: Page, name: string) => { if (SHOTS) await page.screenshot({ path: `${SHOTS}/${name}.png`, fullPage: true }); };
const VIEWPORTS = [{ width: 1280, height: 720 }, { width: 1440, height: 900 }, { width: 1920, height: 1080 }];
const today = () => new Date().toISOString().slice(0, 10);

// Work order closure (phase 3, P1): Finish and Close are separate. The closure review shows the server's reconciliation in eight sections; blockers link
// to the screen that resolves them; variances beyond the settings need an approval from another person; closing freezes a snapshot; reopening keeps it
// and the next closing is a new version. Made-up data on the demo host; nothing is sent to SAP.

const DEFAULTS = {
  requireZeroWipBeforeClose: true, allowProductionVariance: false, productionVarianceTolerancePct: 0, allowMaterialVariance: false, materialVarianceTolerancePct: 0,
  approveProductionVariance: true, approveMaterialVariance: true, approveCostVariance: true, costVarianceTolerancePct: 0, allowReopen: true, approveReopen: true
};
/** The made-up company is shared by every test: closure settings are set for a test and put back to the defaults afterwards. */
async function settings(a: Api, change: Partial<typeof DEFAULTS>) {
  const now = await a.get('/api/ppc/manufacturing-settings');
  return a.put('/api/ppc/manufacturing-settings', { ...change, version: now.version });
}

/**
 * A TRADE work order of 2 run through three job cards, finished, and its good output received. The only component is the batch-managed demo resin
 * (2 per order, from batches RES-A and RES-B, transferred against the cutting card): the demo company's RM1 / RM2 stock is small and shared with other specs.
 * paintGood / paintRejected: what the last step reports; consume: how much resin is consumed (from RES-A first; the rest stays in WIP).
 */
async function finishedOrder(a: Api, o: { paintGood?: number; paintRejected?: number; consume?: number; receive?: boolean } = {}) {
  const { paintGood = 2, paintRejected = 0, consume = 2, receive = true } = o;
  const sfx = unique();
  await retireBoms(a, 'TRADE');
  const ops = [await makeOperation(a, `KC${sfx}`, `Cutting ${sfx}`, 5, 1), await makeOperation(a, `KW${sfx}`, `Welding ${sfx}`, 5, 1), await makeOperation(a, `KP${sfx}`, `Painting ${sfx}`, 5, 1)];
  const draftBom = await a.post('/api/ppc/bom', {
    itemCode: 'TRADE', quantity: 1, multiLevel: false, version: 0,
    lines: [{ itemCode: 'DEMO-RESIN', quantity: 1, scrapPercent: 0, rate: 3, operationSeq: 10 }],
    operations: ops.map((op, i) => ({ sequence: (i + 1) * 10, operationId: op.op.id, workstationId: op.station.id, setupMinutes: 5, runMinutes: 1, batchSize: 1, hourRate: 30, mandatory: true, qualityCheck: false }))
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
  const lines = [
    consume === 2 ? [{ itemCode: 'DEMO-RESIN', batchNo: 'RES-A', quantity: 1 }, { itemCode: 'DEMO-RESIN', batchNo: 'RES-B', quantity: 1 }] : [{ itemCode: 'DEMO-RESIN', batchNo: 'RES-A', quantity: consume }],
    [], []
  ];
  for (const [i, c] of cards.entries()) {
    await a.put(`/api/ppc/job-cards/${c.id}/status`, { to: 'InProgress', version: (await a.get(`/api/ppc/job-cards/${c.id}`)).version });
    if (consume > 0 && lines[i].length > 0) await a.post(`/api/ppc/work-orders/${order.id}/card-consumption`, { requestKey: `${unique()}C${i}`, lines: lines[i].map((l) => ({ jobCardId: c.id, ...l })), reason: null });
    const last = i === 2;
    await a.post(`/api/ppc/job-cards/${c.id}/reports`, { requestKey: `${unique()}R${i}`, goodQty: last ? paintGood : 2, rejectedQty: last ? paintRejected : 0, productionDate: today(), operatorName: 'ravi' });
    await a.put(`/api/ppc/job-cards/${c.id}/status`, { to: 'Completed', version: (await a.get(`/api/ppc/job-cards/${c.id}`)).version });
  }
  await a.post(`/api/ppc/work-orders/${order.id}/finish`, { version: (await a.get(`/api/ppc/work-orders/${order.id}`)).version, reason: paintGood + paintRejected < 2 ? 'Short' : null });
  if (receive) {
    const reports = (await a.get(`/api/ppc/work-orders/${order.id}`)).reports.filter((r: { jobCardId: number | null; goodQty: number }) => r.jobCardId === cards[2].id && r.goodQty > 0);
    for (const r of reports) await a.post(`/api/ppc/work-orders/${order.id}/receipts`, { requestKey: `${unique()}F`, reportId: r.id, reworkId: null, warehouse: null, batchNo: null });
  }
  return { id: order.id as number, number: order.number as string, cards };
}

const review = (page: Page) => page.getByRole('dialog', { name: 'Closure review' });
async function openReview(page: Page, id: number) {
  await page.goto(`/ppc/work-orders/${id}`);
  await page.locator('[data-action="closure-review"]').click();
  await expect(review(page).locator('[data-closure-state]')).toBeVisible();
}
async function tab(page: Page, name: string) { await review(page).locator(`[data-tab="${name}"]`).click(); }

test('H1 H8: a reconciled work order is reviewed in eight sections, closed once, and its snapshot stays readable', async ({ page }) => {
  test.setTimeout(240_000);
  await signIn(page);
  const a = await api(page);
  try {
    await settings(a, { approveCostVariance: false });
    const wo = await finishedOrder(a);

    // the work order page offers Closure Review (Close goes through it), not the plain status button
    await page.goto(`/ppc/work-orders/${wo.id}`);
    await expect(page.locator('[data-action="closure-review"]')).toBeVisible();
    await expect(page.getByRole('button', { name: 'Close', exact: true })).toHaveCount(0);
    await openReview(page, wo.id);
    const d = review(page);
    await expect(d.locator('[data-closure-state="Ready"]')).toBeVisible();
    await expect(d.locator('[data-value="cl-planned"]')).toHaveText('2');
    await expect(d.locator('[data-value="cl-received"]')).toHaveText('2');
    await expect(d.locator('[data-value="cl-wip"]')).toHaveText('0');
    for (const vp of VIEWPORTS) {
      await page.setViewportSize(vp);
      await shot(page, `cl-01-review-readiness-${vp.width}x${vp.height}`);
    }
    await page.setViewportSize({ width: 1280, height: 720 });

    await tab(page, 'Production');
    await expect(d.locator('[data-formula="production"]')).toHaveText('Planned 2 = good 2 + rejected 0 + remaining 0 − over-produced 0');
    await tab(page, 'Material');
    await expect(d.locator('tr[data-material="DEMO-RESIN"] [data-cell="consumed"]')).toHaveText('2');
    await expect(d.locator('tr[data-material="DEMO-RESIN"] [data-cell="wip"]')).toHaveText('0');
    await expect(d.locator(`tr[data-batch="JC-${String(wo.cards[0].id).padStart(6, '0')}:DEMO-RESIN:RES-B"]`)).toBeVisible();
    // every column of the material tables is readable at 1280 without sideways scrolling
    for (const name of ['closure-materials', 'closure-batches']) {
      const scroll = d.locator(`[data-scroll="${name}"]`);
      if (await scroll.count()) expect(await scroll.evaluate((e) => e.scrollWidth <= e.clientWidth + 1), `${name} is cut off at 1280`).toBe(true);
    }
    await shot(page, 'cl-02-review-material-1280x720');
    await tab(page, 'Cost');
    await expect(d.locator('[data-section="closure-cost"]')).toContainText('Portal estimates');
    await shot(page, 'cl-03-review-cost');

    // remarks are required whenever a variance or an unknown figure is shown; the close is checked again on the server
    await tab(page, 'Notes');
    const remarks = d.getByLabel('Closure remarks');
    const remarksNeeded = await d.locator('label', { hasText: 'Closure remarks (required' }).count();
    if (remarksNeeded) await expect(d.locator('[data-action="confirm-close"]')).toBeDisabled();
    await remarks.fill('Normal closure: costing rates are portal estimates');
    await d.locator('[data-action="confirm-close"]').click();
    await expect(d).toHaveCount(0);
    await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${wo.id}`)).status).toBe('Closed');
    await expect(page.locator('[data-action="reopen"]')).toBeVisible();
    await expect(page.locator('[data-action="closure-review"]')).toHaveCount(0);
    await shot(page, 'cl-04-work-order-closed');

    // a closed work order refuses ordinary activity on the server
    const consume = await page.request.post(`/api/ppc/work-orders/${wo.id}/card-consumption`, { headers: a.headers, data: { requestKey: `${unique()}X`, lines: [{ jobCardId: wo.cards[0].id, itemCode: 'DEMO-RESIN', batchNo: 'RES-A', quantity: 1 }], reason: null } });
    expect(consume.status()).toBe(409);
    const again = await page.request.post(`/api/ppc/work-orders/${wo.id}/close`, { headers: a.headers, data: { requestKey: `${unique()}Y`, fingerprint: 'x', remarks: 'x', version: 1 } });
    expect(again.status()).toBe(409);

    // H8: the closure history lists the closure and opens its snapshot read only
    await page.locator('[data-action="closure-history"]').click();
    const h = page.getByRole('dialog', { name: 'Closure history' });
    await expect(h.locator('tr[data-closure="1"][data-status="Active"]')).toBeVisible();
    await h.locator('[data-action="view-snapshot"]').click();
    await expect(h.locator('[data-snapshot="intact"]')).toBeVisible();
    await expect(h.locator('[data-closure-state="Closed"]')).toBeVisible();
    await expect(h.locator('input, textarea')).toHaveCount(0);
    await shot(page, 'cl-05-closure-history-snapshot');
  } finally {
    await settings(a, DEFAULTS);
  }
});

test('H2: material left in WIP blocks closure, with a link to Material Consumption, until it is returned', async ({ page }) => {
  test.setTimeout(180_000);
  await signIn(page);
  const a = await api(page);
  try {
    await settings(a, { approveCostVariance: false, allowMaterialVariance: true, materialVarianceTolerancePct: 100 });
    const wo = await finishedOrder(a, { consume: 1 });
    await openReview(page, wo.id);
    const d = review(page);
    await expect(d.locator('[data-closure-state="Blocked"]')).toBeVisible();
    const blockers = d.locator('[data-section="closure-blocking"]');
    await expect(blockers).toContainText('DEMO-RESIN: 1 remains in WIP. Return it, consume it or scrap it.');
    await expect(d.locator('[data-action="confirm-close"]')).toBeDisabled();
    await tab(page, 'WIP');
    await expect(d.locator('[data-cell="wip-total"]')).toHaveText('1');
    await expect(d.locator('tr[data-wip="DEMO-RESIN:RES-B"]')).toBeVisible();
    await shot(page, 'cl-06-blocked-by-wip');

    // the blocker's link opens the work order's Material Consumption; the store returns what is left
    await tab(page, 'Readiness');
    await blockers.locator('[data-kind="Wip"] a').first().click();
    const consumption = page.getByRole('dialog', { name: 'Material Consumption' });
    await expect(consumption).toBeVisible();
    await consumption.getByRole('button', { name: 'Close', exact: true }).click();
    await a.post(`/api/ppc/material-transfers/work-orders/${wo.id}/card-returns`, {
      requestKey: `${unique()}RT`, reason: 'Left over',
      lines: [{ jobCardId: wo.cards[0].id, itemCode: 'DEMO-RESIN', batchNo: 'RES-B', quantity: 1 }]
    });
    await openReview(page, wo.id);
    await expect(review(page).locator('[data-closure-state="Ready"]')).toBeVisible();
    await expect(review(page).locator('[data-variance="Material"][data-outcome="WithinTolerance"]')).toBeVisible();
    await shot(page, 'cl-07-wip-returned-ready');
  } finally {
    await settings(a, DEFAULTS);
  }
});

test('H3: a failed final quality inspection blocks closure, with a link to Quality Inspection, until a newer one passes', async ({ page }) => {
  test.setTimeout(180_000);
  await signIn(page);
  const a = await api(page);
  try {
    await settings(a, { approveCostVariance: false });
    const wo = await finishedOrder(a);
    const template = await a.post('/api/ppc/quality/templates', { code: `FIN${unique()}`, name: 'Final check', inspectionType: 'Final', params: [{ name: 'Label', paramType: 'PassFail' }], version: 0 });
    const inspect = (passed: boolean) => a.post(`/api/ppc/work-orders/${wo.id}/inspections`, { requestKey: `${unique()}Q`, templateId: template.id, jobCardId: null, operationRowId: null, itemCode: null, sampleQty: 1, remarks: null, results: [{ position: 1, actualValue: null, passed }] });
    await inspect(false);
    await openReview(page, wo.id);
    const d = review(page);
    await expect(d.locator('[data-closure-state="Blocked"]')).toBeVisible();
    await expect(d.locator('[data-section="closure-blocking"]')).toContainText('The final quality inspection failed');
    await tab(page, 'Quality');
    await expect(d.locator('[data-value="cl-final"]')).toHaveText('Failed');
    await shot(page, 'cl-08-blocked-by-quality');
    await tab(page, 'Readiness');
    await d.locator('[data-section="closure-blocking"] [data-kind="Quality"] a').first().click();
    await expect(page).toHaveURL(/tab=Quality/);
    await inspect(true);
    await openReview(page, wo.id);
    await expect(review(page).locator('[data-closure-state="Ready"]')).toBeVisible();
  } finally {
    await settings(a, DEFAULTS);
  }
});

test('H4 H7: a production shortfall needs an approval from another person; unauthorised users cannot close or approve', async ({ page }) => {
  test.setTimeout(240_000);
  await signIn(page);
  let a = await api(page);
  try {
    await settings(a, { approveCostVariance: false });
    const wo = await finishedOrder(a, { paintGood: 1, paintRejected: 1 });
    await a.post(`/api/ppc/work-orders/${wo.id}/scrap`, { requestKey: `${unique()}S`, kind: 'Product', itemCode: null, quantity: 1, reason: 'Paint runs' });

    // the planner sees the -50% variance and asks for approval with an explanation
    await signInAs(page, 'Planner');
    a = await api(page);
    await openReview(page, wo.id);
    let d = review(page);
    await expect(d.locator('[data-closure-state="ApprovalRequired"]')).toBeVisible();
    await expect(d.locator('[data-variance="Production"][data-outcome="NeedsApproval"] [data-cell="pct"]')).toHaveText('-50%');
    await expect(d.locator('[data-action="confirm-close"]')).toBeDisabled();
    await d.getByLabel('Approval explanation').fill('One unit lost to paint runs; customer accepts 1');
    await d.locator('[data-action="request-approval"]').click();
    await expect(d.locator('[data-section="open-request"][data-request-status="PendingApproval"]')).toBeVisible();
    // the planner may not decide (no approve permission); the server refuses it as well
    await expect(d.locator('[data-action="approve-closure"]')).toHaveCount(0);
    const request = (await a.get(`/api/ppc/work-orders/${wo.id}/closures`)).requests[0];
    const denied = await page.request.post(`/api/ppc/work-orders/${wo.id}/closure/requests/${request.id}/approve`, { headers: a.headers, data: { comment: 'ok', version: request.version } });
    expect(denied.status()).toBe(403);
    await shot(page, 'cl-09-approval-requested');

    // H7: a store manager and a viewer see no Close; the server refuses them
    for (const role of ['StoreManager', 'MrpViewer'] as const) {
      await signInAs(page, role);
      const other = await api(page);
      await openReview(page, wo.id);
      await expect(review(page).locator('[data-action="confirm-close"]')).toHaveCount(0);
      await expect(review(page).locator('[data-action="approve-closure"]')).toHaveCount(0);
      const close = await page.request.post(`/api/ppc/work-orders/${wo.id}/close`, { headers: other.headers, data: { requestKey: `${unique()}Z`, fingerprint: 'x', remarks: 'x', version: 1 } });
      expect(close.status()).toBe(403);
      if (role === 'StoreManager') await shot(page, 'cl-10-store-manager-no-close');
    }

    // the production manager approves on the approvals page, with a comment
    await signInAs(page, 'ProductionManager');
    await page.goto('/ppc/work-orders/closure-approvals');
    const row = page.locator(`tr[data-request="${request.number}"]`);
    await expect(row).toBeVisible();
    await expect(row.locator('[data-action="approve"]')).toBeDisabled();
    await row.getByLabel(`Comment on ${request.number}`).fill('Approved: customer confirmed');
    for (const vp of VIEWPORTS) {
      await page.setViewportSize(vp);
      // the request number and the decision buttons are both on screen, with no sideways scrolling
      await expect(row.locator('td').first()).toBeInViewport();
      await expect(row.locator('[data-action="approve"]')).toBeInViewport();
      expect(await page.locator('[data-scroll="closure-approvals"]').evaluate((e) => e.scrollWidth <= e.clientWidth + 1), `approvals table is cut off at ${vp.width}`).toBe(true);
      await shot(page, `cl-11-approvals-${vp.width}x${vp.height}`);
    }
    await page.setViewportSize({ width: 1280, height: 720 });
    await row.locator('[data-action="approve"]').click();
    await page.getByLabel('Request status').selectOption('');
    await expect(page.locator(`tr[data-request="${request.number}"][data-status="Approved"]`)).toBeVisible();

    // the planner closes with remarks: approved with variance
    await signInAs(page, 'Planner');
    a = await api(page);
    await openReview(page, wo.id);
    d = review(page);
    await expect(d.locator('[data-closure-state="ApprovedWithVariance"]')).toBeVisible();
    await tab(page, 'Approval');
    await expect(d.locator('[data-section="approval-timeline"]')).toContainText('Approved: customer confirmed');
    await shot(page, 'cl-12-approved-with-variance');
    await tab(page, 'Notes');
    await d.getByLabel('Closure remarks').fill('Short by one: paint runs, approved');
    await d.locator('[data-action="confirm-close"]').click();
    await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${wo.id}`)).status).toBe('Closed');
    const history = await a.get(`/api/ppc/work-orders/${wo.id}/closures`);
    expect([history.closures[0].readiness, history.closures[0].approvalStatus]).toEqual(['ApprovedWithVariance', 'Approved']);
  } finally {
    await signIn(page);
    await settings(await api(page), DEFAULTS);
  }
});

test('H5 H6: unknown cost needs approval with the default settings; reopening is approved and the second closing is a new version', async ({ page }) => {
  test.setTimeout(240_000);
  await signIn(page);
  let a = await api(page);
  try {
    await settings(a, DEFAULTS);
    const wo = await finishedOrder(a);
    // the cost check comes from the costing engine: with defaults, a cost that is unknown or off the plan needs an approval
    await signInAs(page, 'Planner');
    a = await api(page);
    await openReview(page, wo.id);
    const d = review(page);
    await expect(d.locator('[data-closure-state="ApprovalRequired"]')).toBeVisible();
    await expect(d.locator('[data-variance="Cost"][data-outcome="NeedsApproval"]')).toBeVisible();
    await tab(page, 'Cost');
    await shot(page, 'cl-13-cost-needs-approval');
    await tab(page, 'Readiness');
    await d.getByLabel('Approval explanation').fill('Machine and labour rates are being set up');
    await d.locator('[data-action="request-approval"]').click();
    await expect(d.locator('[data-section="open-request"][data-request-status="PendingApproval"]')).toBeVisible();

    // the production manager approves in the review dialog itself
    await signInAs(page, 'ProductionManager');
    await openReview(page, wo.id);
    await review(page).getByLabel('Decision comment').fill('Accepted for now');
    await review(page).locator('[data-action="approve-closure"]').click();
    await expect(review(page).locator('[data-closure-state="ApprovedWithVariance"]')).toBeVisible();

    await signInAs(page, 'Planner');
    await openReview(page, wo.id);
    await review(page).getByLabel('Closure remarks').fill('Closed with estimated cost');
    await review(page).locator('[data-action="confirm-close"]').click();
    await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${wo.id}`)).status).toBe('Closed');

    // H6: the planner asks to reopen; it stays closed until the production manager approves
    await page.goto(`/ppc/work-orders/${wo.id}`);
    await page.locator('[data-action="reopen"]').click();
    const r = page.getByRole('dialog', { name: 'Reopen work order' });
    await r.getByLabel('Reopen reason').fill('Receipt went to the wrong warehouse');
    await r.getByLabel('Reopen explanation').fill('Reverse the receipt and receive it again');
    await shot(page, 'cl-14-reopen-request');
    await r.locator('[data-action="confirm-reopen"]').click();
    await expect(r).toHaveCount(0);
    expect((await a.get(`/api/ppc/work-orders/${wo.id}`)).status).toBe('Closed');
    const reopen = (await a.get(`/api/ppc/work-orders/${wo.id}/closures`)).requests.find((q: { kind: string }) => q.kind === 'Reopen');

    await signInAs(page, 'ProductionManager');
    await page.goto('/ppc/work-orders/closure-approvals');
    await page.getByLabel('Request kind').selectOption('Reopen');
    const row = page.locator(`tr[data-request="${reopen.number}"]`);
    await row.getByLabel(`Comment on ${reopen.number}`).fill('Approved: correct the receipt');
    await row.locator('[data-action="approve"]').click();
    await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${wo.id}`)).status).toBe('Completed');

    // closed again: a second version; the first one, reopened, keeps its snapshot
    await signIn(page);
    a = await api(page);
    await settings(a, { approveCostVariance: false });
    await signInAs(page, 'Planner');
    await openReview(page, wo.id);
    await review(page).getByLabel('Closure remarks').fill('Second closing after the correction');
    await review(page).locator('[data-action="confirm-close"]').click();
    await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${wo.id}`)).status).toBe('Closed');
    await page.goto(`/ppc/work-orders/${wo.id}`);
    await page.locator('[data-action="closure-history"]').click();
    const h = page.getByRole('dialog', { name: 'Closure history' });
    await expect(h.locator('tr[data-closure="2"][data-status="Active"]')).toContainText(`after reopening ${reopen.number}`);
    await expect(h.locator('tr[data-closure="1"][data-status="Reopened"]')).toContainText('Receipt went to the wrong warehouse');
    await h.locator('tr[data-closure="1"] [data-action="view-snapshot"]').click();
    await expect(h.locator('[data-snapshot="intact"]')).toBeVisible();
    await expect(h.locator('[data-section="closure-snapshot"]')).toContainText('Snapshot of closure #1');
    for (const vp of VIEWPORTS) {
      await page.setViewportSize(vp);
      await shot(page, `cl-15-history-two-versions-${vp.width}x${vp.height}`);
    }
  } finally {
    await signIn(page);
    await settings(await api(page), DEFAULTS);
  }
});

test('closure settings are shown with their strict defaults and saved with validation', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  try {
    await settings(a, DEFAULTS);
    await page.goto('/ppc/manufacturing-settings');
    await expect(page.getByLabel('Require zero WIP before closing')).toBeChecked();
    await expect(page.getByLabel('Allow closure with production quantity variance')).not.toBeChecked();
    await expect(page.getByLabel('Require finished goods receipt before work order finish')).not.toBeChecked();
    await page.getByLabel('Cost variance tolerance %').fill('150');
    await expect(page.locator('[data-action="save-tolerances"]')).toBeDisabled();
    await page.getByLabel('Cost variance tolerance %').fill('2.5');
    await page.locator('[data-action="save-tolerances"]').click();
    await expect.poll(async () => (await a.get('/api/ppc/manufacturing-settings')).costVarianceTolerancePct).toBe(2.5);
    await shot(page, 'cl-16-manufacturing-settings');
  } finally {
    await settings(a, DEFAULTS);
  }
});
