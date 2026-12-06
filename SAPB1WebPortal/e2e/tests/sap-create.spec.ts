import { expect, test, type Page, type Route } from '@playwright/test';
import { signIn, signInAs } from './helpers';

const SHOTS = process.env.E2E_SHOTS;
const shot = async (page: Page, name: string) => { if (SHOTS) await page.screenshot({ path: `${SHOTS}/${name}.png`, fullPage: true }); };

// Create workflows for masters, purchase and sales documents. The browser is real; the API is STUBBED here (page.route), so nothing
// is ever sent to SAP and no company data is touched. The tests check what the screens send and how they react to SAP's answers.
const ok = (data: unknown, message = '') => ({ success: true, data, message });
const fail = (message: string) => ({ success: false, data: null, message });
const json = (route: Route, body: unknown, status = 200) => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
const paged = (items: unknown[]) => ok({ items, totalCount: items.length, page: 1, pageSize: 10, totalPages: 1 });

interface Posted { url: string; body: any; key: string | undefined }

async function stub(page: Page, opts: { writesEnabled?: boolean; failPost?: string } = {}) {
  const posts: Posted[] = [];
  await page.route('**/api/lookups/capabilities', (r) => json(r, ok({ sapWritesEnabled: opts.writesEnabled ?? true })));
  await page.route('**/api/lookups/tax-codes', (r) => json(r, ok([{ value: 'GST18', label: 'GST 18%', rate: 18 }, { value: 'GST5', label: 'GST 5%', rate: 5 }])));
  await page.route('**/api/lookups/price-lists', (r) => json(r, ok([{ value: '1', label: 'Base Price' }])));
  await page.route('**/api/lookups/item-groups', (r) => json(r, ok([{ value: '100', label: 'Raw Material' }])));
  await page.route('**/api/lookups/supplier-groups', (r) => json(r, ok([{ value: '200', label: 'Local Suppliers' }])));
  await page.route('**/api/lookups/customer-groups', (r) => json(r, ok([{ value: '300', label: 'Retail' }])));
  await page.route(/\/api\/lookups\/(uom-groups|manufacturers|payment-terms|expenses|countries)$/, (r) => json(r, ok([])));
  await page.route('**/api/lookups/item-price*', (r) => json(r, ok(55)));
  await page.route('**/api/warehouses', (r) => json(r, ok([{ warehouseCode: 'W1', warehouseName: 'Main' }, { warehouseCode: 'W2', warehouseName: 'WIP' }])));
  await page.route(/\/api\/suppliers\?/, (r) => {
    const s = new URL(r.request().url()).searchParams.get('search') ?? '';
    const all = [{ cardCode: 'V100', cardName: 'Acme Chemicals', active: true }, ...(s === 'V900' ? [{ cardCode: 'V900', cardName: 'Fresh Vendor', active: true }] : [])];
    return json(r, paged(all));
  });
  await page.route(/\/api\/customers\?/, (r) => json(r, paged([{ cardCode: 'C100', cardName: 'Blue Retail', active: true }])));
  await page.route(/\/api\/items\?/, (r) => json(r, paged([{ itemCode: 'RM-001', itemName: 'Resin', itemGroup: 'Raw', inventoryUom: 'KG', onHand: 5, committed: 0, available: 5, active: true, aromaCode: null }])));
  // every create endpoint: record it, answer like SAP would
  await page.route(/\/api\/(items|customers|suppliers|warehouses|purchase\/[a-z-]+|sales\/[a-z-]+)$/, async (r) => {
    if (r.request().method() !== 'POST') return r.fallback();
    const u = new URL(r.request().url());
    posts.push({ url: u.pathname, body: r.request().postDataJSON(), key: r.request().headers()['idempotency-key'] });
    if (opts.failPost) return json(r, fail(opts.failPost), 400);
    const code = u.pathname.endsWith('/suppliers') ? 'V900' : u.pathname.endsWith('/items') ? 'NEWITEM' : 'X1';
    return json(r, ok({ kind: 'k', key: code, docEntry: 101, docNum: 4001, status: 'Created', company: 'DEMO' }, 'Created in SAP Business One.'));
  });
  return posts;
}

