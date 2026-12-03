import { expect, test } from '@playwright/test';
import { api, signIn, signInAs, submitSalesOrder } from './helpers';

// One sales order, five planning roles in their own sessions: what each sees, and what the server refuses.
test('each planning role sees and may do only its own part of MRP and PPC', async ({ page }) => {
  test.setTimeout(150_000);
  await signIn(page);
  const admin = await api(page);
  const so = await submitSalesOrder(page, admin, [{ itemCode: 'DEMO-ROSE', quantity: 150, days: 35 }, { itemCode: 'DEMO-DRUM', quantity: 20, days: 35 }]);
  const id = so.mrp.id;
  const decision = page.locator('[data-section="mrp-decision"]');

  // ---- MRP viewer: reads; no edit, recalculate or approve, on screen or on the server
  await signInAs(page, 'MrpViewer');
  await page.goto(`/ppc/mrp-runs/${id}`);
  await expect(page.getByRole('heading', { name: new RegExp(`SO ${so.docNum}`) })).toBeVisible();
  await expect(decision.getByRole('button', { name: 'Approve MRP' })).toHaveCount(0);
  await expect(decision.getByRole('button', { name: 'Recalculate' })).toHaveCount(0);
  await page.getByRole('tab', { name: /Production Requirements/ }).click();
  await expect(page.locator('[data-table="production"] button', { hasText: 'Edit' })).toHaveCount(0);
  const viewer = await api(page);
  await expect(viewer.put(`/api/ppc/mrp-runs/${id}/status?to=Approved`, { version: so.mrp.version })).rejects.toThrow(/403/);
  await page.goto('/ppc/item-planning');
  await expect(page.locator('[data-table="item-planning"] button')).toHaveCount(0);

  // ---- production planner: may recalculate, may not approve
  await signInAs(page, 'Planner');
  await page.goto(`/ppc/mrp-runs/${id}`);
  await expect(decision.getByRole('button', { name: 'Recalculate' })).toBeVisible();
  await expect(decision.getByRole('button', { name: 'Approve MRP' })).toHaveCount(0);
  await expect(decision).toContainText('Only users with the MRP approve permission');
  const planner = await api(page);
  const current = await planner.get(`/api/ppc/mrp-runs/${id}`);
  await expect(planner.put(`/api/ppc/mrp-runs/${id}/status?to=Approved`, { version: current.doc.version })).rejects.toThrow(/403/);

  // ---- MRP approver: approves in the browser
  await signInAs(page, 'MrpApprover');
  await page.goto(`/ppc/mrp-runs/${id}`);
  page.once('dialog', (d) => d.accept('Approved by the approver'));
  await decision.getByRole('button', { name: 'Approve MRP' }).click();
  await expect(decision.locator('[data-decision]')).toContainText('MrpApprover');
  const approver = await api(page);
  const handed = (await approver.get(`/api/ppc/mrp-runs/${id}`)).handoff;
  const wo = handed.workOrders.find((w: { itemCode: string }) => w.itemCode === 'DEMO-ROSE');
  expect(wo).toBeTruthy();

  // ---- purchase manager: works the purchase proposals; cannot start production or decide MRP
  await signInAs(page, 'PurchaseManager');
  await page.goto('/ppc/proposals');
  await expect(page.getByRole('button', { name: 'Mark handled' }).first()).toBeVisible();
  await page.goto(`/ppc/mrp-runs/${id}`);
  await expect(decision.getByRole('button')).toHaveCount(0);
  await page.goto(`/ppc/work-orders/${wo.id}`);
  await expect(page.locator('[data-section="mrp-link"]')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Release', exact: true })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Confirm schedule' })).toHaveCount(0);
  const buyer = await api(page);
  const order = await buyer.get(`/api/ppc/work-orders/${wo.id}`);
  await expect(buyer.put(`/api/ppc/work-orders/${wo.id}/status`, { to: 'Released', version: order.version })).rejects.toThrow(/403/);

  // ---- production supervisor: executes the approved work order; cannot change the MRP or its approved quantity
  await signInAs(page, 'Supervisor');
  await page.goto(`/ppc/mrp-runs/${id}`);
  await expect(decision.getByRole('button')).toHaveCount(0);
  await page.goto(`/ppc/work-orders/${wo.id}`);
  await expect(page.locator('[data-section="mrp-link"]').getByRole('button', { name: 'Request MRP revision' })).toHaveCount(0);
  const supervisor = await api(page);
  const before = await supervisor.get(`/api/ppc/work-orders/${wo.id}`);
  await expect(supervisor.put(`/api/ppc/work-orders/${wo.id}`, { planId: before.planId, planLineId: before.planLineId, quantity: before.quantity + 1, executionMode: before.executionMode, version: before.version })).rejects.toThrow(/409.*revision/);
  page.once('dialog', (d) => d.accept());
  await page.getByRole('button', { name: 'Release', exact: true }).click();
  await expect.poll(async () => (await supervisor.get(`/api/ppc/work-orders/${wo.id}`)).status).toBe('Released');
});
