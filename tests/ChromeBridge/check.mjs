import {createRequire} from 'node:module';
import {spawn} from 'node:child_process';
import {once} from 'node:events';
import {createServer} from 'node:http';
import {createInterface} from 'node:readline';
import {setTimeout as delay} from 'node:timers/promises';
import assert from 'node:assert/strict';
import path from 'node:path';

const [root,exe,id] = process.argv.slice(2);
const {default:puppeteer} = await import(await import('node:url').then(({pathToFileURL}) =>
  pathToFileURL(createRequire(path.resolve('.local/chrome-check/package.json')).resolve('puppeteer-core')).href));
const server = createServer((req,res) => {
  res.setHeader('Content-Type','text/html; charset=utf-8');
  res.end('<main><h1>Local sample</h1><input id="q"><input type="password"><button id="go" onclick="document.querySelector(' +
    "'h1').innerText=document.querySelector('#q').value" + '">Apply</button></main>');
});
server.listen(0,'127.0.0.1');
await once(server,'listening');
const url = 'http://127.0.0.1:'+server.address().port;
const app = spawn(path.join(root,'bin','Kugutsu.exe'),[],{stdio:['pipe','pipe','inherit'],windowsHide:true});
const replies = createInterface({input:app.stdout})[Symbol.asyncIterator]();
async function receive(){
  const timeout = AbortSignal.timeout(45000);
  return Promise.race([replies.next().then(r=>r.value),once(timeout,'abort').then(()=>{throw Error('bridge timeout')})]);
}
async function call(name,args={}){
  app.stdin.write(JSON.stringify({name:'chrome.'+name,args})+'\n');
  return JSON.parse(await receive());
}
let browser;
try {
  assert.equal(await receive(),'ready');
  assert.equal((await call('list')).error,'BROWSER_CONNECTION_LOST');
  assert.equal((await call('eval')).error,'INVALID_ARGUMENT');
  console.log('PASS offline, schema and frame limits');
  browser=await puppeteer.launch({executablePath:exe,headless:true,pipe:true,timeout:90000,
    enableExtensions:[path.join(root,'extension')],userDataDir:path.join(root,'profile')});
  const page=await browser.newPage();
  await page.goto(url+'/one');
  const other=await browser.newPage();
  await other.goto(url+'/two');
  const ext=(await browser.extensions()).get(id);
  assert.ok(ext,'extension missing');
  async function openPopup(target){
    for (const old of await ext.pages()) {
      if (!old.isClosed() && old.url().endsWith('/popup.html')) await old.close().catch(()=>{});
    }
    await target.bringToFront();
    await delay(300);
    await ext.triggerAction(target);
    for(let i=0;i<100;i++){
      const popup=(await ext.pages()).find(p=>p.url().endsWith('/popup.html'));
      if(!popup){await delay(150);continue;}
      try { await popup.waitForSelector('#allow:enabled'); }
      catch(e){ if(popup.isClosed())continue;throw e; }
      return popup;
    }
    throw Error('popup unavailable');
  }
  async function allow(write){
      const popup=await openPopup(page);
      if(write) await popup.click('#write');
      await popup.click('#allow');
      await popup.waitForFunction(expected=>document.querySelector('#status').textContent.startsWith(expected) ||
        !document.querySelector('#error').hidden,{polling:200},write?'入力・クリックを許可中':'読み取りを許可中');
      assert.ok(await popup.$('#error[hidden]'));
      const status=await popup.$eval('#status',e=>e.textContent);
      if(write) await popup.screenshot({path:path.join(root,'popup.png')});
      await other.bringToFront();
      const listing=await call('list');
      assert.ok(listing.tabs,JSON.stringify(listing));
      const {tabs}=listing;
      assert.equal(tabs.length,1);
      assert.ok(status.endsWith(tabs[0].tabId.slice(0,8)));
      assert.equal(tabs[0].write,write);
      assert.equal(tabs[0].origin,url);
      return tabs[0].tabId;
  }
  const read=await allow(false);
  assert.equal((await call('read',{tabId:read,selector:'h1'})).text,'Local sample');
  assert.equal((await call('fill',{tabId:read,selector:'#q',text:'deny'})).error,'ACCESS_DENIED');
  console.log('PASS read-only');
  const tabId=await allow(true);
  assert.notEqual(tabId,read);
  assert.equal((await call('read',{tabId:read,selector:'h1'})).error,'BROWSER_TAB_NOT_FOUND');
  assert.equal((await call('fill',{tabId,selector:'input',text:'deny'})).error,'DOM_ELEMENT_AMBIGUOUS');
  assert.equal((await call('fill',{tabId,selector:'input[type=password]',text:'deny'})).error,'ACCESS_DENIED');
  assert.equal((await call('fill',{tabId,selector:'#q',text:'Kugutsu'})).filled,true);
  assert.equal((await call('click',{tabId,selector:'#go'})).clickSent,true);
  assert.equal((await call('read',{tabId,selector:'h1'})).text,'Kugutsu');
  assert.equal(await other.evaluate(()=>document.visibilityState),'visible');
  assert.equal(await other.$eval('#q',e=>e.value),'');
  assert.equal(await page.evaluate(()=>document.visibilityState),'hidden');
  console.log('PASS inactive read/fill/click, visible tab unchanged, stale ID, ambiguous match and password blocked');
  const second=await openPopup(other);
  await second.click('#allow');
  await second.waitForSelector('#stop:not([hidden])');
  const both=await call('list');
  assert.equal(both.tabs.length,2);
  const secondId=both.tabs.find(t=>t.tabId!==tabId).tabId;
  assert.equal((await call('read',{tabId:secondId,selector:'h1'})).text,'Local sample');
  assert.equal((await call('read',{tabId,selector:'h1'})).text,'Kugutsu');
  await second.click('#stop');
  await second.waitForSelector('#stop[hidden]');
  assert.equal((await call('list')).tabs.length,1);
  assert.equal((await call('read',{tabId:secondId,selector:'h1'})).error,'BROWSER_TAB_NOT_FOUND');
  console.log('PASS two tabs and individual revocation');
  await page.reload();
  await delay(700);
  assert.ok(['BROWSER_CONNECTION_LOST','BROWSER_TAB_NOT_FOUND'].includes((await call('read',{tabId,selector:'h1'})).error));
  console.log('PASS reload revokes permission');
} catch(error) {
  console.error(error);
  process.exitCode=1;
} finally {
  app.stdin.end();
  if(app.exitCode===null) { const t=setTimeout(()=>app.kill(),5000); t.unref(); }
  if(browser) await browser.close();
  server.close();
}
