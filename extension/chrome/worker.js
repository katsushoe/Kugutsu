const grants = new Map();
let port;
let ready = false;

function clear(tabId) {
  if (!grants.delete(tabId)) return;
  chrome.action.setBadgeText({tabId, text: ''}).catch(() => {});
  if (!grants.size && port) {
    port.disconnect();
    port = undefined;
    ready = false;
  }
}
chrome.tabs.onRemoved.addListener(clear);
chrome.tabs.onReplaced.addListener((_, oldId) => clear(oldId));
chrome.tabs.onUpdated.addListener((id, change) => {
  if (change.status === 'loading' || change.url || change.discarded) clear(id);
});

// Runs in the extension's isolated world. Never evaluate code received from a client.
function operate(url, action, args, expires) {
  if (location.href !== url || window !== top || document.prerendering) return {error:'BROWSER_TAB_NOT_FOUND'};
  if (Date.now() >= expires) return {error:'TIMEOUT'};
  const {selector, text} = args;
  if (typeof selector !== 'string' || !selector || selector.length > 512) return {error:'INVALID_ARGUMENT'};
  let nodes;
  try { nodes = document.querySelectorAll(selector); } catch { return {error:'INVALID_ARGUMENT'}; }
  if (!nodes.length) return {error:'DOM_ELEMENT_NOT_FOUND'};
  if (nodes.length !== 1) return {error:'DOM_ELEMENT_AMBIGUOUS'};
  const el = nodes[0];
  if (!(el instanceof HTMLElement) || !el.getClientRects().length ||
      getComputedStyle(el).visibility !== 'visible' || el.closest('[hidden],[inert]'))
    return {error:'DOM_ELEMENT_NOT_INTERACTABLE'};
  if (el.matches('input[type=password],input[type=file]')) return {error:'ACCESS_DENIED'};
  if (action === 'read') return {data:{text:el.innerText.slice(0,8192)}};
  if (el.matches(':disabled,[aria-disabled=true]')) return {error:'DOM_ELEMENT_NOT_INTERACTABLE'};
  if (action === 'fill') {
    if (typeof text !== 'string' || text.length > 4096) return {error:'INVALID_ARGUMENT'};
    if (!(el instanceof HTMLTextAreaElement || (el instanceof HTMLInputElement &&
        ['text','search','url','email','tel'].includes(el.type))) || el.readOnly)
      return {error:'DOM_ELEMENT_NOT_INTERACTABLE'};
    el.value = text;
    el.dispatchEvent(new Event('input',{bubbles:true}));
    el.dispatchEvent(new Event('change',{bubbles:true}));
    return el.value === text ? {data:{filled:true}} : {error:'DOM_ELEMENT_NOT_INTERACTABLE'};
  }
  if (action !== 'click') return {error:'INVALID_ARGUMENT'};
  el.click();
  return {data:{clickSent:true}};
}

async function handle({action,args,expires}) {
  if (!Number.isSafeInteger(expires) || Date.now() >= expires) return {error:'TIMEOUT'};
  if (action === 'list') return {data:{tabs:[...grants.values()].map(({tabId,origin,write}) => ({tabId,origin,write}))}};
  const entry = [...grants.entries()].find(([,g]) => g.tabId === args.tabId);
  if (!entry) return {error:'BROWSER_TAB_NOT_FOUND'};
  const [id,g] = entry;
  if (!['read','fill','click'].includes(action) || (action !== 'read' && !g.write)) return {error:'ACCESS_DENIED'};
  try {
    const [frame] = await chrome.scripting.executeScript({
      target:{tabId:id,documentIds:[g.documentId]}, func:operate, args:[g.url,action,args,expires]
    });
    if (grants.get(id) === g && frame?.documentId === g.documentId && frame.result) return frame.result;
  } catch { /* Navigation or revoked host access. */ }
  if (grants.get(id) === g) clear(id);
  return {error:'BROWSER_TAB_NOT_FOUND'};
}

function connect() {
  if (port) return;
  const channel = chrome.runtime.connectNative('com.akatsukisoft.kugutsu');
  port = channel;
  channel.onDisconnect.addListener(() => {
    if (chrome.runtime.lastError) console.warn(chrome.runtime.lastError.message);
    if (port !== channel) return;
    port = undefined;
    ready = false;
    [...grants.keys()].forEach(clear);
  });
  channel.onMessage.addListener(async msg => {
    if (port !== channel) return;
    if (msg.ready === true) { ready = true; return; }
    if (!ready || typeof msg.id !== 'string') return;
    const result = await handle(msg).catch(() => ({error:'ACCESS_DENIED'}));
    if (port === channel) channel.postMessage({id:msg.id,...result});
  });
}

async function popup(msg) {
  if (msg.kind === 'stopAll') [...grants.keys()].forEach(clear);
  if (msg.kind === 'stop') clear(msg.id);
  if (msg.kind === 'allow') {
    const tab = await chrome.tabs.get(msg.id);
    if (!tab.active || tab.incognito || tab.url !== msg.url ||
        !/^https?:\/\//.test(tab.url) || (!grants.has(tab.id) && grants.size >= 16))
      throw new Error('unavailable');
    const [frame] = await chrome.scripting.executeScript({target:{tabId:tab.id},func:() => location.href});
    if (!frame?.documentId || frame.result !== tab.url) throw new Error('changed');
    const write = msg.write === true;
    grants.set(tab.id,{tabId:crypto.randomUUID(),origin:new URL(tab.url).origin,
      documentId:frame.documentId,url:tab.url,write});
    await chrome.action.setBadgeText({tabId:tab.id,text:write?'RW':'R'});
    connect();
  }
  return {count:grants.size,mode:grants.has(msg.id)?(grants.get(msg.id).write?'RW':'R'):'',
    shortId:grants.get(msg.id)?.tabId.slice(0,8),ready};
}
chrome.runtime.onMessage.addListener((msg,sender,reply) => {
  if (sender.id !== chrome.runtime.id || sender.url !== chrome.runtime.getURL('popup.html')) return false;
  popup(msg).then(reply,() => reply({error:true}));
  return true;
});
