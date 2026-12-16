// Screenshots for the manual: MRP menu, MRP (Material Planning) with Include Forecast, and Series Creation.
// node shots-mrp-series.mjs <access key> <output folder>      (the demo host must be running on 127.0.0.1:5098)
import { chromium } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';

const [key, out] = [process.argv[2], process.argv[3]];
mkdirSync(out, { recursive: true });
const base = 'http://127.0.0.1:5098';
const browser = await chromium.launch({ channel: 'msedge' });
const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
await page.goto(`${base}/preview?key=${key}`);
await page.waitForURL('**/ppc');
const shot = async (name) => { await page.waitForTimeout(600); await page.screenshot({ path: join(out, `${name}.png`) }); console.log('saved', name); };

// SAP series are not in the made-up company: a typical SAP list is shown instead (the screen reads it from the real endpoint in production)
await page.route('**/api/admin/series/sap/**', (r) => r.fulfill({ json: { success: true, data: {
  docType: { code: 'purchase.orders', label: 'Purchase Order', group: 'Purchase', source: 'SAP', selectable: true, configurable: false },
  series: [
    { objectCode: '22', series: 7, seriesName: 'PO-2026', prefix: 'PO', initialNum: 1, nextNumber: 41, lastNum: 0, numSize: 0, locked: false, isManual: false, isDefault: true, selectable: true, preview: 'PO41' },
    { objectCode: '22', series: 9, seriesName: 'PO-IMPORT', prefix: 'IMP', initialNum: 1, nextNumber: 5, lastNum: 0, numSize: 0, locked: false, isManual: false, isDefault: false, selectable: true, preview: 'IMP5' },
    { objectCode: '22', series: 3, seriesName: 'PO-2024', prefix: 'PO', initialNum: 1, nextNumber: 880, lastNum: 0, numSize: 0, locked: true, isManual: false, isDefault: false, selectable: false, preview: 'PO880' }],
  capability: 'Read and select only. SAP owns these series: creating, editing, locking or changing the default is done in SAP Business One (Administration > System Initialization > Document Numbering). The portal never writes to SAP numbering.' } } }));
await page.route('**/api/series/for-document/purchase/orders', (r) => r.fulfill({ json: { success: true, data: { docType: 'purchase.orders', defaultSeries: 7, canChoose: true, series: [
  { objectCode: '22', series: 7, seriesName: 'PO-2026', nextNumber: 41, preview: 'PO41', selectable: true, isDefault: true },
  { objectCode: '22', series: 9, seriesName: 'PO-IMPORT', nextNumber: 5, preview: 'IMP5', selectable: true, isDefault: false }] } } }));

await page.goto(`${base}/ppc/demand`);
await page.waitForLoadState('networkidle');
await shot('mrp-levels-01-menu');
await page.getByRole('checkbox', { name: 'Include Forecast' }).check();
await shot('mrp-levels-02-planning-forecast');

await page.goto(`${base}/administration/series`);
await page.waitForLoadState('networkidle');
await shot('series-01-sap');
await page.getByRole('tab', { name: 'Portal series' }).click();
const a = await page.evaluate(() => localStorage.getItem('sapb1_token'));
for (const [code, name, prefix, dflt] of [['BOM26', 'BOM 2026-27', 'BOM', true], ['BOMX', 'BOM export', 'EXP', false]]) {
  await page.request.post(`${base}/api/admin/series/portal`, { headers: { Authorization: `Bearer ${a}` }, data: { docType: 'portal.bom', seriesCode: `${code}${Date.now().toString(36).slice(-3).toUpperCase()}`, seriesName: name, prefix, separator: '-', startNumber: 1, numberLength: 6, financialYear: '2026-27', isDefault: dflt, version: 0 } });
}
await page.reload(); await page.waitForLoadState('networkidle');
await page.getByRole('tab', { name: 'Portal series' }).click();
await shot('series-02-portal');
await page.getByRole('button', { name: 'New series' }).click();
await page.getByLabel('Series code').fill('BOM27');
await page.getByLabel('Series name').fill('BOM 2027-28');
await page.getByLabel('Prefix').fill('BOM27');
await page.getByLabel('Financial year').fill('2027-28');
await shot('series-03-new');
await page.goto(`${base}/purchase/orders/new`);
await page.waitForLoadState('networkidle');
await shot('series-04-document-form');
await browser.close();
