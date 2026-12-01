// 前端逻辑测试（开发用，需要 Node.js）：
//   node page-logic-test.js
// 用最小假 DOM 跑一遍 page.html 里的脚本，验证：
//   历史加载 / 增量轮询 / 另一端清空复位 / 发送 / 本端清空 / 主题切换
const fs = require('fs');
const path = require('path');

const html = fs.readFileSync(path.join(__dirname, 'page.html'), 'utf8');
const m = html.match(/<script>([\s\S]*?)<\/script>/);
if (!m) { console.error('page.html 里没找到 <script>'); process.exit(1); }
let js = m[1];
js += '\n;return { send: send, sendText: sendText, poll: poll, doClear: doClear, applyTheme: applyTheme, ST: ST, BN: BN };';

// ---------- 假 DOM ----------
function El(tag) {
  const el = {
    tagName: tag, className: '', id: '', style: {}, children: [], _text: '', _html: '',
    scrollHeight: 1000, scrollTop: 1000, clientHeight: 100,
    value: '', placeholder: '', disabled: false, files: [],
    focus() { }, click() { },
    addEventListener() { },
    setAttribute(k, v) { el['_attr_' + k] = v; },
    getAttribute(k) { return el['_attr_' + k]; },
    appendChild(c) { c.parentNode = el; el.children.push(c); return c; },
    removeChild(c) { const i = el.children.indexOf(c); if (i >= 0) { el.children.splice(i, 1); c.parentNode = null; } return c; },
    get firstChild() { return el.children[0] || null; },
    set textContent(v) { el._text = String(v); el.children.length = 0; },
    get textContent() { return el._text; },
    set innerHTML(v) { el._html = String(v); el.children.length = 0; },
    get innerHTML() { return el._html; }
  };
  return el;
}
const byId = {};
const document = {
  readyState: 'complete',
  hidden: false,
  documentElement: El('html'),
  addEventListener() { },
  createElement: El,
  createTextNode: (t) => ({ nodeType: 3, textContent: String(t) }),
  querySelector: () => null,
  querySelectorAll: () => [],
  getElementById(id) { if (!byId[id]) { byId[id] = El('div'); byId[id].id = id; } return byId[id]; }
};
const window = { addEventListener() { } };
global.matchMedia = () => ({ matches: false, addEventListener() { } });
const store = {};
global.localStorage = { getItem: k => (k in store ? store[k] : null), setItem: (k, v) => { store[k] = String(v); } };

// ---------- 可编排的 fetch ----------
const routes = {};
function queue(key, payload) { (routes[key] = routes[key] || []).push(payload); }
async function fetchStub(url) {
  const key = String(url).split('?')[0];
  const list = routes[key] || [];
  if (!list.length) throw new Error('no stub queued for ' + url);
  const item = list.shift();
  if (item instanceof Error) throw item;
  return { ok: true, status: 200, json: async () => item };
}

let pass = 0, fail = 0;
function check(name, ok, detail) {
  if (ok) { pass++; console.log('[PASS] ' + name); }
  else { fail++; console.log('[FAIL] ' + name + '   ' + (detail === undefined ? '' : detail)); }
}
const tick = (ms) => new Promise(r => setTimeout(r, ms || 30));
function textOf(el) {
  if (!el) return '';
  if (el.nodeType === 3) return el.textContent;
  let s = el._text || '';
  (el.children || []).forEach(c => { s += textOf(c); });
  return s;
}
const rows = (logEl) => logEl.children.filter(c => String(c.className).indexOf('msg') === 0);

