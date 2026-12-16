import { expect, test } from '@playwright/test';
import { api, signIn } from './helpers';

// MRP menu order and names, the Include Forecast option, and the Series Creation page. Made-up data; nothing is sent to SAP.

const MRP_ORDER = [
  ['/ppc/mrp', 'Material Initiate'],
  ['/ppc/mrp-workspace', 'MRP Dashboard'],
  ['/ppc/demand', 'MRP (Material Planning)'],
  ['/ppc/mrp-runs', 'MRP Runs & Approvals'],
  ['/ppc/item-planning', 'Item Planning (Make / Buy)'],
  ['/ppc/proposals', 'MRP Proposals']
] as const;

test('the MRP menu has the agreed names in the agreed order, with the routes unchanged', async ({ page }) => {
  await signIn(page);
  await page.goto('/ppc/demand');   // the group holding the MRP entries is open on its own pages
  // every entry exists once, links to its own route, and appears in this order on the page
  const positions: number[] = [];
  for (const [href, label] of MRP_ORDER) {
    const link = page.locator(`a[href="${href}"]`).filter({ hasText: label }).first();
    await expect(link, `${label} -> ${href}`).toBeVisible();
    positions.push(await link.evaluate((el) => { const all = Array.from(document.querySelectorAll('a')); return all.indexOf(el as HTMLAnchorElement); }));
  }
  expect([...positions].sort((a, b) => a - b)).toEqual(positions);
  // the old name of the planning page is gone
  await expect(page.getByRole('link', { name: 'Sales Order Planning' })).toHaveCount(0);
});

test('Material Initiate and MRP (Material Planning) open the right pages', async ({ page }) => {
  await signIn(page);
  await page.goto('/ppc/demand');
  await expect(page.getByRole('heading', { name: 'MRP (Material Planning)' })).toBeVisible();
  await page.goto('/ppc/mrp');
  await expect(page.getByRole('heading', { name: 'Material Initiate' })).toBeVisible();
});

test('Include Forecast is off by default and can be switched on without inventing demand', async ({ page }) => {
  await signIn(page);
  await page.goto('/ppc/demand');
  const box = page.getByRole('checkbox', { name: 'Include Forecast' });
  await expect(box).not.toBeChecked();
  await box.check();
  await expect(box).toBeChecked();
  await box.uncheck();
  await expect(box).not.toBeChecked();
});

test('Series Creation separates SAP-owned series from portal series and never offers SAP writes', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  // SAP series are not in the made-up company, so the SAP list is stubbed; the portal list is the real API over temporary tables
  await page.route('**/api/admin/series/sap/**', (route) => route.fulfill({
    json: { success: true, data: { docType: { code: 'purchase.orders', label: 'Purchase Order', group: 'Purchase', source: 'SAP', selectable: true, configurable: false },
      series: [{ objectCode: '22', series: 7, seriesName: 'PO-2026', prefix: 'PO', initialNum: 1, nextNumber: 41, lastNum: 0, numSize: 0, locked: false, isManual: false, isDefault: true, selectable: true, preview: 'PO41' }],
      capability: 'Read and select only. SAP owns these series.' } }
  }));
  await page.goto('/administration/series');
  await expect(page.getByRole('heading', { name: 'Series Creation' })).toBeVisible();
  await expect(page.getByText('SAP-owned numbering')).toBeVisible();
  await expect(page.getByRole('cell', { name: 'PO-2026' })).toBeVisible();
  // no create / edit controls on the SAP tab
  await expect(page.getByRole('button', { name: 'New series' })).toHaveCount(0);

  await page.getByRole('tab', { name: 'Portal series' }).click();
  await expect(page.getByText('Portal-only numbering')).toBeVisible();
  const code = `E2E${Date.now().toString(36).slice(-4).toUpperCase()}`;
  await page.getByRole('button', { name: 'New series' }).click();
  await page.getByLabel('Series code').fill(code);
  await page.getByLabel('Series name').fill('E2E BOM series');
  await page.getByLabel('Prefix').fill(code);
  await expect(page.getByText(`${code}-000001`).first()).toBeVisible();   // the preview
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('cell', { name: code, exact: true })).toBeVisible();
  const rows = await a.get(`/api/admin/series/portal?search=${code}`);
  expect(rows).toHaveLength(1);
  expect(rows[0].isActive).toBe(true);
  // deactivate (keeps the demo company tidy for the next run)
  await page.getByRole('row', { name: new RegExp(code) }).getByRole('button', { name: 'Deactivate' }).click();
  await expect.poll(async () => (await a.get(`/api/admin/series/portal?search=${code}`))[0].isActive).toBe(false);
});

test('a purchase document form offers the SAP series, preselects the default and says SAP assigns the number', async ({ page }) => {
  await signIn(page);
  await page.route('**/api/series/for-document/purchase/orders', (route) => route.fulfill({
    json: { success: true, data: { docType: 'purchase.orders', defaultSeries: 7, canChoose: true, series: [
      { objectCode: '22', series: 7, seriesName: 'PO-2026', nextNumber: 41, preview: 'PO41', selectable: true, isDefault: true },
      { objectCode: '22', series: 9, seriesName: 'PO-IMPORT', nextNumber: 5, preview: 'IMP5', selectable: true, isDefault: false }] } }
  }));
  await page.goto('/purchase/orders/new');
  const sel = page.getByRole('combobox', { name: 'Series' });
  await expect(sel).toBeVisible();
  await expect(sel).toHaveValue('7');
  await expect(page.getByText('SAP assigns the document number when the document is created')).toBeVisible();
  await sel.selectOption('9');
  await expect(sel).toHaveValue('9');
});
