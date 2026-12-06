import { expect, test } from '@playwright/test';
import { api, signIn, tradeBom, unique, workOrder } from './helpers';

// Manual job cards, sequence readiness, start / pause / resume / report / complete, all through the screens.
test('manual job cards follow the operation sequence and record real time', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());
  const order = await workOrder(a, { mode: 'JobCard', quantity: 6 });
  const [step10, step20] = order.operations;

  await page.goto(`/ppc/work-orders/${order.id}?tab=${encodeURIComponent('Job Cards')}`);
  await expect(page.getByRole('heading', { name: order.number })).toBeVisible();

  // readiness: the first step is ready, the second waits and says why
  const readiness = page.locator('[data-table="readiness"]');
  await expect(readiness.locator('[data-readiness="10"]')).toContainText('Ready');
  await expect(readiness.locator('[data-readiness="20"]')).toContainText('Waiting');
  await expect(readiness.locator('[data-readiness="20"]')).toContainText('Waiting for step 10');

  // manual card for step 10: schedule and instructions come from the BOM operation, the operator is chosen, and it is released at once
  const form = page.getByRole('form', { name: 'New job card' });
  await form.getByLabel('Operation', { exact: true }).selectOption(String(step10.id));
  await expect(form.getByLabel('Job card quantity')).toHaveValue('6');
  await expect(form.getByLabel('Job card instructions')).toHaveValue('Follow the drawing');
  await expect(form.getByLabel('Job card planned start')).not.toHaveValue('');
  await form.getByLabel('Operator', { exact: true }).selectOption('ravi');
  await form.getByRole('button', { name: 'Add and release' }).click();
  const first = page.locator('tr[data-card^="JC-"]').first();
  await expect(first).toContainText('Released');

  // a draft card for step 20, by hand
  await form.getByLabel('Operation', { exact: true }).selectOption(String(step20.id));
  await form.getByLabel('Operator', { exact: true }).selectOption('ravi');
  await form.getByRole('button', { name: 'Add job card' }).click();
  await expect(page.locator('tr[data-card^="JC-"]')).toHaveCount(2);

  // no duplicate allocation: the whole quantity of step 10 is taken
  await form.getByLabel('Operation', { exact: true }).selectOption(String(step10.id));
  await expect(form.getByLabel('Job card quantity')).toHaveValue('0');

  // step 20 cannot start before step 10 is completed (the server refuses; the screen says why)
  const second = page.locator('tr[data-card^="JC-"]').nth(1);
  await second.getByRole('button', { name: 'Release' }).click();
  await expect(second).toContainText('Released');
  await second.getByRole('button', { name: 'Start' }).click();
  await expect(page.getByText(/cannot start before step 10 .* is completed/)).toBeVisible();

  // step 10: start, pause with a reason, resume, report, complete
  await first.getByRole('button', { name: 'Start' }).click();
  await expect(first).toContainText('In progress');
  page.once('dialog', (d) => d.accept('Waiting for the cutting tool'));
  await first.getByRole('button', { name: 'Pause' }).click();
  await expect(first).toContainText('Paused');
  await first.getByRole('button', { name: 'Resume' }).click();
  await expect(first).toContainText('In progress');
  await first.getByRole('button', { name: 'Report', exact: true }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByLabel('Good quantity').fill('5');
  await dialog.getByLabel('Rejected quantity').fill('1');
  await dialog.getByLabel('Operator').selectOption('ravi');
  await dialog.getByRole('button', { name: 'Report', exact: true }).click();
  await expect(first.locator('td').nth(7)).toHaveText('5');   // good (status is the second column)
  await first.getByRole('button', { name: 'Complete' }).click();
  await expect(first).toContainText('Completed');

  // the real time was logged, with the reason
  const cardId = (await a.get(`/api/ppc/work-orders/${order.id}`)).jobCards.find((c: { sequence: number }) => c.sequence === 10).id;
  const logs = await a.get(`/api/ppc/job-cards/${cardId}/time-logs`);
  expect(logs.map((l: { kind: string }) => l.kind)).toEqual(['Work', 'Downtime', 'Work']);
  expect(logs[1].reason).toBe('Waiting for the cutting tool');

  // step 20 now has 5 good units to work on
  await page.reload();
  await expect(page.locator('[data-readiness="20"]')).toContainText('Ready');
  const next = page.locator('tr[data-card^="JC-"]').nth(1);
  await next.getByRole('button', { name: 'Start' }).click();
  await expect(next).toContainText('In progress');
  await next.getByRole('button', { name: 'Report', exact: true }).click();
  await page.getByRole('dialog').getByLabel('Good quantity').fill('5');
  await page.getByRole('dialog').getByLabel('Operator').selectOption('ravi');
  await page.getByRole('dialog').getByRole('button', { name: 'Report', exact: true }).click();
  await expect(next.locator('td').nth(7)).toHaveText('5');   // wait for the table to show the report before acting on the card
  await next.getByRole('button', { name: 'Complete' }).click();
  await expect(next).toContainText('Completed');

  // the work order completes: every unit is accounted for
  page.once('dialog', (d) => d.accept());
  await page.getByRole('button', { name: 'Complete', exact: true }).first().click();
  await expect(page.getByText('Completed').first()).toBeVisible();
  await expect.poll(async () => (await a.get(`/api/ppc/work-orders/${order.id}`)).status).toBe('Completed');

  // the shop floor and the operator's own list are live pages
  await page.goto('/ppc/my-job-cards');
  await expect(page.getByRole('heading', { name: 'My Job Cards' })).toBeVisible();
  await expect(page.getByText('No job card is assigned to you.')).toBeVisible();
  await page.goto('/ppc/shop-floor');
  await expect(page.getByRole('heading', { name: 'Shop Floor' })).toBeVisible();
});
