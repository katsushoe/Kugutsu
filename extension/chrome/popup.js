const el = id => document.getElementById(id);
let tab, timer, waiting = false, revision = 0;
function fail() {
  el('error').hidden = false;
  el('error').textContent = '接続できません。対応版の Kugutsu を起動し、ページを確認して再度許可してください。';
}
async function send(kind) {
  const current = ++revision;
  clearTimeout(timer);
  if (kind === 'allow') { waiting = true; el('error').hidden = true; }
  if (kind.startsWith('stop')) waiting = false;
  const state = await chrome.runtime.sendMessage({kind,id:tab.id,url:tab.url,write:el('write').checked});
  if (current !== revision) return;
  if (state.error) return fail();
  el('count').textContent = '許可中のページ　' + state.count;
  el('stopAll').disabled = !state.count;
  el('stop').hidden = !state.mode;
  el('status').textContent = !state.mode ? '未許可' : !state.ready ? '接続中…' :
    state.mode === 'RW' ? '入力・クリックを許可中' : '読み取りを許可中';
  if (state.mode && state.ready) el('status').textContent += '　ID ' + state.shortId;
  if (waiting && !state.mode) fail();
  if (state.ready && state.mode) { waiting = false; el('error').hidden = true; }
  if (state.count) timer = setTimeout(() => send('status').catch(fail),500);
}
async function init() {
  [tab] = await chrome.tabs.query({active:true,currentWindow:true});
  const valid = tab && !tab.incognito && /^https?:\/\//.test(tab.url);
  el('site').textContent = valid ? new URL(tab.url).origin : 'このページは対象外です';
  el('write').onchange = () => {
    el('warning').hidden = !el('write').checked;
    el('allow').textContent = el('write').checked ? '読み取り・入力・クリックを許可' : 'このページの読み取りを許可';
  };
  for (const id of ['allow','stop','stopAll']) el(id).onclick = () => send(id).catch(fail);
  await send('status');
  el('allow').disabled = el('write').disabled = !valid;
}
init().catch(fail);
