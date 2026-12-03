import { expect, test } from '@playwright/test';
import { api, signIn, tradeBom, unique, workOrder } from './helpers';

// Material Transfer for Manufacture: Transfer All with a shortage, the confirmed "available only" document, a partial transfer, history,
// reversal with a reason, and the work order's readiness after a reload. Portal only; nothing is posted to SAP.
test('components are transferred to WIP in documents, short stock is skipped only on confirmation, and a transfer is reversed', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());   // TRADE = 1 RM1 + 1 RM2; RM1 has 10 in W1, RM2 30
  const order = await workOrder(a, { mode: 'Direct', quantity: 20 });
  try {
    await page.goto(`/ppc/work-orders/${order.id}`);
    await page.getByRole('main').getByRole('link', { name: 'Material Transfer' }).first().click();
    await expect(page).toHaveURL(new RegExp(`/ppc/work-orders/${order.id}/transfer$`));
    await expect(page.getByText('Portal only – not posted to SAP').first()).toBeVisible();
    const line = (item: string) => page.locator(`[data-table="transfer-lines"] tr[data-line="${item}"]`);
    await expect(line('RM1').locator('[data-cell="pending"]')).toHaveText('20');
    await expect(line('RM1').locator('[data-readiness]')).toHaveText('Partial stock');
    await expect(line('RM2').locator('[data-readiness]')).toHaveText('Ready');

    // Transfer All: the summary shows RM1 short; confirming moves RM2 only and lists RM1 as skipped
    await page.getByRole('button', { name: 'Transfer All' }).click();
    const summary = page.locator('[data-section="transfer-review"]');
    await expect(summary.locator('[data-review="RM1"]')).toContainText('short');
    await expect(summary.getByRole('button', { name: 'Confirm transfer' })).toHaveCount(0);
    await summary.getByRole('button', { name: /Transfer available components only \(skip 1\)/ }).click();
    const history = page.locator('[data-table="transfer-history"]');
    await expect(history.locator('tr[data-transfer]')).toHaveCount(1);
    await expect(line('RM2').locator('[data-cell="transferred"]')).toHaveText('20');
    await expect(line('RM2').locator('[data-readiness]')).toHaveText('Transferred');
    await expect(line('RM1').locator('[data-cell="transferred"]')).toHaveText('0');
    const first = (await a.get(`/api/ppc/work-orders/${order.id}/transfers`))[0];
    expect(first.skipped.map((s: { itemCode: string }) => s.itemCode)).toEqual(['RM1']);
    expect(first.lines.every((l: { sapStatus: string }) => l.sapStatus === 'NotPosted')).toBeTruthy();

    // a partial transfer of one component
    await line('RM1').getByLabel('Transfer RM1').fill('5');
    await page.getByRole('button', { name: 'Review transfer' }).click();
    await summary.getByRole('button', { name: 'Confirm transfer' }).click();
    await expect(history.locator('tr[data-transfer]')).toHaveCount(2);
    await expect(line('RM1').locator('[data-cell="transferred"]')).toHaveText('5');
    await expect(line('RM1').locator('[data-cell="pending"]')).toHaveText('15');

    // document details, then reversal with a reason
    const latest = history.locator('tr[data-transfer]').first();
    const number = (await latest.getAttribute('data-transfer'))!;
    await latest.getByRole('button', { name: number }).click();
    await expect(page.locator(`[data-transfer-lines="${number}"]`)).toContainText('RM1');
    page.once('dialog', (d) => d.accept('Counted wrong'));
    await latest.getByRole('button', { name: 'Reverse' }).click();
    await expect(history.locator(`tr[data-transfer="${number}"]`)).toContainText('Reversed');
    await expect(line('RM1').locator('[data-cell="transferred"]')).toHaveText('0');

    // after a reload: the documents are still there and the work order overview shows the readiness
    await page.reload();
    await expect(page.locator('[data-table="transfer-history"] tr[data-transfer]')).toHaveCount(2);
    await page.goto(`/ppc/work-orders/${order.id}`);
    await expect(page.locator('[data-fact="transfer-pct"]')).toHaveText('50%');   // 20 of 40 units in WIP
    await expect(page.locator('[data-fact="transfer-full"]')).toHaveText('1');
    await expect(page.locator('[data-fact="transfer-none"]')).toHaveText('1');
    await page.goto('/ppc/material-transfers');
    await expect(page.locator(`[data-table="transfer-history"] tr[data-transfer="${number}"]`)).toContainText('Reversed');
  } finally {
    // give the stock back for the other tests
    for (const d of await a.get(`/api/ppc/work-orders/${order.id}/transfers`))
      if (d.status === 'Posted') await a.post(`/api/ppc/work-orders/${order.id}/transfers/${d.id}/reverse`, { reason: 'test clean-up' }).catch(() => undefined);
  }
});
