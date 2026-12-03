import { expect, test } from '@playwright/test';
import { api, signIn, signInAs, tradeBom, unique, workOrder } from './helpers';

// The whole execution from the job card: request material, stores approve and transfer it, start, pause with a reason, resume, complete through the form.
test('a job card requests, receives and uses its material and is completed through the completion form', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());
  const order = await workOrder(a, { mode: 'JobCard', quantity: 2 });
  const made = await a.post(`/api/ppc/work-orders/${order.id}/job-cards/generate`, { version: order.version });
  const first = made.jobCards.sort((x: { sequence: number }, y: { sequence: number }) => x.sequence - y.sequence)[0];
  const assigned = await a.put(`/api/ppc/job-cards/${first.id}`, { workOrderId: order.id, operationRowId: first.operationRowId, quantity: first.quantity, workstationId: null, operatorName: 'ravi', supervisorName: null, version: first.version });
  await a.put(`/api/ppc/job-cards/${first.id}/status`, { to: 'Released', version: assigned.version });

  // requirements: RM2 has no operation in the BOM, so the first operation needs it
  await page.goto(`/ppc/job-cards/${first.id}?tab=${encodeURIComponent('Material Requirements')}`);
  const rm2 = page.locator('[data-need="RM2"]');
  await expect(rm2.locator('[data-state]')).toHaveText('Pending');
  await expect(page.locator('[data-need="RM1"]')).toHaveCount(0);   // RM1 belongs to operation 20
  await expect(page.locator('[data-sap-posting]')).toContainText('Portal only');

  // request it
  await page.getByRole('button', { name: 'Request material' }).first().click();
  const request = page.locator('[data-dialog="request"]');
  await expect(request.getByLabel('Request RM2')).toHaveValue('2');
  await request.getByRole('button', { name: 'Submit for approval' }).click();
  await expect(rm2.locator('[data-state]')).toHaveText('Requested');

  // stores approve part of it, then transfer what was approved
  await page.getByRole('tab', { name: /Material Requests/ }).click();
  const card = page.locator('[data-request]').first();
  await expect(card.locator('[data-request-status]')).toHaveText('Pending approval');
  await card.getByRole('button', { name: 'Approve' }).click();
  const approve = page.locator('[data-dialog="approve"]');
  await approve.getByLabel('Approve RM2').fill('1');
  await approve.getByRole('button', { name: 'Approve', exact: true }).click();
  await expect(card.locator('[data-request-status]')).toHaveText('Approved');
  await card.getByRole('button', { name: 'Transfer material' }).click();
  const transfer = page.locator('[data-dialog="card-transfer"]');
  await expect(transfer.getByLabel('Transfer RM2')).toHaveValue('1');
  await transfer.getByRole('button', { name: 'Transfer', exact: true }).click();
  await expect(card.locator('[data-request-status]')).toHaveText('Fulfilled');

  // the transfer, honest about SAP, and the card's material history
  await page.getByRole('tab', { name: /Material Transfers/ }).click();
  const doc = page.locator('[data-transfer]').first();
  await expect(doc.locator('[data-sap-status]')).toHaveText('Portal only');
  await expect(doc).toContainText('W2');
  await page.getByRole('tab', { name: 'Material History' }).click();
  await expect(page.locator('[data-table="material-history"] tbody tr')).toHaveCount(1);
  await expect(page.locator('[data-table="material-history"]')).toContainText('RM2');

  // run it: start, pause with a reason, resume
  await page.getByRole('button', { name: 'Start' }).click();
  await expect(page.getByText('In progress').first()).toBeVisible();
  await page.getByRole('button', { name: 'Pause' }).click();
  const pause = page.locator('[data-dialog="pause"]');
  await pause.getByRole('button', { name: 'Waiting for material' }).click();
  await pause.getByRole('button', { name: 'Pause', exact: true }).click();
  await expect(page.getByText('Paused: Waiting for material.')).toBeVisible();
  await page.getByRole('button', { name: 'Resume' }).click();
  await expect(page.getByText('In progress').first()).toBeVisible();

  // complete: a rejection needs its reason; scrap is part of the rejected units
  await page.getByRole('button', { name: 'Complete' }).click();
  const form = page.locator('[data-dialog="complete"]');
  await form.getByLabel('Completed quantity').fill('1');
  await form.getByLabel('Rejected quantity').fill('1');
  await form.getByLabel('Scrap quantity').fill('2');
  await expect(form.locator('[data-complete-problem]')).toContainText('cannot be more than the rejected');
  await form.getByLabel('Scrap quantity').fill('1');
  await expect(form.locator('[data-complete-problem]')).toContainText('reason for the rejected');
  await expect(form.getByRole('button', { name: 'Complete job card' })).toBeDisabled();
  await form.getByLabel('Rejection reason').fill('Dented');
  await form.getByRole('button', { name: 'Complete job card' }).click();
  await expect(page.locator('[data-qty="Completed"]')).toHaveText('1');
  await expect(page.locator('[data-qty="Rejected"]')).toHaveText('1');
  await expect(page.getByText('Completed', { exact: true }).first()).toBeVisible();

  await page.getByRole('tab', { name: 'Production History' }).click();
  await expect(page.locator('[data-table="production-history"] tbody tr').first()).toContainText('Dented');
  await page.getByRole('tab', { name: /Time Logs/ }).click();
  await expect(page.locator('[data-table="time-logs"] tr[data-log="Downtime"]')).toContainText('Waiting for material');
  await page.getByRole('tab', { name: 'Audit Trail' }).click();
  await expect(page.locator('[data-table="audit"]')).toContainText('PendingApproval -> Approved');
  await expect(page.locator('[data-table="audit"]')).toContainText('scrap 1 (Dented)');

  // clean-up: the stock goes back for the next run
  const transfers = await a.get(`/api/ppc/job-cards/${first.id}/transfers`);
  for (const t of transfers) await a.post(`/api/ppc/job-cards/${first.id}/transfers/${t.id}/reverse`, { reason: 'Test clean-up' });
});

