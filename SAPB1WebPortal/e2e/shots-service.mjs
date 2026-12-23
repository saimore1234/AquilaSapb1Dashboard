// Visual check of the Service screens at 1440 / 820 / 390 px, light and dark, with sample data on.
// node shots-service.mjs <access key> [outDir]     (demo host on 127.0.0.1:5098)
import { chromium } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
const key = process.argv[2];
const base = 'http://127.0.0.1:5098';
const out = process.argv[3] ?? join(process.env.TEMP ?? '.', 'aquila-service-shots');
mkdirSync(out, { recursive: true });
const browser = await chromium.launch({ channel: 'msedge' });
const sizes = { desktop: { width: 1440, height: 900 }, tablet: { width: 820, height: 1100 }, mobile: { width: 390, height: 844 } };
const pages = ['', '/tickets', '/assignment', '/work-orders', '/amc', '/preventive', '/corrective', '/breakdowns', '/installation', '/equipment', '/customers', '/technicians', '/calendar', '/spares', '/pending-otp', '/sla', '/feedback', '/reports'];
const ctx = await browser.newContext({ viewport: sizes.desktop });
const page = await ctx.newPage();
await page.goto(`${base}/preview?key=${key}`);
await page.waitForURL('**/ppc');
const modes = (process.argv[4] ?? 'light,dark').split(',');
for (const mode of modes) {
  for (const [sname, size] of Object.entries(sizes)) {
    await page.setViewportSize(size);
    for (const p of pages) {
      await page.goto(`${base}/service${p}`);
      await page.waitForLoadState('networkidle');
      await page.evaluate(([m]) => { sessionStorage.setItem('service_sample_preview', '1'); document.documentElement.classList.toggle('dark', m === 'dark'); }, [mode]);
      await page.reload(); await page.waitForLoadState('networkidle');
      await page.evaluate(([m]) => document.documentElement.classList.toggle('dark', m === 'dark'), [mode]);
      await page.waitForTimeout(300);
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
      if (overflow > 0) console.log(`OVERFLOW ${overflow}px  ${mode} ${sname} /service${p}`);
      await page.screenshot({ path: join(out, `${mode}-${sname}-${p.replace('/', '') || 'tower'}.png`), fullPage: true });
    }
  }
}
await browser.close();
console.log('done', out);
