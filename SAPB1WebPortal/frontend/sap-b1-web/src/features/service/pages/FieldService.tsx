import Customers, { Snapshot, type Customer, type Site } from './Customers';
import { useCallback, useEffect, useState } from 'react';
import { Link, useLocation, useSearchParams } from 'react-router-dom';
import { isAxiosError } from 'axios';
import { CalendarDays, ClipboardList, MapPin, MessageCircle, Plus, RefreshCw, Search, ShieldCheck, Wrench } from 'lucide-react';
import { apiClient } from '../../../api/client';
import { ServicePage } from '../kit/parts';
import { dayKey } from '../sample/data';
import './field.css';

type Asset = {
  id:number; customer:string; orderNo:string; mobile:string; site:string; code:string; serial:string;
  address:string; subLocation:string; model:string; coverage:string; starts:string; ends:string;
  item:string; itemGroup:string; assetType:string; capacity:string; description:string;
};
export type Call = {code:string;id:number; number:string; site:string; customer:string; visitDate:string; kind:string; reason:string; technician:string; state:string; version:number};
export type Summary = {storage?:string;customers:Customer[];sites:Site[];assets:Asset[]; calls:Call[]; staff:string[]; me:string; create:boolean; assign:boolean; edit:boolean; demo:boolean; sandbox:boolean; channels:string[]};
type Line = Asset & {mobileSuffix:string; outcome:string; notes:string; followUp:string; frequency:string};
type Event = {eventName:string; actor:string; recorded:string; latitude?:number; longitude?:number; item:string; quantity:number; details:string};
type Delivery = {channel:string; recipient:string; status:string; eventName:string};
type Detail = {lines:Line[]; history:Event[]; messages:Delivery[]};
type Settings = {start:string; end:string; frequency:string; count:number};
type Visit = {id?:number; number?:string; date:string; site:string; serials:string[]};
export type Run = (path:string, body:object, after?:(data:unknown)=>void)=>Promise<void>;
const dateLabel=(d:string)=>new Date(d.slice(0,10)+'T12:00:00').toLocaleDateString('en-GB',{day:'numeric',month:'short',year:'numeric'});
const unique=(values:string[])=>Array.from(new Set(values));
const options=(values:string[])=>values.map(v=><option key={v} value={v}>{v}</option>);
const errorText=(e:unknown)=>isAxiosError(e) && e.response?.status===403 ? 'Access denied for this account.' :
  isAxiosError(e) && e.response?.data?.message || 'Service records are unavailable. Check the API and portal migration.';
const values=(form:HTMLFormElement)=>Object.fromEntries(new FormData(form).entries());

