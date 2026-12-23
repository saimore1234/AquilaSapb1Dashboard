import { expect, test } from '@playwright/test';
import { signIn } from './helpers';

// The Service screens are a design preview: no data source, so nothing may look real until sample data is switched on.
test.describe('Service UI preview', () => {
  test.beforeEach(async ({ page }) => { await signIn(page); });

  test('shows no data until "Preview with sample data" is on, and the sample switch is honest', async ({ page }) => {
    await page.goto('/service/tickets');
    await expect(page.getByText('Design preview.')).toBeVisible();
    await expect(page.getByText('No tickets yet')).toBeVisible();
    await expect(page.getByText('TKT-0412')).toHaveCount(0);
    await page.getByLabel('Preview with sample data').check();
    await expect(page.getByRole('table', { name: 'Service tickets' })).toBeVisible();
    await page.getByLabel('Preview with sample data').uncheck();
    await expect(page.getByText('TKT-0412')).toHaveCount(0);
  });

  test('ticket drawer: opens with the keyboard, keeps focus inside, closes with Escape and returns focus', async ({ page }) => {
    await page.goto('/service/tickets');
    await page.getByLabel('Preview with sample data').check();
    const row = page.getByRole('row', { name: 'Open TKT-0412' });
    await row.focus();
    await page.keyboard.press('Enter');
    const drawer = page.getByRole('dialog');
    await expect(drawer).toBeVisible();
    await expect(drawer.getByRole('button', { name: 'Close', exact: true })).toBeFocused();
    for (let i = 0; i < 4; i++) { await page.keyboard.press('Tab'); await expect(drawer.locator(':focus')).toHaveCount(1); }
    await page.keyboard.press('Escape');
    await expect(drawer).toHaveCount(0);
    await expect(row).toBeFocused();
  });

  test('every attention row keeps its own severity colour', async ({ page }) => {
    await page.goto('/service');
    await page.getByLabel('Preview with sample data').check();
    const colours = await page.locator('section[aria-label="Needs your attention"] li').evaluateAll((ls) => ls.map((l) => getComputedStyle(l).borderLeftColor));
    expect(colours.length).toBeGreaterThan(3);
    expect(new Set(colours).size).toBeGreaterThan(1);
    expect(colours.filter((c) => c === 'rgb(228, 231, 236)')).toHaveLength(0);
  });

  test('maintenance calendar: empty by default, month and week grid with sample data, no horizontal overflow on a phone', async ({ page }) => {
    await page.goto('/service/calendar');
    await expect(page.getByText('No visits scheduled yet.')).toBeVisible();
    await expect(page.getByRole('button', { name: /^\d\d:\d\d / })).toHaveCount(0);
    await page.getByLabel('Preview with sample data').check();
    await expect(page.getByRole('button', { name: /^\d\d:\d\d / }).first()).toBeVisible();
    await page.getByRole('button', { name: 'Week', exact: true }).click();
    await expect(page.getByRole('button', { name: 'Week', exact: true })).toHaveAttribute('aria-pressed', 'true');
    await page.getByRole('button', { name: 'Next week' }).click();
    await page.getByRole('button', { name: 'Today' }).click();
    await page.setViewportSize({ width: 390, height: 844 });
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
  });

  test('dashboard filters tickets and preserves SLA and job status separately', async ({ page }) => {
    await page.goto('/service');
    await page.getByLabel('Preview with sample data').check();
    await page.getByRole('region', { name: 'Key figures' }).getByRole('link', { name: /SLA breached/ }).click();
    await expect(page.getByRole('row', { name: /^Open TKT/ })).toHaveCount(1);
    await page.getByRole('row', { name: 'Open TKT-0405' }).click();
    await expect(page.getByRole('dialog')).toContainText('Waiting for spare parts');
    await expect(page.getByRole('dialog')).toContainText('SLA breached');
    await page.keyboard.press('Escape');
    await page.getByRole('button', { name: 'Clear filters' }).click();
    await page.getByLabel('Priority', { exact: true }).selectOption('Critical');
    await expect(page.getByRole('row', { name: 'Open TKT-0412' })).toBeVisible();
  });

  test('daily workload links to one site visit with separate asset outcomes', async ({ page }) => {
    await page.goto('/service');
    await page.getByLabel('Preview with sample data').check();
    const days = page.getByRole('group', { name: /Choose a day/ }).getByRole('button');
    await days.nth(1).click();
    await expect(page.getByRole('region', { name: 'Daily visits' })).toContainText('2 visits');
    await days.first().click();
    await page.getByRole('link', { name: /Water purifiers/ }).click();
    const drawer = page.getByRole('dialog');
    await expect(drawer).toContainText('SR-NER-0004');
    await expect(drawer.getByRole('article')).toHaveCount(3);
    await expect(drawer).toContainText('Flat 306');
    await expect(drawer).toContainText('Follow-up');
    await page.keyboard.press('Escape');
    await expect(page.getByText('6 asset services')).toBeVisible();
    await page.getByRole('button', { name: 'Show overdue visits' }).click();
    await expect(page.getByText('3 visits', { exact: true })).toBeVisible();
  });
});
