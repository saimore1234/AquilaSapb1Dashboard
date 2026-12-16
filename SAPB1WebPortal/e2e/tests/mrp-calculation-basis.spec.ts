import { expect, test } from '@playwright/test';
import { api, signIn } from './helpers';

// MRP calculation basis: two mutually exclusive options; saved with the version; switching makes a new version; Mode B disables Include Forecast.
// Made-up data; nothing is sent to SAP.
test('the MRP calculation basis is chosen, saved with the version, and a switch makes a new version', async ({ page }) => {
  test.setTimeout(120_000);
  const problems: string[] = [];
  page.on('console', (m) => { if (m.type() === 'error') problems.push(m.text()); });
  page.on('pageerror', (e) => problems.push(String(e)));

  await signIn(page);
  const a = await api(page);

  const res = await page.request.post('/demo/sales-orders', { data: { customerCode: 'C3', customerName: 'Demo Aromatics', lines: [{ itemCode: 'DEMO-DRUM', quantity: 1, days: 30 }] } });
  expect(res.ok(), await res.text()).toBeTruthy();
  const so = (await res.json()).data as { docEntry: number; docNum: number };
  await expect.poll(async () => (await a.get(`/api/ppc/mrp-runs?search=${so.docNum}`)).items.length, { timeout: 40_000 }).toBe(1);
  const doc = (await a.get(`/api/ppc/mrp-runs?search=${so.docNum}`)).items[0];

  await page.goto(`/ppc/mrp-runs/${doc.id}`);
  await expect(page.getByRole('heading', { name: new RegExp(`SO ${so.docNum}`) })).toBeVisible();

  // no basis chosen: the original behaviour is the default
  await expect(page.locator('[data-calculation-basis]')).toContainText(/default|not set|Original|Safety/i);

  // the recalculation panel: two options, mutually exclusive
  await page.getByRole('button', { name: 'Recalculate' }).click();
  const panel = page.locator('[data-section="recalculate-panel"]');
  await expect(panel).toBeVisible();
  await expect(panel.getByText('MRP Calculation Basis')).toBeVisible();
  const safety = panel.getByRole('checkbox', { name: /Consider Safety Stock/ });
  const salesOnly = panel.getByRole('checkbox', { name: /Consider Only Sales Order Demand/ });
  await safety.check();
  await expect(salesOnly).not.toBeChecked();
  await salesOnly.check();
  await expect(safety).not.toBeChecked();
  await expect(salesOnly).toBeChecked();

  await panel.getByRole('button', { name: 'Recalculate now' }).click();
  await expect(page.getByLabel('MRP version')).toHaveValue('2');
  await expect(page.locator('[data-calculation-basis]')).toContainText(/Sales Order Demand/i);

  // persistence after a refresh, and the Versions tab keeps both versions with their basis
  await page.reload();
  await expect(page.locator('[data-calculation-basis]')).toContainText(/Sales Order Demand/i);
  await page.getByRole('tab', { name: 'Versions' }).click();
  await expect(page.locator('[data-table="versions"] tbody tr')).toHaveCount(2);
  await expect(page.locator('[data-table="versions"] [data-basis]').first()).toBeVisible();

  const after = await a.get(`/api/ppc/mrp-runs/${doc.id}`);
  expect(after.versions.find((v: { versionNo: number }) => v.versionNo === 2).calculationBasis).toBe('SalesOrderOnly');
  expect(after.versions.find((v: { versionNo: number }) => v.versionNo === 1).calculationBasis ?? null).toBeNull();

  // the planning screen: a full-width section with two cards, below the filters and above the demand table
  await page.goto('/ppc/demand');
  const section = page.locator('[data-section="calculation-basis"]');
  const cards = section.locator('label');
  const modeA = section.getByRole('checkbox', { name: 'Consider Safety Stock / Minimum Stock' });
  const modeB = section.getByRole('checkbox', { name: 'Consider Only Sales Order Demand' });
  const forecast = page.getByRole('checkbox', { name: /Include Forecast/i });
  await expect(section).toContainText('Select how material requirements should be calculated.');
  await expect(modeA).not.toBeChecked();
  await expect(modeB).not.toBeChecked();

  // the whole card is clickable (here: its description), and the keyboard works
  await section.getByText('Calculate only the uncovered Sales Order demand').click();
  await expect(modeB).toBeChecked();
  await expect(forecast).toBeDisabled();
  await modeA.focus();
  await page.keyboard.press('Space');
  await expect(modeA).toBeChecked();
  await expect(modeB).not.toBeChecked();
  await expect(forecast).toBeEnabled();

  // desktop, desktop at 125% zoom (the same pixels hold 1/1.25 of the CSS width) and a phone: nothing clipped, no sideways scrolling
  for (const [name, width, height, sideBySide] of [['100', 1920, 1000, true], ['125', 1536, 800, true], ['laptop-125', 1024, 640, true], ['mobile', 390, 844, false]] as const) {
    await page.setViewportSize({ width, height });
    if (!sideBySide) { await page.reload(); await modeA.check(); }   // a phone loads with the navigation closed
    await expect(cards).toHaveCount(2);
    const [first, second] = [(await cards.nth(0).boundingBox())!, (await cards.nth(1).boundingBox())!];
    if (sideBySide) {
      expect(second.y, name).toBeCloseTo(first.y, 0);
      expect(second.width, name).toBeCloseTo(first.width, 0);
    } else expect(second.y, name).toBeGreaterThan(first.y + first.height - 1);
    expect(await section.evaluate((el) => [el, ...el.querySelectorAll('*')].filter((n) => n.clientWidth > 0 && n.scrollWidth > n.clientWidth + 1).length), name).toBe(0);
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth), name).toBeLessThanOrEqual(0);
    await page.screenshot({ path: `${process.env.SHOTS ?? 'test-results'}/mrp-basis-${name}.png` });
  }

  // a second click clears the choice: back to the default behaviour
  await modeA.click();
  await expect(modeA).not.toBeChecked();
  await expect(modeB).not.toBeChecked();

  // the demo data is shared by all specs: this order must not stay open and change what a later one finds short
  expect((await page.request.post(`/demo/sales-orders/${so.docEntry}/cancel`)).ok()).toBeTruthy();

  expect(problems.filter((p) => !/favicon|404/i.test(p))).toEqual([]);
});