test('creates an item and opens it', async ({ page }) => {
  await signIn(page);
  const posts = await stub(page);
  await page.route('**/api/items/NEWITEM', (r) => json(r, ok({ itemCode: 'NEWITEM', itemName: 'Brand New', itemGroup: 'Raw Material', inventoryUom: 'KG', onHand: 0, committed: 0, ordered: 0, available: 0, lastPurchasePrice: 0, lastSalesPrice: 0, active: true, warehouseStock: [] })));
  await page.goto('/inventory/items');
  await page.getByTestId('new-item').click();
  const form = page.getByRole('form', { name: 'New item' });
  // required-field validation happens before anything is sent
  await form.getByRole('button', { name: 'Create Item' }).click();
  await expect(form.getByRole('alert')).toContainText('Item Code is required');
  expect(posts).toHaveLength(0);
  await form.getByLabel('Item Code').fill('NEWITEM');
  await form.getByLabel('Item Name').fill('Brand New');
  await form.locator('#item-group').selectOption('100');
  await form.getByLabel('HSN').fill('33');
  await form.getByRole('button', { name: 'Create Item' }).click();
  await expect(form.getByRole('alert')).toContainText('HSN/SAC must be 4 to 8 digits');
  await form.getByLabel('HSN').fill('330210');
  await shot(page, 'sc-01-new-item-form');
  await form.getByRole('button', { name: 'Create Item' }).click();
  await expect(page).toHaveURL(/\/inventory\/items\/NEWITEM$/);
  expect(posts).toHaveLength(1);
  expect(posts[0].body).toMatchObject({ itemCode: 'NEWITEM', itemName: 'Brand New', itemGroupCode: 100, hsn: '330210', inventoryItem: true, salesItem: true, purchaseItem: true });
  expect(posts[0].key).toBeTruthy();
  await expect(page.getByTestId('item-status')).toHaveText(/Deactivate/);
});

test('a purchase order is created in SAP with its own endpoint, tax and warehouse, and a supplier created on the form keeps the lines', async ({ page }) => {
  await signIn(page);
  const posts = await stub(page);
  await page.goto('/purchase/orders/new');
  await expect(page.getByRole('heading', { name: 'Purchase Order' })).toBeVisible();
  const form = page.getByRole('form', { name: 'New Purchase Order' });
  // line first, supplier later: the supplier is created from the form and must not clear the line
  await form.getByLabel('Choose item for line 1').click();
  await page.getByText('RM-001').first().click();
  await form.getByLabel('Quantity line 1').fill('10');
  await form.getByLabel('Warehouse line 1').selectOption('W1');
  await form.getByLabel('Unit price line 1').fill('100');
  await form.getByLabel('Tax line 1').selectOption('GST18');
  await expect(form.getByTestId('total-sub')).toHaveText('1000.00');
  await expect(form.getByTestId('total-tax')).toHaveText('180.00');
  await expect(form.getByTestId('total-all')).toHaveText('1180.00');

  await form.getByRole('button', { name: 'New supplier' }).click();
  const sup = page.getByRole('form', { name: 'New supplier' });
  await sup.getByLabel('Supplier Code').fill('V900');
  await sup.getByLabel('Supplier Name').fill('Fresh Vendor');
  await sup.getByRole('combobox').first().selectOption('200');
  await sup.getByLabel('GSTIN', { exact: true }).fill('BAD');
  await sup.getByRole('button', { name: 'Create Supplier' }).click();
  await expect(sup.getByRole('alert')).toContainText('GSTIN is not a valid');
  await sup.getByLabel('GSTIN', { exact: true }).fill('27AAPFU0939F1ZV');
  await sup.getByRole('button', { name: 'Create Supplier' }).click();
  await expect(form.getByLabel('Select supplier')).toContainText('V900');
  await expect(form.getByLabel('Choose item for line 1')).toContainText('RM-001');   // unsaved line preserved
  expect(posts.map((p) => p.url)).toEqual(['/api/suppliers']);
  expect(posts[0].body.gstin).toBe('27AAPFU0939F1ZV');

  // missing due date is caught in the browser
  await form.getByRole('button', { name: /Create Purchase Order in SAP/ }).click();
  await expect(form.getByRole('alert')).toContainText('Delivery date is required');
  await form.getByLabel('Delivery date').fill('2030-01-31');
  await shot(page, 'sc-02-purchase-order-form');
  await form.getByRole('button', { name: /Create Purchase Order in SAP/ }).click();
  await expect(page).toHaveURL(/\/purchase\/orders\/101$/);
  const po = posts.find((p) => p.url === '/api/purchase/orders')!;
  expect(po.body.cardCode).toBe('V900');
  expect(po.body.lines[0]).toMatchObject({ itemCode: 'RM-001', quantity: 10, warehouseCode: 'W1', unitPrice: 100, taxCode: 'GST18' });
  expect(po.key).toBeTruthy();
});

