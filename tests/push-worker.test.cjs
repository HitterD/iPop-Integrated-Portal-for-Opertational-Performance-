const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const assert = require('node:assert/strict');
const source = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/sw.js'), 'utf8');
let now = 100000, windows = [], shown = [], notifications = [], cache = new Map();
const events = {};
async function message(data) { let task, reply; events.message({data,source:{url:'https://ipop.test/dashboard'},ports:[{postMessage(r){reply=r;}}],waitUntil(p){task=p;}}); await task; return reply; }
const context = { URL, Response, Date: class extends Date { static now() { return now; } },
  caches: { async open() { return { async match(k) { const r = cache.get(k); return r ? r.clone() : null; }, async put(k,r) { cache.set(k,r); }, async keys() { return [...cache.keys()].map(url=>({url})); }, async delete(k) { return cache.delete(k.url ?? k); } }; } },
  self: { location: {origin:'https://ipop.test'}, addEventListener(n,h) { events[n] = h; }, skipWaiting() {},
    clients: { async matchAll() { return windows; }, async claim() {} },
    registration: { scope: 'https://ipop.test/', async getNotifications() { return notifications; }, async showNotification(title, options) { shown.push({title, options}); } }
  }
};
context.importScripts = f => vm.runInContext(fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot', f.split('?')[0]), 'utf8'), context);
vm.createContext(context);vm.runInContext(source, context);
async function push(d) { let task; events.push({data:{json:()=>d},waitUntil(p){task=p;}}); await task; }
(async()=>{
  windows = [{focused:true,visibilityState:'visible'}];
  await push({kind:'chat',tag:'chat:a',title:'A'}); assert.equal(shown.length,0);
  windows = [{focused:false,visibilityState:'hidden'}];
  await push({kind:'chat',tag:'chat:a',title:'A'}); assert.equal(shown.length,1);assert.equal(shown[0].options.silent,false);assert.equal(shown[0].options.renotify,true);
  now += 1000;notifications = [{data:{more:0}}];await push({kind:'chat',tag:'chat:a',title:'A'});
  assert.equal(shown.at(-1).options.silent,true);assert.equal(shown.at(-1).options.renotify,false);
  now += 30000;await push({kind:'chat',tag:'chat:a',title:'A'});assert.equal(shown.at(-1).options.silent,false);
  windows=[];await push({kind:'call',tag:'call:a',title:'Call',requireInteraction:true});assert.equal(shown.at(-1).options.renotify,true);assert.equal(shown.at(-1).options.silent,false);
  // Phones: a call rings like a call (long repeating vibration), a chat buzzes briefly.
  assert.ok(Array.from(shown.at(-1).options.vibrate||[]).length>=6,'call toast vibrates like a ring');
  now += 60000;windows=[];notifications=[];await push({kind:'chat',tag:'chat:v',title:'V'});assert.deepEqual(Array.from(shown.at(-1).options.vibrate),[200,100,200]);
  windows=[{focused:true,visibilityState:'visible'}];await push({kind:'test',title:'Test'});assert.equal(shown.at(-1).title,'Test');
  let repaired=false,task;windows=[{postMessage(m){repaired=m.type==='ipop-push-repair';}}];events.pushsubscriptionchange({waitUntil(p){task=p;}});await task;assert.ok(repaired);
  notifications=[];
  const reply=await message({type:'ipop-push-binding',v:1,acct:'a'.repeat(16),gen:100,optedOut:false});assert.equal(reply.accepted,true);
  const before=shown.length;windows=[];await push({kind:'chat',acct:'b'.repeat(16),tag:'chat:b',title:'Private'});assert.equal(shown.length,before);
  await message({type:'ipop-push-preferences',v:1,soundEnabled:false,volume:1});await push({kind:'chat',acct:'a'.repeat(16),tag:'chat:c',title:'A'});assert.equal(shown.at(-1).options.silent,true);
  await message({type:'ipop-push-binding',v:1,acct:null,gen:101,optedOut:true});await push({kind:'test',acct:'a'.repeat(16),title:'Stale'});assert.equal(shown.at(-1).title,'A');
  const stale=await message({type:'ipop-push-binding',v:1,acct:'a'.repeat(16),gen:99,optedOut:false});assert.equal(stale.accepted,false);
  await message({type:'ipop-push-binding',v:1,acct:'a'.repeat(16),gen:102,optedOut:false});
  context.self.registration.showNotification=async()=>{throw new Error('OS denied');};
  await push({kind:'test',acct:'a'.repeat(16),title:'Test'});
  const health=await message({type:'ipop-push-hello',v:1});assert.equal(health.lastResult.outcome,'notification-failed');
  for(let i=0;i<105;i++)await vm.runInContext(`pushState('alert:room${i}',{at:Date.now()})`,context);
  assert.ok([...cache.keys()].filter(k=>k.includes('alert%3A')).length<=100);
  // Signed in without "Keep me signed in": the worker looks for an open iPop tab and tells the server.
  const reports=[];context.fetch=async(url,init)=>{reports.push([url,JSON.parse(init.body)]);};context.setTimeout=f=>f();
  context.self.registration.showNotification=async(title,options)=>{shown.push({title,options});};
  const check=async(tabCheck,urls)=>{windows=urls.map(url=>({url,focused:false,visibilityState:'hidden',got:[],postMessage(m){this.got.push(m);}}));const n=shown.length;reports.length=0;
    await push({kind:'notif',acct:'a'.repeat(16),tag:'n',title:'N',tabCheck,deliveryId:'d1',apiBase:'https://api.test'});return shown.length-n;};
  assert.equal(await check(undefined,[]),1);assert.equal(reports.length,0);
  assert.equal(await check('report',[]),1);assert.deepEqual(reports,[['https://api.test/api/push/tab',{deliveryId:'d1',open:false,gone:false}]]);
  assert.equal(await check('require',['https://ipop.test/chat']),1);assert.equal(reports[0][1].open,true);
  assert.equal(await check('require',[]),0);
  assert.equal(await check('require',['https://ipop.test/login']),0,'a sign-in page is nobody\'s open tab');
  let cookie={name:'ipop-tab'};context.self.cookieStore={get:async()=>cookie};
  assert.equal(await check('report',[]),1,'discarded tab: the cookie is still there');
  cookie=null;assert.equal(await check('report',[]),0,'browser restarted');assert.equal(reports[0][1].gone,true);
  assert.equal(await check('report',['https://ipop.test/chat']),1);assert.equal(reports[0][1].gone,false);
  windows=[];reports.length=0;await message({type:'ipop-tab-closing',v:1,session:'s1',apiBase:'https://api.test'});assert.equal(reports.length,0,'last tab: the page\'s own report stands');
  const other={url:'https://ipop.test/mail',got:[],postMessage(m){this.got.push(m);}};windows=[other];
  await message({type:'ipop-tab-closing',v:1,session:'s1',apiBase:'https://api.test'});
  assert.deepEqual(reports,[['https://api.test/api/push/tab',{session:'s1',open:true}]]);assert.equal(other.got[0].type,'ipop-push-repair');
  // A deleted message closes its own toast, not the one of a newer message in the same chat.
  const toast=messageId=>({data:{messageId},closed:false,close(){this.closed=true;}});
  const closes=async(d,...list)=>{notifications=list;await push({kind:'close',tag:'chat:r',...d});return list.map(n=>n.closed);};
  assert.deepEqual(await closes({messageId:'m1'},toast('m1')),[true]);
  assert.deepEqual(await closes({messageId:'m1'},toast('m2')),[false]);
  assert.deepEqual(await closes({messageId:'m1'},toast(undefined)),[true]);
  assert.deepEqual(await closes({},toast('m2')),[true]);
  notifications=[];context.self.registration.showNotification=async(title,options)=>{shown.push({title,options});};
  await push({kind:'chat',acct:'a'.repeat(16),tag:'chat:r',title:'R',messageId:'m9'});assert.equal(shown.at(-1).options.data.messageId,'m9');
  // A KPI mail (sound "none") is shown without sound or vibration; any other notification still sounds.
  windows=[];await message({type:'ipop-push-preferences',v:1,soundEnabled:true,volume:1});
  const mail=async sound=>{const n=shown.length;await push({kind:'notif',acct:'a'.repeat(16),tag:'notif:m',title:'M',sound});assert.equal(shown.length,n+1);return shown.at(-1).options;};
  let o=await mail('none');assert.equal(o.silent,true);assert.equal(o.vibrate,undefined,'silent with vibrate is refused by the browser');
  for(const s of [undefined,'normal','long']){o=await mail(s);assert.equal(o.silent,false);assert.deepEqual(Array.from(o.vibrate),[200,100,200]);}
  // A meeting ring rings like a call, with its own buttons; Decline is a POST, Join a page inside iPop.
  await push({kind:'meeting-ring',acct:'a'.repeat(16),tag:'meeting:1',title:'Ring',requireInteraction:true,actionToken:'tok',apiBase:'https://api.test',url:'/calls?meeting=1&join=1'});
  o=shown.at(-1).options;assert.equal(o.requireInteraction,true);assert.equal(o.silent,false);assert.deepEqual(Array.from(o.actions,x=>x.title),['Join','Decline']);assert.ok(o.vibrate.length>=6);
  const click=async action=>{let task;events.notificationclick({action,notification:{data:o.data,close(){}},waitUntil(p){task=p;}});await task;};
  const opened=[];context.self.clients.openWindow=async u=>{opened.push(u);};reports.length=0;
  await click('tolak');assert.deepEqual(reports,[['https://api.test/api/push/meeting-ring-action',{token:'tok',action:'decline'}]]);assert.equal(opened.length,0);
  await click('jawab');assert.deepEqual(opened,['https://ipop.test/calls?meeting=1&join=1']);assert.equal(reports.length,1);
  console.log('Push worker tests passed: focus/background/cooldown, calls, repair, account privacy, preferences, failure diagnostics, bounded state.');
})().catch(e=>{console.error(e);process.exitCode=1;});
