import { expect, test } from '@playwright/test';
import { api, signIn, submitSalesOrder, tradeBom, unique, workOrder } from './helpers';

// The calculation details shown to users come from the calculation the server recorded, with the figures it used:
// the MRP requirement, the work order costing and the scheduled operation. Made-up data; nothing is sent to SAP.

type Step = { label: string; formula: string; result: number };

test('MRP, costing and the Gantt drawer show the calculation the server recorded', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);

  // ---------------------------------------------------------------- MRP: each requirement keeps its netting and order policy steps
  // one drum only: the demo company keeps its stock for the whole run, and later specs need the free drums
  const so = await submitSalesOrder(page, a, [{ itemCode: 'DEMO-DRUM', quantity: 1, days: 30 }]);
  const preview = await a.get(`/api/ppc/mrp-runs/${so.mrp.id}`);
  const drum = preview.requirements.find((r: { itemCode: string }) => r.itemCode === 'DEMO-DRUM') as { lineNumber: number; net: number; calculation: Step[] };
  const net = drum.calculation.find((s) => s.label === 'Net requirement')!;
  expect(net.result).toBe(drum.net);
  expect(net.formula).toMatch(/^max\(0, /);

  await page.goto(`/ppc/mrp-runs/${so.mrp.id}`);
  await page.getByRole('tab', { name: 'Calculation Details' }).click();
  const req = page.locator(`[data-section="calculation"] [data-calc-requirement="DEMO-DRUM-${drum.lineNumber}"]`);
  await req.locator('summary').click();
  await expect(req.locator('[data-calc="requirement"] tr[data-step="Gross requirement"]')).toBeVisible();
  await expect(req.locator('[data-calc="requirement"] tr[data-step="Net requirement"] [data-formula]')).toHaveText(net.formula);

  // ---------------------------------------------------------------- work order costing: category totals with their formulas
  await tradeBom(a, unique());
  const order = await workOrder(a, { mode: 'Direct', quantity: 10, release: false });
  const cost = await a.get(`/api/ppc/work-orders/${order.id}/costing`) as { calculation: Step[]; notes: string[] };
  const machine = cost.calculation.find((s) => s.label === 'Planned machine')!;
  expect(machine.formula).toContain(' h × ');
  await page.goto(`/ppc/work-orders/${order.id}`);
  await page.getByRole('tab', { name: 'Costing' }).click();
  await page.getByText('Calculation details', { exact: true }).click();
  await expect(page.locator('[data-calc="costing"] tr[data-step="Planned machine"] [data-formula]')).toHaveText(machine.formula);

  // ---------------------------------------------------------------- Gantt: the operation's duration, efficiency and capacity
  const step = order.operations[1];   // step 20: setup 5 + 10 x 3 min = 35 min
  const detail = await a.get(`/api/ppc/scheduling/operations/${step.id}`) as { calculation: Step[] };
  expect(detail.calculation.length).toBeGreaterThan(0);
  const start = String(step.plannedStart).slice(0, 10);
  await page.goto(`/ppc/gantt-production?view=orders&scale=week&from=${start}`);
  await page.locator(`[data-op][data-wo="${order.number}"][data-seq="20"]`).click();
  const drawer = page.getByRole('dialog', { name: 'Operation details' });
  await drawer.getByRole('button', { name: 'Calculation Details' }).click();
  const panel = drawer.locator('[data-section="op-calculation"] [data-calc="operation"]');
  await expect(panel.locator('tr[data-step]')).toHaveCount(detail.calculation.length);
  await expect(panel).toContainText('35 min');
});