test('a delivery copied from a sales order keeps the base link and cannot exceed the open quantity', async ({ page }) => {
  await signIn(page);
  const posts = await stub(page);
  await page.route('**/api/sales/deliveries/copy-from/orders/7', (r) => json(r, ok({
    baseKind: 'orders', baseEntry: 7, baseDocNum: 9007, cardCode: 'C100', cardName: 'Blue Retail',
    lines: [{ baseLine: 0, itemCode: 'RM-001', description: 'Resin', warehouseCode: 'W1', openQuantity: 6, price: 12, discountPercent: 5, taxCode: 'GST5' }]
  })));
  await page.goto('/sales/deliveries/new?copyFrom=orders:7');
  const form = page.getByRole('form', { name: 'New Delivery' });
  await expect(page.getByTestId('copy-banner')).toContainText('#9007');
  await expect(form.getByLabel('Select customer')).toBeDisabled();           // the base document decides the customer
  await expect(form.getByLabel('Quantity line 1')).toHaveValue('6');
  await form.getByLabel('Due date').fill('2030-02-01');
  await form.getByLabel('Quantity line 1').fill('7');
  await form.getByRole('button', { name: /Create Delivery in SAP/ }).click();
  await expect(form.getByRole('alert')).toContainText('exceeds the open quantity 6');
  expect(posts).toHaveLength(0);
  await form.getByLabel('Quantity line 1').fill('4');
  await shot(page, 'sc-03-delivery-copied-from-order');
  await form.getByRole('button', { name: /Create Delivery in SAP/ }).click();
  await expect(page).toHaveURL(/\/sales\/deliveries\/101$/);
  expect(posts[0].url).toBe('/api/sales/deliveries');
  expect(posts[0].body.lines[0]).toMatchObject({ itemCode: 'RM-001', quantity: 4, baseKind: 'orders', baseEntry: 7, baseLine: 0, taxCode: 'GST5' });
});

test('a SAP rejection is shown, nothing is claimed as created, and a retry reuses the same idempotency key', async ({ page }) => {
  await signIn(page);
  const posts = await stub(page, { failPost: 'SAP: Item RM-001 is on hold' });
  await page.goto('/sales/quotations/new');
  const form = page.getByRole('form', { name: 'New Sales Quotation' });
  await form.getByLabel('Select customer').click();
  await page.getByRole('button', { name: /C100/ }).click();
  await form.getByLabel('Choose item for line 1').click();
  await page.getByText('RM-001').first().click();
  await form.getByLabel('Warehouse line 1').selectOption('W1');
  await form.getByLabel('Valid until').fill('2030-03-01');
  await form.getByRole('button', { name: /Create Sales Quotation in SAP/ }).click();
  await expect(form.getByRole('alert')).toContainText('SAP: Item RM-001 is on hold');
  await expect(page).toHaveURL(/\/sales\/quotations\/new$/);
  await form.getByRole('button', { name: /Create Sales Quotation in SAP/ }).click();
  await expect.poll(() => posts.length).toBe(2);
  expect(posts[0].key).toBe(posts[1].key);
});

test('when SAP creation is switched off the form says so and cannot be saved', async ({ page }) => {
  await signIn(page);
  await stub(page, { writesEnabled: false });
  await page.goto('/purchase/invoices/new');
  await expect(page.getByTestId('sap-writes-off')).toBeVisible();
  await expect(page.getByRole('button', { name: /Create A\/P Invoice in SAP/ })).toBeDisabled();
  await shot(page, 'sc-04-writes-switched-off');
});

test('every purchase and sales list offers New, and a role without Create sees no New button', async ({ page }) => {
  await signIn(page);
  await stub(page);
  const empty = ok({ items: [], totalCount: 0, page: 1, pageSize: 20, totalPages: 1 });
  for (const p of ['purchase/orders', 'purchase/quotations', 'purchase/grpo', 'purchase/invoices', 'purchase/credit-memos', 'sales/quotations', 'sales/orders', 'sales/deliveries', 'sales/invoices', 'sales/credit-memos'])
    await page.route(new RegExp(`/api/${p}\\?`), (r) => json(r, empty));
  for (const p of ['purchase/orders', 'purchase/quotations', 'purchase/grpo', 'purchase/invoices', 'purchase/credit-memos', 'sales/quotations', 'sales/orders', 'sales/deliveries', 'sales/invoices', 'sales/credit-memos']) {
    await page.goto(`/${p}`);
    await expect(page.getByTestId('new-document')).toBeVisible();
    await page.getByTestId('new-document').click();
    await expect(page).toHaveURL(new RegExp(`/${p}/new$`));
    await expect(page.getByTestId('document-create')).toBeVisible();
  }
  // a role without Create sees no New button
  await signInAs(page, 'MrpViewer');
  await page.goto('/purchase/orders');
  await expect(page.getByTestId('new-document')).toHaveCount(0);
});
