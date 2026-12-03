// Visual check of the work order Overview in a fresh preview: approves made-up MRPs until work orders exist, releases WO 2, screenshots both.
// node shots-overview.mjs <access key>
import { chromium } from '@playwright/test';
import { join } from 'node:path';
import { mkdirSync } from 'node:fs';

const key = process.argv[2];
const base = 'http://127.0.0.1:5098';
const out = join(process.env.TEMP ?? '.', 'aquila-shots');
mkdirSync(out, { recursive: true });
const browser = await chromium.launch({ channel: 'msedge' });
const page = await browser.newPage({ viewport: { width: 1440, height: 1000 } });
await page.goto(`${base}/preview?key=${key}`);
await page.waitForURL('**/ppc');
const token = await page.evaluate(() => localStorage.getItem('sapb1_token'));
const headers = { Authorization: `Bearer ${token}` };
const get = async (p) => (await (await page.request.get(base + p, { headers })).json()).data;
const put = async (p, data) => (await (await page.request.put(base + p, { headers, data })).json());

for (let i = 0; i < 20 && (await get('/api/ppc/mrp-runs?status=PendingReview')).items.length === 0; i++) await page.waitForTimeout(1000);
for (const doc of (await get('/api/ppc/mrp-runs?status=PendingReview')).items) {
  if ((await get('/api/ppc/work-orders?pageSize=5')).items.length >= 2) break;
  const r = await put(`/api/ppc/mrp-runs/${doc.id}/status?to=Approved`, { version: doc.version, comment: 'visual check' });
  console.log('approve', doc.number, r.success ? 'ok' : r.message);
}
const orders = (await get('/api/ppc/work-orders?pageSize=50')).items.sort((x, y) => x.id - y.id);
console.log('work orders', orders.map((o) => `${o.number}:${o.status}`).join(' '));
if (orders[1]) console.log('release', (await put(`/api/ppc/work-orders/${orders[1].id}/status`, { to: 'Released', version: orders[1].version })).success);
for (const o of orders.slice(0, 2)) {
  await page.goto(`${base}/ppc/work-orders/${o.id}`);
  await page.locator('[data-panel="overview"]').waitFor();
  await page.waitForLoadState('networkidle');
  await page.screenshot({ path: join(out, `overview-${o.number}.png`), fullPage: true });
  console.log('saved', o.number);
}
await browser.close();
