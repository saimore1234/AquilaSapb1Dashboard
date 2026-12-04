import { expect, type Page } from '@playwright/test';

/** The access key printed by the demo host when it starts (run-e2e.ps1 passes it in). */
export const KEY = process.env.E2E_KEY ?? '';

export async function signIn(page: Page) {
  expect(KEY, 'E2E_KEY must be set to the access key printed by the demo host').not.toBe('');
  await page.goto(`/preview?key=${KEY}`);
  await page.waitForURL('**/ppc');
}

/** Signs in as one of the made-up company's planning roles (the preview issues that role's token and permissions). */
export async function signInAs(page: Page, role: 'Administrator' | 'MrpApprover' | 'Planner' | 'PurchaseManager' | 'Supervisor' | 'MrpViewer' | 'StoreManager' | 'ProductionManager' | 'Operator') {
  await page.goto(`/preview?key=${KEY}&role=${role}`);
  await page.waitForURL('**/ppc');
}

/** A sales order "submitted in SAP" (demo tables), then waited for until the automatic MRP service has planned it. */
export async function submitSalesOrder(page: Page, a: Api, lines: { itemCode: string; quantity: number; days?: number }[]) {
  const res = await page.request.post('/demo/sales-orders', { data: { customerCode: 'C2', customerName: 'Demo Perfumes', lines } });
  expect(res.ok(), await res.text()).toBeTruthy();
  const so = (await res.json()).data as { docEntry: number; docNum: number };
  await expect.poll(async () => (await a.get(`/api/ppc/mrp-runs?search=${so.docNum}`)).items.length, { timeout: 45_000 }).toBe(1);
  return { ...so, mrp: (await a.get(`/api/ppc/mrp-runs?search=${so.docNum}`)).items[0] };
}

/** A short code that is different on every run, because the made-up company keeps its records while the host runs. */
export const unique = () => Date.now().toString(36).slice(-5).toUpperCase() + Math.floor(Math.random() * 90 + 10);

/** Calls the same API the screens use, with the signed-in token. Used only to prepare data or to check what the screens saved. */
export async function api(page: Page) {
  const token = await page.evaluate(() => localStorage.getItem('sapb1_token'));
  const headers = { Authorization: `Bearer ${token}` };
  const call = async (method: string, path: string, body?: unknown) => {
    const res = await page.request.fetch(path, { method, headers, data: body as never });
    const text = await res.text();
    if (!res.ok()) throw new Error(`${method} ${path} -> ${res.status()} ${text}`);
    return text ? JSON.parse(text).data : null;
  };
  return {
    get: (path: string) => call('GET', path),
    post: (path: string, body: unknown) => call('POST', path, body),
    put: (path: string, body: unknown) => call('PUT', path, body),
    del: (path: string) => call('DELETE', path),
    headers
  };
}

export type Api = Awaited<ReturnType<typeof api>>;

/** One workstation and one operation that uses it. */
export async function makeOperation(a: Api, code: string, name: string, setup = 5, run = 2) {
  const station = await a.post('/api/ppc/workstations', { code: `WS-${code}`, name: `${name} station`, workingHours: 8, costRatePerHour: 60 });
  const op = await a.post('/api/ppc/operations', { code: `OP-${code}`, name, setupTime: setup, runTime: run, timeUnit: 'Minutes', defaultWorkstationId: station.id });
  return { station, op };
}

/** Picks a result of a searchable item field. */
export async function pickItem(page: Page, label: string, code: string) {
  const box = page.getByRole('textbox', { name: label, exact: true });
  await box.fill(code);
  await page.getByRole('listbox', { name: `${label} results` }).getByRole('button', { name: new RegExp(`^${code}\\b`) }).first().click();
}

/** Retires every active portal BOM of an item, so a test starts from a known state (the made-up company keeps records between runs). */
export async function retireBoms(a: Api, itemCode: string) {
  const list = await a.get(`/api/ppc/bom?source=Portal&status=Active&search=${itemCode}&pageSize=100`);
  for (const b of list.items.filter((x: { itemCode: string }) => x.itemCode === itemCode)) {
    const doc = await a.get(`/api/ppc/bom/portal/${b.id}`);
    await a.put(`/api/ppc/bom/portal/${b.id}/status`, { to: 'Inactive', version: doc.version });
  }
}

/** An active portal BOM for TRADE: cut (step 10) then assemble (step 20); RM1 belongs to step 20. Earlier BOMs of TRADE are retired first. */
export async function tradeBom(a: Api, sfx: string) {
  await retireBoms(a, 'TRADE');
  const cut = await makeOperation(a, `C${sfx}`, `Cut ${sfx}`, 10, 1);
  const asm = await makeOperation(a, `A${sfx}`, `Assemble ${sfx}`, 5, 3);
  const bom = await a.post('/api/ppc/bom', {
    itemCode: 'TRADE', quantity: 1, multiLevel: false, version: 0,
    lines: [{ itemCode: 'RM1', quantity: 1, scrapPercent: 0, rate: 2, operationSeq: 20 }, { itemCode: 'RM2', quantity: 1, scrapPercent: 0, rate: 1 }],
    operations: [
      { sequence: 10, operationId: cut.op.id, workstationId: cut.station.id, setupMinutes: 10, runMinutes: 1, batchSize: 1, hourRate: 30, mandatory: true, qualityCheck: false, instructions: 'Follow the drawing' },
      { sequence: 20, operationId: asm.op.id, workstationId: asm.station.id, setupMinutes: 5, runMinutes: 3, batchSize: 1, hourRate: 60, mandatory: true, qualityCheck: false, dependsOnSeq: 10, instructions: 'Torque to spec' }
    ]
  });
  await a.put(`/api/ppc/bom/portal/${bom.id}/status`, { to: 'Active', version: bom.version });
  return { cut, asm, bom };
}

/** A work order for TRADE from that BOM, released unless said otherwise. */
export async function workOrder(a: Api, o: { mode: 'JobCard' | 'Direct'; quantity: number; release?: boolean }) {
  const order = await a.post('/api/ppc/work-orders', { itemCode: 'TRADE', quantity: o.quantity, executionMode: o.mode, warehouse: 'W1', sourceWarehouse: 'W1', wipWarehouse: 'W2', scrapWarehouse: 'W2', version: 0 });
  return o.release === false ? order : await a.put(`/api/ppc/work-orders/${order.id}/status`, { to: 'Released', version: order.version, generateCards: false });
}

/** Reverses every live movement of a work order, newest first, so the stock the test held is free again for the next run. */
export async function releaseStock(a: Api, orderId: number) {
  const view = await a.get(`/api/ppc/work-orders/${orderId}/materials`);
  for (const m of view.movements.filter((x: { status: string }) => x.status === 'Posted').sort((x: { id: number }, y: { id: number }) => y.id - x.id))
    await a.post(`/api/ppc/work-orders/${orderId}/movements/${m.id}/reverse`, { reason: 'Test clean-up' });
}
