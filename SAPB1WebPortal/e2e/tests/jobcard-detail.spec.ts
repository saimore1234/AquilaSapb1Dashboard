import { expect, test } from '@playwright/test';
import { api, signIn, tradeBom, unique, workOrder } from './helpers';

// The job card as its own document: open it from the work order, run it with the large buttons, read its real time log.
test('a job card opens as a shop-floor document and records start, pause, resume, report and complete', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());
  const order = await workOrder(a, { mode: 'JobCard', quantity: 4 });
  const made = await a.post(`/api/ppc/work-orders/${order.id}/job-cards/generate`, { version: order.version });
  const [first, second] = made.jobCards.sort((x: { sequence: number }, y: { sequence: number }) => x.sequence - y.sequence);

  // step 20 says why it cannot start yet
  await page.goto(`/ppc/job-cards/${second.id}`);
  await expect(page.getByRole('heading', { name: second.number })).toBeVisible();
  await expect(page.locator('[data-section="blocked"]')).toContainText('cannot start before step 10');

  // open step 10 from the work order's job card list
  await page.goto(`/ppc/work-orders/${order.id}?tab=${encodeURIComponent('Job Cards')}`);
  await page.getByRole('link', { name: first.number }).click();
  await expect(page).toHaveURL(new RegExp(`/ppc/job-cards/${first.id}$`));
  await expect(page.getByRole('navigation', { name: 'Breadcrumb' })).toContainText(order.number);
  await expect(page.getByRole('heading', { name: first.number })).toBeVisible();
  // a generated card has no operator yet: Release waits for one
  await expect(page.getByRole('button', { name: 'Release' })).toBeDisabled();
  await page.getByRole('button', { name: 'Assign operator' }).click();
  await page.getByLabel('Edit operator').selectOption('ravi');
  await page.getByRole('button', { name: 'Save', exact: true }).click();
  await page.getByRole('button', { name: 'Release' }).click();
  await page.getByRole('button', { name: 'Start' }).click();
  await expect(page.getByText('In progress').first()).toBeVisible();
  await expect(page.locator('[data-timer]')).not.toHaveText('00:00:00', { timeout: 5000 });   // the clock runs

  // pausing asks for the reason in its own dialog
  await page.getByRole('button', { name: 'Pause' }).click();
  const pause = page.locator('[data-dialog="pause"]');
  await pause.getByLabel('Pause reason').fill('Machine jam');
  await pause.getByRole('button', { name: 'Pause', exact: true }).click();
  await expect(page.getByText('Paused: Machine jam.')).toBeVisible();
  await page.getByRole('button', { name: 'Resume' }).click();

  await page.getByRole('button', { name: 'Report production' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByLabel('Good quantity').fill('3');
  await dialog.getByLabel('Rejected quantity').fill('1');
  await dialog.getByLabel('Operator').selectOption('ravi');
  await dialog.getByRole('button', { name: 'Report', exact: true }).click();
  await expect(page.locator('[data-qty="Completed"]')).toHaveText('3');
  await expect(page.locator('[data-qty="Rejected"]')).toHaveText('1');
  await expect(page.locator('[data-qty="Pending"]')).toHaveText('0');

  // everything is reported: the completion form completes the card with nothing more to add
  await page.getByRole('button', { name: 'Complete' }).click();
  await page.locator('[data-dialog="complete"]').getByRole('button', { name: 'Complete job card' }).click();
  await expect(page.getByText('Completed', { exact: true }).first()).toBeVisible();

  // time log: work, downtime with the reason, work; and the tabs show the order's data
  await page.getByRole('tab', { name: 'Time Logs' }).click();
  await expect(page.locator('[data-table="time-logs"] tbody tr')).toHaveCount(3);
  await expect(page.locator('[data-table="time-logs"] tr[data-log="Downtime"]')).toContainText('Machine jam');
  await page.getByRole('tab', { name: 'Material Requirements' }).click();
  await expect(page.locator('[data-table="requirements"]')).toBeVisible();
  await page.getByRole('tab', { name: 'Overview' }).click();
  await expect(page.getByText('Follow the drawing')).toBeVisible();   // the instruction from the BOM operation

  const logs = await a.get(`/api/ppc/job-cards/${first.id}/time-logs`);
  expect(logs.map((l: { kind: string }) => l.kind)).toEqual(['Work', 'Downtime', 'Work']);
  // step 20 is now free to start
  await page.goto(`/ppc/job-cards/${second.id}`);
  await expect(page.locator('[data-section="blocked"]')).toHaveCount(0);
});