(async () => {
  queue('/api/history', {
    rev: 0, lastId: 2, reset: false, msgs: [
      { id: 1, role: 'user', text: '在吗', t: '12-01 07:10:00' },
      { id: 2, role: 'assistant', text: '（探出头）在呢。', t: '12-01 07:10:06' }
    ]
  });
  queue('/api/status', { hasKey: true, model: 'deepseek-chat', proactive: true, idle: 15, max: 6, lastConsolidate: '2026-12-01' });
  queue('/api/status', { hasKey: true, model: 'deepseek-chat', proactive: true, idle: 15, max: 6, lastConsolidate: '2026-12-01' });

  const api = new Function('document', 'window', 'fetch', 'setInterval', 'setTimeout', 'confirm', 'console', js)(
    document, window, fetchStub, () => 0, setTimeout, () => true, console
  );
  const logEl = document.getElementById('log');

  await tick(80);
  check('加载历史后 2 条消息', rows(logEl).length === 2, rows(logEl).length);
  check('有日期分隔', String(logEl.children[0].className).indexOf('day') >= 0, logEl.children[0].className);
  check('气泡文本正确', textOf(rows(logEl)[1]).indexOf('在呢') >= 0, textOf(rows(logEl)[1]));
  check('ST.after = 2', api.ST.after === 2, api.ST.after);

  queue('/api/poll', { rev: 0, lastId: 4, reset: false, msgs: [
    { id: 3, role: 'user', text: '今天有点累', t: '12-01 07:11:00' },
    { id: 4, role: 'assistant', text: '那再躺五分钟。', t: '12-01 07:11:05' }
  ] });
  api.poll();
  await tick();
  check('增量轮询加到 4 条', rows(logEl).length === 4, rows(logEl).length);
  check('ST.after 前进到 4', api.ST.after === 4, api.ST.after);

  queue('/api/poll', { rev: 1, lastId: 4, reset: true, msgs: [] });
  api.poll();
  await tick();
  check('另一端清空后整屏复位', rows(logEl).length === 0, rows(logEl).length);
  check('复位后 after=0 / rev=1', api.ST.after === 0 && api.ST.rev === 1, api.ST.after + '/' + api.ST.rev);

  queue('/api/poll', { rev: 1, lastId: 6, reset: false, msgs: [
    { id: 5, role: 'user', text: '清空后第一句', t: '12-01 07:20:00' },
    { id: 6, role: 'assistant', text: '嗯，我重新听着。', t: '12-01 07:20:04' }
  ] });
  api.poll();
  await tick();
  check('复位后能继续收', rows(logEl).length === 2, rows(logEl).length);

  document.getElementById('inp').value = '  测试发送  ';
  queue('/api/send', { ok: true, id: 7 });
  queue('/api/poll', { rev: 1, lastId: 8, reset: false, msgs: [
    { id: 7, role: 'user', text: '测试发送', t: '12-01 07:21:00' },
    { id: 8, role: 'assistant', text: '收到啦。', t: '12-01 07:21:03' }
  ] });
  api.send();
  await tick(260);
  check('发送后输入框清空', document.getElementById('inp').value === '', JSON.stringify(document.getElementById('inp').value));
  check('发送后收到回信', rows(logEl).length === 4, rows(logEl).length);
  check('思考气泡已移除', logEl.children.every(r => String(r.innerHTML || '').indexOf('typing') < 0), '');

  queue('/api/clear', { ok: true, rev: 2 });
  queue('/api/poll', { rev: 2, lastId: 8, reset: true, msgs: [] });
  api.doClear();
  await tick(220);
  check('本端清空后 0 条', rows(logEl).length === 0, rows(logEl).length);

  api.applyTheme('c');
  check('主题切换写入 data-theme', document.documentElement.getAttribute('data-theme') === 'c', document.documentElement.getAttribute('data-theme'));

  queue('/api/poll', new Error('offline'));
  api.poll();
  await tick();
  check('断线提示', String(document.getElementById('banner').className).indexOf('err') >= 0, document.getElementById('banner').className);

  console.log('\n结果：通过 ' + pass + ' 项，失败 ' + fail + ' 项');
  process.exit(fail === 0 ? 0 : 1);
})().catch(e => { console.error('测试脚本异常:', e); process.exit(2); });