export default function FieldService() {
  const directory=useLocation().pathname.endsWith('/customers');
  const calls=useLocation().pathname.endsWith('/calls');
  const [params,setParams]=useSearchParams();
  const id=Number(params.get('id'));
  const [data,setData]=useState<Summary>();
  const [detail,setDetail]=useState<Detail>();
  const [busy,setBusy]=useState(false);
  const [error,setError]=useState('');
  const [revision,reload]=useState(0);
  const selected=data?.calls.find(c=>c.id===id);
  useEffect(()=>{
    let active=true;
    setDetail(undefined);
    setError('');
    Promise.all([apiClient.get('/service'),id ? apiClient.get('/service/'+id):null])
      .then(([list,one])=>{ if(active){setData(list.data.data); setDetail(one?.data.data);} })
      .catch(e=>{if(active)setError(errorText(e));});
    return ()=>{active=false;};
  },[id,revision]);
  const run:Run=useCallback(async(path,body,after)=>{
    setBusy(true);setError('');
    try{
      const res=await apiClient.post('/service/'+path,body);
      after?.(res.data.data);
      if(!('preview' in body && body.preview)) reload(x=>x+1);
    }catch(e){setError(errorText(e));}
    finally{setBusy(false);}
  },[]);
  const [search,setSearch]=useState('');
  const state=params.get('status')??'';
  const picked=data?.customers.find(c=>c.id===Number(params.get('customer')));
  const setState=(value:string)=>{const p=new URLSearchParams(params);p.set('status',value);setParams(p);};
  const list=data?.calls.filter(c=>(!picked||picked.name===c.customer)&&(!state||c.state===state) && [c.customer,c.site,c.number,c.technician,c.kind].join(' ').toLowerCase().includes(search.toLowerCase().trim()))??[];
  return <ServicePage title={directory?'Customer 360°':calls?'Service Calls':'AMC Maintenance Schedule'}
    subtitle={directory?'Service contacts, locations, installed equipment and visit history.':calls?'Review a site visit, assign a technician and record the outcome.':'Plan preventive visits for AMC and warranty equipment.'}
    actions={<div className="flex flex-wrap gap-2">
      {!directory&&<Link className="btn-secondary" to="/service/customers">Customer 360°</Link>}
      <button className="btn-secondary" onClick={()=>reload(x=>x+1)}><RefreshCw size={15}/>Refresh</button>
      <Link className="btn-primary" to={calls?'/service/amc':'/service/calls'}>{calls?<CalendarDays size={16}/>:<ClipboardList size={16}/>}{calls?'Plan visits':'Service calls'}</Link>
    </div>}>
    <div className="field-flow space-y-4">
      {data?.demo && <div className="svc-preview"><span><b>{data.storage??'Local demo'}</b> · {data.storage?'Saved in LocalDB.':'Temporary records.'} {data.sandbox?'Test phone enabled for WhatsApp OTP. Other messages simulated.':'SMS and WhatsApp are simulated. No messages leave this computer.'}</span>
        <button className="font-semibold inline-flex items-center gap-1" onClick={()=>setParams(id?{id:String(id),inbox:'Customer'}:{inbox:'Customer'})}><MessageCircle size={16}/>Demo inbox</button>
      </div>}
      {data && !data.demo && <p className="svc-preview">Messaging channels · {data.channels.join(', ')||'No provider configured'}</p>}
      {error && <div role="alert" className="field-error">{error}<button onClick={()=>setError('')} aria-label="Dismiss error">×</button></div>}
      {!data && !error && <p role="status">Loading service records…</p>}
      {data && <fieldset disabled={busy} className="min-w-0">
        {directory?<Customers data={data} run={run}/>:data.demo && params.has('inbox') ?
          <Inbox local={data.storage==="Portal test"} close={()=>setParams(id?{id:String(id)}:{})}/> : !calls ?
          data.create?<Planner data={data} run={run}/>:<p>Schedule creation requires Service.Create.</p> :
          selected && detail ? <Execution key={selected.id} call={selected} detail={detail} data={data} run={run} back={()=>setParams({})}/> :
          id ? <button className="btn-secondary" onClick={()=>setParams({})}>Back to calls</button> :
          <section className="panel">
            <div className="svc-filters">
              <select className="ctl" aria-label="Filter by customer" value={picked?.id??''} onChange={e=>setParams(e.target.value?{customer:e.target.value}:{})}>
                <option value="">All customers</option>{data.customers.map(c=><option key={c.id} value={c.id}>{c.name}</option>)}
              </select>
              <Search size={16}/><input className="ctl flex-1" aria-label="Find a service call" placeholder="Service no., site, customer or technician" value={search} onChange={e=>setSearch(e.target.value)}/>
              <select className="ctl" aria-label="Call status" value={state} onChange={e=>setState(e.target.value)}><option value="">All statuses</option>{options(unique([...data.calls.map(c=>c.state),...(state?[state]:[])]))}</select>
              <b>{list.length} visits</b>
            </div>
            {picked&&<div className="p-4"><Snapshot data={data} c={picked}/>{picked.active&&data.create&&<Link className="btn-primary mt-3" to={'/service/amc?customer='+picked.id+'&repair=1'}>New corrective call</Link>}</div>}
            {!list.length && <div className="py-12 text-center space-y-3"><ClipboardList className="mx-auto" size={28}/><h2>{data.calls.length?'No matching service calls':'No visits scheduled'}</h2>
              <Link className="btn-primary" to="/service/amc">Open schedule planner</Link></div>}
            {list.map(c=><Link key={c.id} className="field-row" to={'/service/calls?id='+c.id}>
              <span><b>{c.number}</b><small>{dateLabel(c.visitDate)}</small></span>
              <span>{c.customer}<small>{c.site} · {c.kind}</small></span>
              <span>{c.technician||'Unassigned'}</span>
              <span className="field-tag" data-state={c.state}>{c.state}</span>
            </Link>)}
          </section>}
      </fieldset>}
    </div>
  </ServicePage>;
}