// Who may decide: the supervisor sees the request but cannot approve it; stores can, and the job card dashboard counts it.
test('only stores see Approve on a material request, and the job card dashboard counts it', async ({ page }) => {
  await signIn(page);
  const a = await api(page);
  await tradeBom(a, unique());
  const order = await workOrder(a, { mode: 'JobCard', quantity: 1 });
  const made = await a.post(`/api/ppc/work-orders/${order.id}/job-cards/generate`, { version: order.version });
  const first = made.jobCards.sort((x: { sequence: number }, y: { sequence: number }) => x.sequence - y.sequence)[0];
  const assigned = await a.put(`/api/ppc/job-cards/${first.id}`, { workOrderId: order.id, operationRowId: first.operationRowId, quantity: first.quantity, workstationId: null, operatorName: 'ravi', supervisorName: null, version: first.version });
  await a.put(`/api/ppc/job-cards/${first.id}/status`, { to: 'Released', version: assigned.version });
  const req = await a.post(`/api/ppc/job-cards/${first.id}/material-requests`, { requestKey: `e2e-${unique()}`, lines: [{ itemCode: 'RM2', quantity: 1 }], submit: true });

  await signInAs(page, 'Supervisor');
  await page.goto(`/ppc/job-cards/${first.id}?tab=${encodeURIComponent('Material Requests')}`);
  await expect(page.locator(`[data-request="${req.number}"]`)).toBeVisible();
  await expect(page.locator(`[data-request="${req.number}"]`).getByRole('button', { name: 'Approve' })).toHaveCount(0);

  await signInAs(page, 'StoreManager');
  await page.goto('/ppc/material-requests');
  await expect(page.locator(`[data-request-row="${req.number}"]`)).toBeVisible();
  await page.locator(`[data-request-row="${req.number}"]`).getByRole('link', { name: 'Act on job card' }).click();   // the number opens the request document; acting happens on the job card
  await expect(page.locator(`[data-request="${req.number}"]`).getByRole('button', { name: 'Approve' })).toBeVisible();

  await page.goto(`/ppc/job-cards?workOrder=${order.id}`);
  await page.getByLabel('Work order').fill(`WO-${String(order.id).padStart(6, '0')}`);
  await expect(page.locator('[data-tile="Requests to approve"]')).toContainText('1');
  await expect(page.locator('[data-tile="Released"]')).toContainText('1');

  // clean-up: nothing was transferred; withdraw the request
  await signIn(page);
  const b = await api(page);
  const open = await b.get(`/api/ppc/job-cards/${first.id}/material-requests`);
  for (const r of open) await b.post(`/api/ppc/job-cards/${first.id}/material-requests/${r.id}/cancel`, { version: r.version, reason: 'Test clean-up' });
});
