import { expect, test } from '@playwright/test';
import { api, signIn, tradeBom, unique, workOrder } from './helpers';

// The work order as one place: list filters and export, the tabs, material readiness and a draft change, release with job cards,
// costing, related documents, history, and everything still there after a reload. Made-up data; nothing is sent to SAP.
test('a work order is reviewed, changed, released with its job cards and traced through its tabs', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());
  const order = await workOrder(a, { mode: 'JobCard', quantity: 6, release: false });

  // ---- the list: server-side filters and a CSV of what is filtered
  await page.goto('/ppc/work-orders');
  await page.getByLabel('Search work order or item').fill(order.number);
  const row = page.locator(`tr[data-wo="${order.number}"]`);
  await expect(row).toBeVisible();
  await expect(row).toContainText('Draft');
  await expect(page.locator('[data-table="work-orders"] tbody tr')).toHaveCount(1);
  const download = page.waitForEvent('download');
  await page.getByRole('button', { name: 'Export CSV' }).click();
  expect((await download).suggestedFilename()).toMatch(/^work-orders-\d{4}-\d{2}-\d{2}\.csv$/);
  await row.getByRole('link', { name: order.number }).click();

  // ---- BOM components: the saved BOM copy with readiness against SAP stock; a draft change is kept as an amendment
  await page.getByRole('tab', { name: 'BOM Components' }).click();
  const components = page.locator('[data-table="components"]');
  await expect(components.locator('tr[data-component="RM1"] [data-cell="required"]')).toHaveText('6');
  await expect(components.locator('tr[data-component="RM1"] [data-readiness]')).toBeVisible();
  page.once('dialog', (d) => d.accept('9'));
  await components.locator('tr[data-component="RM2"]').getByRole('button', { name: 'Change' }).click();
  await expect(components.locator('tr[data-component="RM2"] [data-cell="required"]')).toHaveText('9');
  await expect(page.locator('[data-table="amendments"] tbody tr').first()).toContainText('RM2');

  // ---- release and make the job cards in one step; nothing is made twice
  page.once('dialog', (d) => d.accept());
  await page.locator('[data-action="release"]').click();
  await expect(page.getByRole('tab', { name: 'Job Cards', selected: true })).toBeVisible();
  await expect(page.locator('tr[data-card^="JC-"]')).toHaveCount(2);
  await expect(page.locator('[data-action="release"]')).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Generate job cards for all operations' })).toHaveCount(0);
  const saved = await a.get(`/api/ppc/work-orders/${order.id}`);
  expect([saved.status, saved.jobCards.length]).toEqual(['Released', 2]);

  // ---- the other tabs show real records
  await page.getByRole('tab', { name: 'Operations & Routing' }).click();
  await expect(page.locator('[data-section="schedule"]')).toBeVisible();
  await page.getByRole('tab', { name: 'Material Consumption' }).click();
  await expect(page.locator('tr[data-material="RM2"]').first()).toBeVisible();
  await page.getByRole('tab', { name: 'Costing' }).click();
  const costing = page.locator('[data-panel="costing"]');
  await expect(costing.locator('[data-cost="Planned total"]')).toBeVisible();
  await expect(costing).toContainText('labour cost is not calculated');   // no labour rate on the workstation: unknown, not zero
  await page.getByRole('tab', { name: 'Connections' }).click();
  const links = page.locator('[data-panel="connections"]');
  await expect(links.locator('[data-connection="Job cards"]').getByRole('link', { name: saved.jobCards[0].number })).toBeVisible();
  await expect(links.locator('[data-connection="BOM"]').getByRole('link')).toHaveAttribute('href', /\/ppc\/bom\/portal\/\d+$/);
  await page.getByRole('tab', { name: 'Audit History' }).click();
  await expect(page.getByText('Material amended').first()).toBeVisible();

  // ---- a reload keeps the tab and the data
  await page.reload();
  await expect(page.getByRole('tab', { name: 'Audit History', selected: true })).toBeVisible();
  await page.getByRole('tab', { name: 'BOM Components' }).click();
  await expect(page.locator('[data-table="components"] tr[data-component="RM2"] [data-cell="required"]')).toHaveText('9');

  // ---- a manual work order is copied as a new draft
  page.once('dialog', (d) => d.accept());
  await page.getByRole('button', { name: 'Duplicate' }).click();
  await expect(page).not.toHaveURL(new RegExp(`/ppc/work-orders/${order.id}(\\?|$)`));
  await expect(page.locator('[data-section="mrp-link"]')).toHaveCount(0);
  const copyId = Number(new URL(page.url()).pathname.split('/').pop());
  const copy = await a.get(`/api/ppc/work-orders/${copyId}`);
  expect([copy.status, copy.quantity, copy.remarks]).toEqual(['Draft', 6, `Copy of ${order.number}`]);
});

