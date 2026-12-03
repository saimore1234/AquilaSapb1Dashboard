// Visual check: opens the main manufacturing screens in Edge and saves full-page screenshots to %TEMP%\aquila-shots.
// node shots.mjs <access key>      (the demo host must be running on 127.0.0.1:5098)
import { chromium } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';

const key = process.argv[2];
const base = 'http://127.0.0.1:5098';
const out = join(process.env.TEMP ?? '.', 'aquila-shots');
mkdirSync(out, { recursive: true });
const browser = await chromium.launch({ channel: 'msedge' });
const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
await page.goto(`${base}/preview?key=${key}`);
await page.waitForURL('**/ppc');
const token = await page.evaluate(() => localStorage.getItem('sapb1_token'));
const get = async (p) => (await (await page.request.get(base + p, { headers: { Authorization: `Bearer ${token}` } })).json()).data;

const boms = await get('/api/ppc/bom?status=Active&page=1&pageSize=5');
const bom = boms.items.find((b) => b.source === 'Portal');
const cards = await get('/api/ppc/job-cards?page=1&pageSize=5');
const runs = await get('/api/ppc/mrp-runs?page=1&pageSize=5');
const run = runs.items[0];
const shots = [
  ['bom-list', '/ppc/bom'],
  ...(bom ? [['bom-detail', `/ppc/bom/portal/${bom.id}`, async () => { await page.getByRole('button', { name: /^Create/ }).click(); }],
    ['wo-from-bom', `/ppc/work-orders/new?bomSource=Portal&bomRef=${bom.code}&bomVersion=${bom.versionNo}&itemCode=${bom.itemCode}`, async () => { await page.getByLabel('Quantity', { exact: true }).fill('12'); }]] : []),
  ...(cards.items.length ? [['job-card', `/ppc/job-cards/${cards.items[0].id}`], ['job-card-mobile', `/ppc/job-cards/${cards.items[0].id}`, null, { width: 390, height: 844 }]] : []),
  ['mrp-dashboard', '/ppc/mrp-workspace'],
  ...(run ? [['mrp-preview', `/ppc/mrp-runs/${run.id}`], ['mrp-production', `/ppc/mrp-runs/${run.id}`, async () => { await page.getByRole('tab', { name: /Production Requirements/ }).click(); }],
    ['mrp-tree', `/ppc/mrp-runs/${run.id}`, async () => { await page.getByRole('tab', { name: 'BOM Explosion' }).click(); }]] : []),
  ['item-planning', '/ppc/item-planning'],
  ['dashboard', '/ppc/production'],
  ['reports', '/ppc/reports?report=work-orders']
];
for (const [name, path, act, size] of shots) {
  await page.setViewportSize(size ?? { width: 1440, height: 900 });
  await page.goto(base + path);
  await page.waitForLoadState('networkidle');
  if (act) await act();
  await page.waitForTimeout(500);
  await page.screenshot({ path: join(out, `${name}.png`), fullPage: true });
  console.log('saved', name);
}
await browser.close();
