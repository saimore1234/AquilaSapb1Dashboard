import { test, expect } from '@playwright/test';
import { signIn } from './helpers';

test('Customer 360 selects the right site contact, equipment and service history',async ({page:p})=>{
  await signIn(p);
  const unique=Date.now().toString();
  const customer="Lakeview Homes "+unique;
  const click=(name:string)=>p.getByRole('button',{name,exact:true}).click();
  const link=(name:string)=>p.getByRole('link',{name,exact:true}).first().click();
  await p.goto('/service/customers');
  await click('New customer');
  await p.getByLabel('Customer name').fill(customer);
  for(let i=0;i<2;i++){
   if(i) await click('Add location');
   for(let [name,v] of Object.entries({'Location':i?'East Wing':'West Wing','Site code':i?'EAS':'WES','Service address':'Building '+(i+1),'Contact person':i?'Alex':'Taylor','Mobile / SMS':'+1202555017'+i,'WhatsApp for OTP':'+1202555018'+i,'Email':'help'+i+'@example.com'})){
   await p.locator('form').getByLabel(name,{exact:true}).nth(i).fill(v);
   }
  }
  await click('Save customer');
  await link('Register equipment');
  await p.getByLabel('Installed location').selectOption('WES');
  await expect(p.getByLabel('WhatsApp for OTP')).toHaveValue('+12025550180');
  await expect(p.getByLabel('Asset address')).toHaveValue('Building 1');
  for(const [k,v] of Object.entries({orderNo:'PO-'+unique,serial:'RO-W-'+unique,model:'Aqua Max',item:'RO',starts:'2026-01-01',ends:'2035-01-01'}))await p.locator('input[name='+k+']').fill(v);
  await click('Save installed asset');
  await expect(p.getByText('Aqua Max · RO-W-'+unique)).toBeVisible();
  await click('Load installed assets');
  await click('Preview schedule');
  await click('Generate schedule');
  await link('Open call');
  await expect(p.getByText('WhatsApp · +12025550180')).toBeVisible();
  await expect(p.getByText('WhatsApp · +12025550181')).toHaveCount(0);
  await p.goto('/service/customers');
  await p.getByRole('button',{name:new RegExp(customer)}).click();
  await expect(p.getByText('Service history · 4')).toBeVisible();
  await link('View calls →');
  await expect(p.getByText('4 visits',{exact:true})).toBeVisible();
});