function Inbox({local,close}:{local:boolean;close:()=>void}){
  const [to,setTo]=useState('Customer');
  const [mail,setMail]=useState<{channel:string;text:string}[]>([]);
  const [refresh,setRefresh]=useState(0);
  const [failed,setFailed]=useState(false);
  useEffect(()=>{
    const ctrl=new AbortController();
    setMail([]);setFailed(false);
    (local?apiClient.get('/service/local-inbox',{params:{to},signal:ctrl.signal}).then(r=>r.data.data):fetch('/demo/service-inbox?to='+to,{signal:ctrl.signal,cache:'no-store'}).then(r=>r.json())).then(rows=>{
      if(!Array.isArray(rows)) throw Error();
      if(!ctrl.signal.aborted)setMail(rows);
    }).catch(()=>{if(!ctrl.signal.aborted)setFailed(true);});
    return ()=>ctrl.abort();
  },[to,refresh,local]);
  return <section className="panel p-5 space-y-4 max-w-xl mx-auto">
    <h2>Simulated phones</h2>
    <div className="flex gap-2 flex-wrap">{['Customer','Technician'].map(p=><button key={p} className={to===p?'btn-primary':'btn-secondary'} onClick={()=>setTo(p)}>{p}</button>)}
    <button className="btn-secondary" onClick={()=>setRefresh(n=>n+1)}>Reload</button><button onClick={close}>Back</button></div>
    {!mail.length&&<p>{failed?'Demo inbox unavailable.':'No simulated messages yet.'}</p>}
    {mail.map((m,i)=><article key={i} className="field-bubble"><strong>{m.channel}</strong><p>{m.text}</p></article>)}
  </section>;
}

function Defaults({value,onChange}:{value:Settings;onChange:(s:Settings)=>void}){
  return <div className="field-grid">
    <label>First visit<input className="ctl" type="date" value={value.start} onChange={e=>onChange({...value,start:e.target.value})}/></label>
    <label>Frequency<select className="ctl" value={value.frequency} onChange={e=>onChange({...value,frequency:e.target.value})}>{options(['Weekly','Monthly','Quarterly','Half yearly','Yearly'])}</select></label>
    <label>Visits per asset<input className="ctl" type="number" min="1" max="104" value={value.count||''} onChange={e=>onChange({...value,count:Number(e.target.value)})}/></label>
    <label>Plan ends<input className="ctl" type="date" value={value.end} onChange={e=>onChange({...value,end:e.target.value})}/></label>
  </div>;
}

