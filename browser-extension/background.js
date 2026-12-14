// BrainstormBuddy Relay — service worker (MV3).
// Исходящий WebSocket к приложению (127.0.0.1:8765..8799, авто-скан по /health).
// Протокол: host -> {id, command, args}; ext -> {id, ok, ...результат}.
// Keepalive: ping каждые 24с (chrome.alarms) — worker не засыпает на открытом WS.

importScripts('page-links.js');
const PORT_START = 8765, PORT_COUNT = 35;
const TEXT_LIMIT = 12000;
let ws = null;
let wsPort = 0;
let currentTabId = null; // последняя вкладка, которой управлял Buddy

async function findPort() {
  for (let i = 0; i < PORT_COUNT; i++) {
    const p = PORT_START + i;
    try {
      const r = await fetch(`http://127.0.0.1:${p}/health`, { signal: AbortSignal.timeout(700) });
      const j = await r.json();
      if (j && j.app === 'buddy-browser-relay') return p;
    } catch (e) { /* занято/чужое */ }
  }
  return 0;
}

let connecting = false;

function connect() {
  // single-flight: ws назначается только ПОСЛЕ await findPort() —
  // без флага параллельные вызовы (top-level + onInstalled + onStartup)
  // создают несколько сокетов; хост оставляет последний и рвёт остальные,
  // их onclose порождает reconnect — бесконечный ping-pong (BB-090).
  if (connecting || (ws && ws.readyState <= 1)) return;
  connecting = true;
  findPort().then(p => {
    if (!p) { setTimeout(connect, 5000); return; }
    let sock;
    try { sock = new WebSocket(`ws://127.0.0.1:${p}/ws`); } catch (e) { setTimeout(connect, 5000); return; }
    ws = sock;
    wsPort = p;
    sock.onopen = () => { try { sock.send(JSON.stringify({ hello: 'buddy-relay', version: 1 })); } catch (e) {} };
    sock.onmessage = ev => { onMessage(ev.data).catch(() => {}); };
    sock.onclose = () => {
      // закрылся устаревший сокет (хост заменил его более новым) — НЕ переподключаемся.
      if (ws !== sock) return;
      ws = null;
      setTimeout(connect, 1500);
    };
    sock.onerror = () => { try { sock.close(); } catch (e) {} };
  }).catch(() => setTimeout(connect, 5000))
    .finally(() => { connecting = false; });
}
chrome.alarms.create('bb-keepalive', { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener(a => {
  if (a.name !== 'bb-keepalive') return;
  if (ws && ws.readyState === 1) { try { ws.send(JSON.stringify({ ping: true })); } catch (e) {} }
  else connect();
});
chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);
connect();

async function onMessage(data) {
  let m; try { m = JSON.parse(data); } catch (e) { return; }
  if (m.pong) return;
  const id = m.id;
  try {
    const res = await handleCommand(m.command, m.args || {});
    res.id = id; res.ok = res.ok !== false;
    ws.send(JSON.stringify(res));
  } catch (e) {
    ws.send(JSON.stringify({ id, ok: false, error: String(e && e.message || e) }));
  }
}

const sleep = ms => new Promise(r => setTimeout(r, ms));

async function waitLoad(tabId) {
  await sleep(400);
  const deadline = Date.now() + 15000;
  while (Date.now() < deadline) {
    try {
      const r = await chrome.scripting.executeScript({
        target: { tabId }, func: () => document.readyState });
      if (r && r[0] && r[0].result === 'complete') { await sleep(250); return; }
    } catch (e) { /* вкладка в переходе между документами */ }
    await sleep(250);
  }
}

async function resolveTabId(tabArg) {
  if (tabArg !== undefined && tabArg !== null && tabArg !== '' && tabArg !== 'current') {
    const id = parseInt(tabArg, 10);
    if (!isNaN(id)) { await chrome.tabs.get(id); return id; }
  }
  if (currentTabId != null) {
    try { await chrome.tabs.get(currentTabId); return currentTabId; } catch (e) { currentTabId = null; }
  }
  const act = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
  // Активная вкладка может быть chrome:///edge:// (newtab, настройки) —
  // scripting туда нельзя: создаём свою вместо молчаливого FAIL «Cannot access».
  if (act && act.length && !/^(chrome|edge|about|devtools|view-source)/i.test(act[0].url || ''))
    return act[0].id;
  const created = await chrome.tabs.create({ url: 'about:blank' });
  return created.id;
}

async function snapshotOf(tabId) {
  const r = await chrome.scripting.executeScript({
    target: { tabId },
    func: () => {
      const a = Array.from(document.querySelectorAll('a[href]')).slice(0, 60);
      window.__bbLinks = a.map(x => x.href);
      const text = (document.body && document.body.innerText || '');
      // BB-086: inputs для LLM — парольные поля только с маской, значение
      // input[type=password] НИКОГДА не покидает страницу.
      const inputs = Array.from(document.querySelectorAll('input,textarea')).slice(0, 60).map(el => {
        const t = String(el.type || 'text').toLowerCase();
        const isPw = t === 'password';
        // Тот же предикат, что у type_search-гарда ниже: поле, в которое шорткат
        // реально сможет писать («verified search field» для модели).
        const searchable = el instanceof HTMLInputElement && ['text','search'].includes(t) && !el.disabled && !el.readOnly &&
            el.getClientRects().length > 0 && (!el.autocomplete || ['on','off'].includes(el.autocomplete)) &&
            !(el.form && el.form.querySelector('input[type=password]')) &&
            (t === 'search' || el.getAttribute('role') === 'searchbox' || !!el.closest('[role=search]') ||
             /search|поиск|искать|найти/i.test([el.name, el.id, el.getAttribute('placeholder'), el.getAttribute('aria-label')].join(' ')));
        return {
          ref: el.id ? '#' + el.id : (el.name ? '[name="' + el.name + '"]' : el.tagName.toLowerCase()),
          type: t, name: el.name || null, id: el.id || null,
          placeholder: (el.getAttribute('placeholder') || '').slice(0, 120) || null,
          autocomplete: el.getAttribute('autocomplete') || null,
          search: searchable,
          value: isPw ? (el.value ? '[REDACTED_PASSWORD]' : '') : String(el.value || '').slice(0, 300),
        };
      });
      const out = {
        title: document.title, url: location.href,
        text: text.slice(0, 12000),
        inputs: inputs,
        links: a.map((x, i) => ({ ref: 'link:' + i, text: (x.innerText || '').trim().slice(0, 120), href: x.href })),
      };
      if (text.length >= 12000) out.truncated = true;
      return out;
    },
  });
  return r[0].result;
}

// BB-086: слепое заполнение логин-формы — исполняется В КОНТЕКСТЕ страницы.
// Повторная проверка location.hostname против expectedHost (C# уже проверил
// URL вкладки — здесь защита от редиректа/подмены между проверкой и заливкой).
// Секрет НЕ возвращается: результат — только статус и домены.
function vaultFillInPage(expectedHost, login, password, submit) {
  const host = (location.hostname || '').toLowerCase().replace(/\.$/, '');
  const exp = String(expectedHost || '').toLowerCase().replace(/\.$/, '');
  const isIp = h => h === 'localhost' || h === '::1' || /^\d{1,3}(\.\d{1,3}){3}$/.test(h) || h.indexOf(':') >= 0;
  const hostOk = host === exp || (!isIp(exp) && host.endsWith('.' + exp));
  if (!hostOk)
    return { ok: false, status: 'domain_mismatch', expected_domain: exp, actual_domain: host };
  const visible = el => {
    const r = el.getBoundingClientRect();
    const cs = getComputedStyle(el);
    return r.width > 0 && r.height > 0 && cs.visibility !== 'hidden' && cs.display !== 'none';
  };
  const setVal = (el, v) => {
    el.focus();
    const d = Object.getOwnPropertyDescriptor(el instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype, 'value');
    if (d && d.set) d.set.call(el, v); else el.value = v;
    el.dispatchEvent(new Event('input', { bubbles: true }));
    el.dispatchEvent(new Event('change', { bubbles: true }));
  };
  const inputs = Array.from(document.querySelectorAll('input'));
  const pw = inputs.find(i => String(i.type).toLowerCase() === 'password' && visible(i) && !i.disabled && !i.readOnly);
  const scope = pw && pw.form ? pw.form : document;
  const isLoginish = i => {
    const t = String(i.type || 'text').toLowerCase();
    if (!['text', 'email', 'tel', ''].includes(t)) return false;
    const s = [i.name, i.id, i.getAttribute('autocomplete'), i.getAttribute('placeholder'), i.getAttribute('aria-label')]
      .join(' ').toLowerCase();
    return /user|login|email|e-mail|account|phone|логин|почт|имя/.test(s) || t === 'email' || i.getAttribute('autocomplete') === 'username';
  };
  const scopeInputs = scope === document ? inputs : Array.from(scope.querySelectorAll('input'));
  const loginEl = scopeInputs.find(i => isLoginish(i) && visible(i) && !i.disabled && !i.readOnly)
    || inputs.find(i => isLoginish(i) && visible(i) && !i.disabled && !i.readOnly);
  const isOtp = i => {
    const s = [i.name, i.id, i.getAttribute('autocomplete'), i.getAttribute('placeholder'), i.getAttribute('aria-label')]
      .join(' ').toLowerCase();
    return i.getAttribute('autocomplete') === 'one-time-code'
      || /otp|2fa|totp|one.?time|verification|mfa|auth.?code|security.?code|подтвержд|код/.test(s)
      || (String(i.type).toLowerCase() === 'tel' && parseInt(i.maxLength || '0', 10) > 0 && parseInt(i.maxLength, 10) <= 8);
  };
  const otp = inputs.find(i => isOtp(i) && visible(i) && String(i.type).toLowerCase() !== 'password');
  let filledLogin = false, filledPw = false;
  if (loginEl && login) { setVal(loginEl, login); filledLogin = true; }
  if (pw) { setVal(pw, password); filledPw = true; }
  if (!filledLogin && !filledPw) return { ok: true, status: 'form_not_found' };
  if (otp) return { ok: true, status: '2fa_required', filledLogin: filledLogin, filledPassword: filledPw };
  let submitted = false;
  if (submit) {
    const form = (pw && pw.form) || (loginEl && loginEl.form) || null;
    const btn = form ? form.querySelector('button[type=submit],input[type=submit],[role=button]:not([type=button])')
                     : document.querySelector('button[type=submit],input[type=submit]');
    try {
      if (form && form.requestSubmit) { form.requestSubmit(btn && form.contains(btn) ? btn : undefined); submitted = true; }
      else if (form) { form.submit(); submitted = true; }
      else if (btn && btn.click) { btn.click(); submitted = true; }
    } catch (e) { submitted = false; }
  }
  return { ok: true, status: 'filled', filledLogin: filledLogin, filledPassword: filledPw, submitted: submitted };
}

async function handleCommand(cmd, args) {
  switch (cmd) {
    case 'open': {
      if (!args.url) return { ok: false, error: 'url is required' };
      let tabId;
      if (String(args.tab || '').toLowerCase() === 'new' || currentTabId == null) {
        const t = await chrome.tabs.create({ url: args.url });
        tabId = t.id;
      } else {
        tabId = await resolveTabId(args.tab);
        await chrome.tabs.update(tabId, { url: args.url, active: true });
      }
      currentTabId = tabId;
      await waitLoad(tabId);
      // include_text=false — навигация без чтения страницы: дешёвое открытие
      // товара/вкладки, текст модель заберёт позже точечным snapshot.
      if (args.include_text === false) {
        const t = await chrome.tabs.get(tabId);
        return { ok: true, mode: 'extension', title: t.title, url: t.url };
      }
      const info = await snapshotOf(tabId);
      info.ok = true; info.mode = 'extension';
      delete info.links;
      return info;
    }
    case 'tabs': {
      const all = await chrome.tabs.query({});
      return { ok: true, tabs: all.map(t => ({ id: String(t.id), url: t.url, title: t.title })) };
    }
    case 'snapshot': {
      const tabId = await resolveTabId(args.tab);
      currentTabId = tabId;
      const view = String(args.view || 'page').toLowerCase();
      if (view === 'links' || view === 'text') {
        const offset = Number.isSafeInteger(args.offset) && args.offset >= 0 ? args.offset : 0;
        const flt = view === 'links' ? args.href_contains : args.match;
        const r = await chrome.scripting.executeScript({
          target: { tabId },
          func: view === 'links' ? buddyPageLinks : buddyPageText,
          args: [offset, typeof flt === 'string' ? flt : ''],
        });
        const res = r && r[0] && r[0].result;
        if (!res) return { ok: false, error: view + ' view: no page result' };
        return { ok: true, mode: 'extension', ...res };
      }
      const info = await snapshotOf(tabId);
      info.ok = true; info.mode = 'extension';
      return info;
    }
    case 'screenshot': {
      const tabId = await resolveTabId(args.tab);
      currentTabId = tabId;
      const tab = await chrome.tabs.get(tabId);
      if (!tab.active) throw new Error('Activate the requested tab before taking its screenshot.');
      const dataUrl = await chrome.tabs.captureVisibleTab(tab.windowId, { format: 'png' });
      if (!(await chrome.tabs.get(tabId)).active) throw new Error('Active tab changed during capture. Take a new screenshot.');
      return { ok: true, screenshotData: dataUrl };
    }
    case 'type_search':
    case 'act': {
      const tabId = await resolveTabId(args.tab);
      currentTabId = tabId;
      const searchOnly = cmd === 'type_search';
      const action = searchOnly ? 'type' : String(args.action || '').toLowerCase();
      const sel = args.selector || null;
      if (action === 'navigate') {
        if (!args.url) return { ok: false, error: 'url is required for navigate' };
        await chrome.tabs.update(tabId, { url: args.url });
        await waitLoad(tabId);
      } else if (action === 'click') {
        if (!sel && args.text) {
          // Клик по видимому тексту — без CSS-селектора (Omni «нажми на ссылку …»).
          const r = await chrome.scripting.executeScript({
            target: { tabId },
            func: t => {
              const lt = String(t).toLowerCase();
              const els = document.querySelectorAll('a,button,[role=button],[role=link],input[type=button],input[type=submit],li,span,div');
              for (const x of els) {
                const v = ((x.innerText || '') + ' ' + (x.getAttribute('aria-label') || '')).trim().toLowerCase();
                if (v && v.includes(lt) && v.length < lt.length + 80) {
                  x.scrollIntoView({ block: 'center' }); x.click(); return 'ok'; }
              }
              return 'notfound'; },
            args: [String(args.text)] });
          if (r[0].result === 'notfound') return { ok: false, error: 'no element with text: ' + args.text };
          await waitLoad(tabId);
        } else if (!sel) return { ok: false, error: 'selector or text is required for click' };
        else {
        if (/^link:/i.test(sel)) {
          const r = await chrome.scripting.executeScript({
            target: { tabId }, func: i => (window.__bbLinks || [])[i] || null,
            args: [parseInt(sel.slice(5), 10)] });
          const href = r[0].result;
          if (!href) return { ok: false, error: 'unknown link ref (take browser_snapshot first)' };
          await chrome.tabs.update(tabId, { url: href });
        } else {
          const r = await chrome.scripting.executeScript({
            target: { tabId },
            func: s => { const e = document.querySelector(s); if (!e) return 'notfound';
              e.scrollIntoView({ block: 'center' }); e.click(); return 'ok'; },
            args: [sel] });
          if (r[0].result === 'notfound') return { ok: false, error: 'element not found: ' + sel };
        }
        await waitLoad(tabId);
        }
      } else if (action === 'type') {
        if (!sel) return { ok: false, error: 'selector is required for type' };
        const r = await chrome.scripting.executeScript({
          target: { tabId },
          func: (s, t, onlySearch) => { const e = document.querySelector(s); if (!e) return 'notfound';
            if (onlySearch && (!(e instanceof HTMLInputElement) || !['text','search'].includes(e.type) || e.disabled || e.readOnly || !e.getClientRects().length ||
                (e.autocomplete && !['on','off'].includes(e.autocomplete)) || e.form?.querySelector('input[type=password]') ||
                !(e.type === 'search' || e.getAttribute('role') === 'searchbox' || e.closest('[role=search]') || /search|поиск|искать|найти/i.test([e.name,e.id,e.placeholder,e.getAttribute('aria-label')].join(' '))))) return 'notsearch';
            e.focus(); e.value = t;
            e.dispatchEvent(new Event('input', { bubbles: true }));
            e.dispatchEvent(new Event('change', { bubbles: true })); return 'ok'; },
          args: [sel, String(args.text || ''), searchOnly] });
        if (r[0].result === 'notfound') return { ok: false, error: 'element not found: ' + sel };
        if (r[0].result !== 'ok') return { ok: false, error: 'Select a visible search field from browser_snapshot. Other fields require approval.' };
      } else if (action === 'scroll') {
        const dir = String(args.direction || 'down').toLowerCase();
        const amount = args.amount || 600;
        const dx = dir === 'left' ? -amount : dir === 'right' ? amount : 0;
        const dy = dir === 'up' ? -amount : dir === 'down' ? amount : 0;
        await chrome.scripting.executeScript({
          target: { tabId }, func: (x, y) => window.scrollBy(x, y), args: [dx, dy] });
        return { ok: true };
      } else if (action === 'submit') {
        const r = await chrome.scripting.executeScript({
          target: { tabId },
          func: s => {
            const e = s ? document.querySelector(s) : document.activeElement;
            if (!e) return 'notfound';
            e.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', keyCode: 13, which: 13, bubbles: true }));
            const f = e.form || (e.tagName === 'FORM' ? e : null);
            if (f) { if (f.requestSubmit) f.requestSubmit(); else f.submit(); }
            return 'ok'; },
          args: [sel] });
        if (r[0].result === 'notfound') return { ok: false, error: 'element not found: ' + (sel || '<active>') };
        await waitLoad(tabId);
      } else if (action === 'back') {
        try { await chrome.scripting.executeScript({ target: { tabId }, func: () => history.back() }); } catch (e) {}
        await waitLoad(tabId);
      } else if (action === 'activate' || action === 'switch_tab') {
        await chrome.tabs.update(tabId, { active: true });
        const t = await chrome.tabs.get(tabId).catch(() => null);
        if (t && t.windowId) await chrome.windows.update(t.windowId, { focused: true }).catch(() => {});
      } else {
        return { ok: false, error: 'unknown action: ' + action };
      }
      let info;
      try {
        info = await snapshotOf(tabId);
        info.ok = true; info.mode = 'extension';
        delete info.links;
        return info;
      } catch (e) {
        return { ok: true, mode: 'extension', note: 'no snapshot (restricted page)' };
      }
    }
    case 'close': {
      if (args.tab && String(args.tab).toLowerCase() !== 'current') {
        const id = parseInt(args.tab, 10);
        if (!isNaN(id)) { try { await chrome.tabs.remove(id); } catch (e) {} }
        if (currentTabId === id) currentTabId = null;
        return { ok: true, closed: String(args.tab) };
      }
      if (currentTabId != null) {
        try { await chrome.tabs.remove(currentTabId); } catch (e) {}
        currentTabId = null;
      }
      return { ok: true };
    }
    case 'vault_fill': {
      // BB-086: секрет приходит от хоста и уходит ТОЛЬКО в страницу —
      // в ответе его нет (vaultFillInPage возвращает статус+домены).
      const tabId = await resolveTabId(args.tab);
      currentTabId = tabId;
      const r = await chrome.scripting.executeScript({
        target: { tabId },
        func: vaultFillInPage,
        args: [String(args.expectedHost || ''), args.login || null, String(args.password || ''), !!args.submit],
      });
      const res = r && r[0] && r[0].result ? r[0].result : { ok: false, status: 'unavailable' };
      res.mode = 'extension';
      return res;
    }
    default:
      return { ok: false, error: 'unknown command: ' + cmd };
  }
}