// The Overview tab is never empty: it is built from the work order, its materials, cost and history, for every state, for MRP and manual orders.
test('the overview shows each work order, whatever its state and wherever it came from', async ({ page }) => {
  test.setTimeout(150_000);
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());
  const overview = page.locator('[data-panel="overview"]');
  const open = async (id: number) => { await page.goto(`/ppc/work-orders/${id}`); await expect(page.getByRole('tab', { name: 'Overview', selected: true })).toBeVisible(); };
  const fact = (k: string) => overview.locator(`[data-fact="${k}"]`);
  const report = (o: { id: number; operations: { id: number }[] }, step: number, good: number) =>
    a.post(`/api/ppc/work-orders/${o.id}/reports`, { requestKey: `e2e-${unique()}`, goodQty: good, rejectedQty: 0, operationRowId: o.operations[step].id, operatorName: 'ravi' });

  // draft, manual
  const draft = await workOrder(a, { mode: 'Direct', quantity: 8, release: false });
  await open(draft.id);
  await expect(overview.locator('[data-overview="header"]')).toContainText(draft.number);
  await expect(overview.locator('[data-overview="header"]')).toContainText('Draft');
  await expect(fact('planned')).toHaveText('8');
  await expect(fact('mrp')).toContainText('not from MRP');
  await expect(fact('ops-total')).toHaveText('2');
  await expect(fact('mat-total')).toHaveText('2');
  await expect(fact('cost-pm')).not.toHaveText('N/A');
  await expect(overview.locator('[data-table="activity"] li').first()).toContainText('Created');

  // released, then partially completed, then completed
  const order = await workOrder(a, { mode: 'Direct', quantity: 4 });
  await open(order.id);
  await expect(overview.locator('[data-overview="header"]')).toContainText('Released');
  await report(order, 0, 4);
  await report(order, 1, 2);
  await page.reload();
  await expect(overview.locator('[data-partial]')).toBeVisible();
  await expect(fact('completed')).toHaveText('2');
  await expect(fact('progress')).toHaveText('50%');
  await expect(fact('ops-done')).toHaveText('1');
  await expect(overview.locator('[data-table="activity"]')).toContainText('Production reported');
  await report(order, 1, 2);
  const done = await a.get(`/api/ppc/work-orders/${order.id}`);
  await a.put(`/api/ppc/work-orders/${order.id}/status`, { to: 'Completed', version: done.version });
  await page.reload();
  await expect(overview.locator('[data-overview="header"]')).toContainText('Completed');
  await expect(fact('progress')).toHaveText('100%');
  await expect(fact('actual-end')).not.toHaveText('—');

  // on hold and cancelled
  const held = await workOrder(a, { mode: 'Direct', quantity: 3 });
  await a.put(`/api/ppc/work-orders/${held.id}/status`, { to: 'OnHold', version: held.version });
  await open(held.id);
  await expect(overview.locator('[data-overview="header"]')).toContainText('On hold');
  const gone = await workOrder(a, { mode: 'Direct', quantity: 3, release: false });
  await a.put(`/api/ppc/work-orders/${gone.id}/status`, { to: 'Cancelled', version: gone.version, reason: 'Not needed' });
  await open(gone.id);
  await expect(overview.locator('[data-overview="header"]')).toContainText('Cancelled');

  // a work order made from MRP shows where it came from; the links open the other tabs
  const mrpOrders = (await a.get('/api/ppc/work-orders?pageSize=200')).items.filter((w: { mrpId: number | null }) => w.mrpId);
  if (mrpOrders.length > 0) {
    await open(mrpOrders[0].id);
    await expect(fact('mrp')).toContainText(mrpOrders[0].mrpNumber);
    await expect(fact('so')).toContainText('SO ');
  }
  await open(draft.id);
  await overview.locator('[data-overview="links"]').getByRole('button', { name: 'Costing' }).click();
  await expect(page.getByRole('tab', { name: 'Costing', selected: true })).toBeVisible();
  await expect(page.locator('[data-panel="costing"]')).toBeVisible();
});