function Planner({data,run}:{data:Summary;run:Run}){
  const [query]=useSearchParams();
  const [customer,setCustomer]=useState(data.customers.find(c=>c.active&&c.id===Number(query.get('customer')))?.name??'');
  const current=data.customers.find(c=>c.name===customer&&c.active);
  const sites=data.sites.filter(s=>s.customerId===current?.id);
  const [code,selectSite]=useState('');
  const site=sites.find(s=>s.code===code)??sites[0];
  const onlyOrder=(name:string)=>{ const refs=unique(data.assets.filter(a=>a.customer===name).map(a=>a.orderNo));return refs.length===1?refs[0]:''; };
  const [order,setOrder]=useState(()=>onlyOrder(customer));
  const [loaded,setLoaded]=useState<Asset[]>([]);
  const [ids,setIds]=useState<number[]>([]);
  const [extra,setExtra]=useState<Record<number,Settings>>({});
  const today=new Date();
  const [base,setBase]=useState<Settings>({start:dayKey(today),frequency:'Weekly',count:4,end:dayKey(new Date(today.getFullYear()+1,today.getMonth(),today.getDate()))});
  const [preview,setPreview]=useState<Visit[]>([]);
  const [register,setRegister]=useState(query.has("register")||!data.assets.length);
  const [corrective,setCorrective]=useState(query.has('repair'));
  const [fault,setFault]=useState('');
  const orders=unique(data.assets.filter(a=>a.customer===customer).map(a=>a.orderNo));
  const saved=!!preview[0]?.id;
  function reset(){ setLoaded([]);setIds([]);setPreview([]);setExtra({}); }
  function replace(){return !loaded.length || saved || window.confirm('Replace the current asset selection and individual visit settings?');}
  function submit(isPreview:boolean){
    const lines=ids.map(assetId=>({assetId,...(corrective?{...base,count:1,end:base.start}:extra[assetId]??base)}));
    void run('schedule',{customer,orderNo:order,lines,preview:isPreview,fault:corrective?fault:null},out=>setPreview(out as Visit[]));
  }
  return <div className="space-y-4">
    {data.calls.length>0 && <div className="grid grid-cols-2 lg:grid-cols-4 gap-3">
      {['Planned','Assigned','In progress','Awaiting OTP'].map(state=>
        <Link key={state} to={'/service/calls?status='+encodeURIComponent(state)} className="panel p-3 flex justify-between items-center gap-1">
          <span className="field-tag" data-state={state}>{state}</span><strong className="text-lg">{data.calls.filter(c=>c.state===state).length}</strong>
        </Link>)}
    </div>}
    <section className="panel p-4 space-y-4">
      <div className="field-title"><h2>1 · Customer and installed assets</h2>
        {!current?<Link className="btn-secondary" to="/service/customers?edit=new">New customer</Link>:<button className="btn-secondary" onClick={()=>setRegister(!register)}><Plus size={14}/>{register?'Hide form':'Register asset'}</button>}</div>
      {current&&<Snapshot data={data} c={current}/>}
      {register && current && site && <form key={current.id} className="field-box space-y-3" onSubmit={e=>{
        e.preventDefault();
        if(!replace())return;
        const form={...values(e.currentTarget),customer,mobile:site.whatsApp,site:site.site,code:site.code,orderNo:String(values(e.currentTarget).orderNo)};
        void run('assets',form,()=>{reset();setCustomer(String(form.customer).trim());setOrder(String(form.orderNo).trim());setRegister(false);});
      }}>
        <div className="field-grid">
          <label>Installed location<select className="ctl" value={site.code} onChange={e=>selectSite(e.target.value)}>
            {sites.map(s=><option key={s.code} value={s.code}>{s.site} · {s.code}</option>)}</select></label>
          <label>WhatsApp for OTP<input readOnly className="ctl" value={site.whatsApp}/></label>
          {Object.entries({orderNo:'Portal sales order ref.',address:'Asset address',subLocation:'Sub-location',serial:'Serial number',item:'Item code',model:'Model',itemGroup:'Item group',assetType:'Type',capacity:'Capacity',description:'Item description',starts:'Coverage starts',ends:'Coverage ends'}).map(([name,label])=>{
            return <label key={name==='address'?site.code+'-address':name}>{label}<input className="ctl" name={name} required={!['itemGroup','assetType','capacity','description','subLocation'].includes(name)}
              defaultValue={name==='orderNo'?order:name==='address'?site.address:undefined}
              type={['starts','ends'].includes(name)?'date':name==='mobile'?'tel':'text'} placeholder={name==='mobile'?'+91…':undefined}/></label>;
          })}
          <label>Coverage<select className="ctl" name="coverage">{options(['AMC','Warranty'])}</select></label>
        </div>
        <button className="btn-primary">Save installed asset</button>
      </form>}
      <div className="field-grid">
        <label>Customer<select className="ctl" value={customer} onChange={e=>{if(replace()){reset();setCustomer(e.target.value);selectSite('');setOrder(onlyOrder(e.target.value));}}}>
          <option value="">Choose customer</option>{options(data.customers.filter(c=>c.active).map(c=>c.name))}</select></label>
        <label>Sales order<select className="ctl" value={order} disabled={!customer} onChange={e=>{if(replace()){reset();setOrder(e.target.value);}}}>
          <option value="">Choose order</option>{options(orders)}</select></label>
        <label>Visit type<select className="ctl" value={corrective?'Corrective':'Preventive'} onChange={e=>{setCorrective(e.target.value==='Corrective');setPreview([]);}}>{options(['Preventive','Corrective'])}</select></label>
        <button className="btn-primary self-end" disabled={!order} onClick={()=>{
          if(!replace())return;
          reset();
          const rows=data.assets.filter(a=>a.customer===customer&&a.orderNo===order);
          setLoaded(rows);setIds(rows.map(a=>a.id));
        }}>Load installed assets</button>
      </div>
      {!loaded.length && <p className="text-ink-secondary">Choose a portal order to load its equipment.{data.storage==='Portal test'?' Try TEST - Pune Heights · TEST-1001.':data.demo?' Try Sample Housing Society · SO-1001 for three water purifiers.':''}</p>}
    </section>
    {loaded.length>0 && <>
      <section className="panel p-4 space-y-4">
        <div className="field-title"><h2>2 · {corrective?'Corrective call':'Maintenance plan'}</h2>
          <span className="field-tag">{ids.length} of {loaded.length} assets</span></div>
        {corrective?<div className="field-grid">
          <label>Visit date<input className="ctl" type="date" value={base.start} onChange={e=>{setBase({...base,start:e.target.value});setPreview([]);}}/></label>
          <label className="sm:col-span-2">Reported fault<input className="ctl" value={fault} onChange={e=>{setFault(e.target.value);setPreview([]);}}/></label>
        </div>:<Defaults value={base} onChange={s=>{setBase(s);setPreview([]);}}/>}
        <div className="divide-y divide-border">
          {loaded.map(a=><div key={a.id} className="py-3">
            <div className="field-asset">
              <label className="flex items-center gap-3">
                <input type="checkbox" checked={ids.includes(a.id)} onChange={e=>{setIds(e.target.checked?[...ids,a.id]:ids.filter(x=>x!==a.id));setPreview([]);}}/>
                <span><b>{a.model}</b><small>{a.serial} · {a.item}</small></span>
              </label>
              <span>{a.site} · {a.address}<small>{a.subLocation}</small></span>
              <span><b>{a.coverage}</b><small>{dateLabel(a.starts)} – {dateLabel(a.ends)}</small></span>
              {!corrective && <button className="btn-secondary" onClick={()=>{
                const copy={...extra};if(copy[a.id])delete copy[a.id];else copy[a.id]={...base};setExtra(copy);setPreview([]);
              }}>{extra[a.id]?'Use defaults':'Customize'}</button>}
            </div>
            {!corrective && extra[a.id] && <div className="field-box mt-3"><Defaults value={extra[a.id]} onChange={s=>{setExtra({...extra,[a.id]:s});setPreview([]);}}/></div>}
          </div>)}
        </div>
        <button className="btn-primary" disabled={!ids.length||!base.start||saved||(corrective&&!fault.trim())} onClick={()=>submit(true)}><CalendarDays size={16}/>Preview schedule</button>
      </section>
      {!!preview.length && <section className="panel p-4 space-y-3">
        <div className="field-title"><h2>3 · {saved?'Saved visits':'Review grouped visits'}</h2>
          <span className="field-tag">{preview.length} site visits · {preview.reduce((n,v)=>n+v.serials.length,0)} asset services</span>
        </div>
        {!saved && <button className="btn-primary" onClick={()=>submit(false)}>Generate schedule</button>}
        {preview.map((v,i)=><div key={i} className="field-row">
          <b>{dateLabel(v.date)}</b><span>{v.site}<small>{v.serials.join(' · ')}</small></span>
          <span>{v.number||'Preview'}</span>
          {v.id && <Link className="btn-secondary" to={'/service/calls?id='+v.id}>Open call</Link>}
        </div>)}
      </section>}
    </>}
  </div>;
}

