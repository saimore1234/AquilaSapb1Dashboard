import { countries } from './Geography';
import { useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { MapPin, Plus, Search, MessageCircle } from 'lucide-react';
import type { Run, Summary } from './FieldService';

export type Customer={id:number;name:string;category:string;version:number;billingAddress:string;gstin:string;pan:string;terms:string;active:boolean};
export type Site={city:string;country:string;region:string;postalCode:string;customerId:number;site:string;code:string;address:string;contact:string;phone:string;whatsApp:string;email:string};
const code=(id:number)=>'CUS-'+String(id).padStart(5,'0');
const blank:Site={city:'',country:'India',region:'',postalCode:'',customerId:0,site:'',code:'',address:'',contact:'',phone:'',whatsApp:'',email:''};
const fields={site:'Location',code:'Site code',address:'Service address',contact:'Contact person',phone:'Mobile / SMS',whatsApp:'WhatsApp for OTP',email:'Email',country:'Country',region:'State / region',city:'City',postalCode:'Postal code'};
const base={name:'Customer name',billingAddress:'Billing address',gstin:'GSTIN',pan:'PAN',terms:'Payment terms'};

function Editor({data,customer,run,done}:{data:Summary;customer?:Customer;run:Run;done:(id:number)=>void}){
  const [sites,setSites]=useState<Site[]>(customer?data.sites.filter(s=>s.customerId===customer.id):[blank]);
  return <form className="space-y-4" onSubmit={e=>{
    e.preventDefault();
    const fields=Object.fromEntries(new FormData(e.currentTarget));
    void run('customers',{...fields,id:customer?.id??0,version:customer?.version??0,active:fields.active==='on',sites},
      result=>done((result as {id:number}).id));
  }}>
    <section className="panel p-5 space-y-4">
      <div className="field-title"><h2>{customer?'Edit '+code(customer.id):'New customer'}</h2>
        <label className="flex gap-2"><input type="checkbox" name="active" defaultChecked={customer?.active??true}/>Active</label></div>
      <div className="field-grid">
        {Object.entries(base).map(([key,label])=><label key={key}>{label}<input className="ctl" name={key}
          required={key==='name'} defaultValue={String(customer?.[key as keyof Customer]??'')}/></label>)}
        <label>Customer type<select name="category" className="ctl" defaultValue={customer?.category}><option>Company</option><option>Individual</option></select></label>
      </div>
    </section>
    {sites.map((s,i)=><section key={i} className="panel p-5 space-y-3">
      <div className="field-title"><h2>Location {i+1} · Authorized contact</h2>
        {!s.customerId&&sites.length>1&&<button type="button" className="btn-secondary" onClick={()=>setSites(sites.filter((_,j)=>j!==i))}>Remove</button>}</div>
      <div className="field-grid">{(Object.keys(fields) as (keyof typeof fields)[]).map(k=>
        <label key={k}>{fields[k]}<input className="ctl" list={'choices-'+i+k} value={s[k]??''} readOnly={k==='code'&&!!s.customerId}
          type={k==='email'?'email':'text'} required={k!=='email' && !['city','region','country','postalCode'].includes(k)}
          placeholder={k==='phone'||k==='whatsApp'?'+91…':k==='code'?'e.g. PUN':''}
          onChange={e=>setSites(sites.map((x,j)=>j===i?{...x,[k]:e.target.value}:x))}/><datalist id={'choices-'+i+k}>{(k==='country'?countries:k==='region'||k==='city'?Array.from(new Set(data.sites.filter(v=>v.country===s.country).map(v=>v[k]).filter(Boolean))):[]).map(value=><option key={value} value={value}/>)}</datalist></label>)} 
      </div>
      <button type="button" className="text-xs underline" onClick={()=>setSites(sites.map((x,j)=>j===i?{...x,whatsApp:x.phone}:x))}>Use mobile for WhatsApp</button>
    </section>)}
    <div className="field-title">
      <button type="button" className="btn-secondary" onClick={()=>setSites([...sites,blank])}><Plus size={15}/>Add location</button>
      <div className="flex gap-2"><button type="button" className="btn-secondary" onClick={()=>done(customer?.id??0)}>Cancel</button>
      <button className="btn-primary">Save customer</button></div>
    </div>
  </form>;
}

export function Snapshot({data,c,siteCode}:{data:Summary;c:Customer;siteCode?:string}){
  const sites=data.sites.filter(s=>s.customerId===c.id&&(!siteCode||s.code===siteCode));
  const assets=data.assets.filter(a=>a.customer===c.name&&(!siteCode||a.code===siteCode));
  return <div className="space-y-3">
    <div className="field-title"><Link className="font-semibold underline" to={'/service/customers?customer='+c.id}>{code(c.id)} · {c.name}</Link>
      <span className="field-tag">{sites.length} {sites.length===1?'location':'locations'} · {assets.length} {assets.length===1?'unit':'units'}</span></div>
    <div className="grid gap-3 lg:grid-cols-2">{sites.map(s=><article className="field-box space-y-2" key={s.code}>
      <b className="flex items-center gap-2"><MapPin size={15}/>{s.site} · {s.code}</b>
      <p>{[s.address,s.city,s.region,s.postalCode,s.country].filter(Boolean).join(', ')}</p>
      <p>{s.contact} · <a className="underline" href={'tel:'+s.phone}>{s.phone}</a> {s.email&&<a href={'mailto:'+s.email}>{s.email}</a>}</p>
      <p className="flex items-center gap-2"><MessageCircle size={15}/>WhatsApp · {s.whatsApp}</p>
      {!assets.some(a=>a.code===s.code)&&<small>No linked equipment at this site.</small>}
      {assets.filter(a=>a.code===s.code).map(a=><div className="field-log" key={a.id}>
        <span>{a.model} · {a.serial}<small>{a.orderNo} · {a.address} {a.subLocation}</small></span>
        <span>{a.coverage}<small>Ends {a.ends.slice(0,10)}</small></span>
      </div>)}
    </article>)}</div>
  </div>;
}

export default function Customers({data,run}:{data:Summary;run:Run}){
  const [params,setParams]=useSearchParams();
  const [q,search]=useState('');
  const c=data.customers.find(x=>x.id===Number(params.get('customer')));
  const filtered=data.customers.filter(x=>[x.name,code(x.id),...data.sites.filter(s=>s.customerId===x.id).flatMap(s=>Object.values(s)),
    ...data.assets.filter(a=>a.customer===x.name).map(a=>a.serial)].join(' ').toLowerCase().includes(q.trim().toLowerCase()));
  const done=(id:number)=>setParams(id?{customer:String(id)}:{});
  if(params.has('edit') && data.create && (!c||data.edit))return <Editor data={data} customer={c} run={run} done={done}/>;
  if(!c)return <section className="panel">
    <div className="svc-filters"><Search size={16}/><input className="ctl flex-1" aria-label="Search customers" placeholder="Name, site, mobile or serial number" value={q} onChange={e=>search(e.target.value)}/>
      <span>{filtered.length} customers</span>{data.create&&<button className="btn-primary" onClick={()=>setParams({edit:'new'})}><Plus size={15}/>New customer</button>}</div>
    {filtered.map(x=><button className="w-full text-left field-row" key={x.id} onClick={()=>done(x.id)}>
      <span><b>{x.name}</b><small>{code(x.id)} · {x.category}</small></span>
      <span>{data.sites.filter(s=>s.customerId===x.id).map(s=>s.site).join(', ')}</span>
      <span>{data.assets.filter(a=>a.customer===x.name).length} units · {data.calls.filter(v=>v.customer===x.name&&v.state!=='Closed').length} open</span>
      <span data-state={x.active?'Serviced':'Pending'} className="field-tag">{x.active?'Active':'Inactive'}</span></button>)}
    {!filtered.length&&<p className="p-6">No matching customers.</p>}
  </section>;
  const visits=data.calls.filter(v=>v.customer===c.name);
  return <div className="space-y-4">
    <div className="flex flex-wrap gap-2"><button className="btn-secondary" onClick={()=>done(0)}>← All customers</button>
      {data.create&&data.edit&&<button className="btn-secondary" onClick={()=>setParams({customer:String(c.id),edit:'1'})}>Edit customer</button>}
      {c.active&&data.create&&<>
        <Link className="btn-secondary" to={'/service/amc?customer='+c.id+'&register=1'}>Register equipment</Link>
        <Link className="btn-primary" to={'/service/amc?customer='+c.id}>Plan maintenance</Link>
        <Link className="btn-primary" to={'/service/amc?customer='+c.id+'&repair=1'}>New corrective call</Link></>}
    </div>
    <section className="panel p-5 space-y-3">
      <Snapshot data={data} c={c}/>
      <p>{c.category} · {c.active?'Active':'Inactive'} {c.billingAddress&&' · '+c.billingAddress}</p>
      <small>{[c.gstin&&'GSTIN '+c.gstin,c.pan&&'PAN '+c.pan,c.terms&&'Payment terms · '+c.terms].filter(Boolean).join(' · ')}</small>
    </section>
    <section className="panel">
      <div className="svc-heading"><h2>Service history · {visits.length}</h2><Link to={'/service/calls?customer='+c.id}>View calls →</Link></div>
      {visits.map(v=><Link key={v.id} className="field-row" to={'/service/calls?id='+v.id}><b>{v.number}</b><span>{v.site} · {v.visitDate.slice(0,10)}</span><span>{v.kind}</span><span className="field-tag" data-state={v.state}>{v.state}</span></Link>)}
    </section>
  </div>;
}