function Execution({call:c,detail:d,data,run,back}:{call:Call;detail:Detail;data:Summary;run:Run;back:()=>void}){
  const act=(action:string,fields:object={})=>run(c.id+'/action',{action,version:c.version,...fields});
  const [geo,setGeo]=useState('');
  const [finding,setFinding]=useState(false);
  const mine=c.technician===data.me && data.edit;
  const active=c.state==='In progress';
  const canAssign=data.assign && ['Planned','Assigned'].includes(c.state);
  const remaining=d.lines.filter(l=>l.outcome!=='Serviced').length;
  function locate(){
    setFinding(true);
    const failed=()=>{setFinding(false);setGeo('Location unavailable. Enter the reason below.');};
    if(!navigator.geolocation){failed();return;}
    navigator.geolocation.getCurrentPosition(({coords})=>{
      setFinding(false);
      void act(active?'Check out':'Check in',{latitude:coords.latitude,longitude:coords.longitude});
    },failed,{timeout:8000});
  }
  return <div className="space-y-4">
    <div className="field-title">
      <button className="btn-secondary" onClick={back}>← All calls</button>
      <span className="field-tag" data-state={c.state}>{c.state}</span>
    </div>
    <section className="panel p-5 space-y-3">
      <div className="field-title"><h2>{c.number} · {c.customer}</h2><b>{dateLabel(c.visitDate)}</b></div>
      <div className="flex gap-4 flex-wrap text-ink-secondary"><span>{c.kind}</span><span>{c.site}</span><span>{c.technician??'Unassigned'}</span>
        <span>WhatsApp · •••• {d.lines[0]?.mobileSuffix}</span><span>{d.lines.length-remaining} of {d.lines.length} serviced</span></div>
      {c.reason && <p>{c.reason}</p>}
      <progress className="w-full h-2 accent-teal-600" max={d.lines.length} value={d.lines.length-remaining} aria-label="Assets serviced"/>
    </section>
    {data.customers.filter(x=>x.name===c.customer).map(x=><section key={x.id} className="panel p-4"><Snapshot data={data} c={x} siteCode={c.code}/></section>)}
    <div className="field-columns">
      <div className="space-y-4">
        <h2>Installed assets</h2>
        {d.lines.map(l=><section key={l.id} className="panel p-4 space-y-3">
          <div className="field-title"><h2>{l.model} · {l.serial}</h2><span className="field-tag" data-state={l.outcome}>{l.outcome}</span></div>
          <p className="flex gap-1 items-center"><MapPin size={14}/>{l.address} · {l.subLocation}</p>
          <p className="text-ink-secondary">{l.orderNo} · {l.coverage} · {l.frequency} · {dateLabel(l.starts)} – {dateLabel(l.ends)}</p>
          <details><summary>Equipment details</summary><p>{[l.item,l.itemGroup,l.assetType,l.capacity,l.description].filter(Boolean).join(' · ')}</p></details>
          {mine && active ? <form className="space-y-2" onSubmit={e=>{e.preventDefault();void act('Inspection',{...values(e.currentTarget),assetId:l.id});}}>
            <label>Inspection result<select name="outcome" className="ctl" defaultValue={l.outcome}>{options(['Pending','Serviced','Follow-up'])}</select></label>
            <label>Work performed<input name="notes" className="ctl" required maxLength={500} defaultValue={l.notes??''}/></label>
            <label>Follow-up<input name="followUp" className="ctl" maxLength={400} defaultValue={l.followUp??''}/></label>
            <button className="btn-secondary">Save inspection</button>
          </form>:<p>{l.notes} {l.followUp}</p>}
        </section>)}
        {mine && active && <form className="panel p-4 space-y-3" onSubmit={e=>{
          e.preventDefault(); const f=values(e.currentTarget);
          void act(String(f.movement),{item:f.item,quantity:Number(f.quantity)});
        }}>
          <h2>Visit materials</h2>
          <div className="field-grid">
            <label>Movement<select name="movement" className="ctl">{options(['Issue','Return'])}</select></label>
            <label>Part code<input required name="item" className="ctl"/></label>
            <label>Quantity<input name="quantity" required type="number" min={1} defaultValue={1} className="ctl"/></label>
            <button className="btn-secondary self-end">Record</button>
          </div>
          <small>Visit log only. Warehouse balances are unchanged.</small>
        </form>}
      </div>
      <div className="space-y-4">
        <h2>Visit actions</h2>
        {canAssign && <form className="panel p-4 space-y-3" onSubmit={e=>{e.preventDefault();void act('Assign',values(e.currentTarget));}}>
          <label>Internal technician<select className="ctl" required name="technician" defaultValue={c.technician??(data.demo?data.me:'')}>
            <option value="">Choose employee</option>{options(data.staff)}</select></label>
          <label>Technician mobile<input className="ctl" type="tel" name="mobile" required placeholder="+91…" defaultValue={data.demo?'+12025550102':''}/></label>
          <small>Signed in as {data.me}. Only the assigned account can perform the visit.</small>
          <button className="btn-primary"><Wrench size={15}/>{c.technician?'Reassign':'Assign technician'}</button>
        </form>}
        {c.state==='Closed'?<section className="panel p-4 space-y-3">
          <h2 className="flex items-center gap-2"><ShieldCheck size={18}/>Customer verified</h2>
          <button className="btn-secondary" onClick={()=>window.print()}>Print service report</button>
        </section>:mine && (active||c.state==='Assigned')?
          <section className="panel p-4 space-y-3">
            <h2>{active?'Finish visit':'Start visit'}</h2>
            {active && remaining>0 ? <p>{remaining} outstanding. Save all inspections before check-out.</p>:<>
              <button className="btn-primary" disabled={finding} onClick={locate}>{finding?'Locating…':active?'Check out with GPS':'Check in with GPS'}</button>
              {geo && <p>{geo}</p>}
              <details open={!!geo}><summary>GPS unavailable</summary>
                <form className="space-y-2 mt-2" onSubmit={e=>{e.preventDefault();void act(active?'Check out':'Check in',values(e.currentTarget));}}>
                  <label>Reason<input className="ctl" required name="notes"/></label>
                  <button disabled={finding} className="btn-secondary">{active?'Check out':'Check in'} with reason</button>
                </form>
              </details>
            </>}
          </section>:mine && ['Work completed','Awaiting OTP'].includes(c.state)?
          <section className="panel p-4 space-y-3">
            <h2>Customer approval</h2>
            <p>{data.demo&&!data.sandbox?'The simulated WhatsApp code appears in Demo inbox → Customer.':'Send a verification code to the registered customer via WhatsApp.'}</p>
            <button className="btn-secondary" disabled={!data.channels.includes('WhatsApp')} onClick={()=>act('Request OTP')}>{c.state==='Awaiting OTP'?'Resend OTP':'Request WhatsApp OTP'}</button>
            {c.state==='Awaiting OTP' && <form className="space-y-3" onSubmit={e=>{e.preventDefault();void act('Verify',values(e.currentTarget));}}>
              <label>Customer OTP<input className="ctl" type="password" required autoComplete="off" inputMode="numeric" name="otp" maxLength={6} pattern="[0-9]{6}"/></label>
              <small>Expires in five minutes. Wait one minute to resend.</small>
              <button className="btn-primary">Verify and close</button>
            </form>}
            <details><summary>Customer requests rework</summary>
              <form className="space-y-2 mt-2" onSubmit={e=>{e.preventDefault();void act('Rework',values(e.currentTarget));}}>
                <label>Reason<input className="ctl" required name="notes"/></label><button className="btn-secondary">Reopen inspections</button>
              </form>
            </details>
          </section>:!canAssign && <p>Only the assigned employee can update this visit.</p>}
        <details className="panel p-4" open>
          <summary>Message log · {d.messages.length}</summary>
          {d.messages.map((m,i)=><div key={i} className="field-log"><div>{m.eventName}<small>{m.recipient} · {m.channel}</small></div><small>{m.status}</small></div>)}
        </details>
        <section className="panel p-4"><h2>Activity</h2>
          {d.history.map((h,i)=><div key={i} className="field-log"><div><b>{h.eventName}</b>
            <small>{h.actor} · {new Date(h.recorded+'Z').toLocaleString()}</small>
            {h.details&&<small>{h.details}</small>}
            {h.latitude!=null&&<small>{h.latitude}, {h.longitude}</small>}
          </div>{h.item&&<b>{h.item} {h.quantity}</b>}</div>)}
        </section>
      </div>
    </div>
  </div>;
}
