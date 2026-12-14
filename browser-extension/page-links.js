// Shared by the extension and the embedded browser. Only public HTTP(S) links;
// never shorten a URL or invent one for a card that has no anchor.
// Bounded read views keep model context small: links pages of 16 anchors,
// text windows of ~1200 chars (plain paging: one 3000-char window per call).
// ВАЖНО: каждая entry-функция самодостаточна — chrome.scripting.executeScript
// инжектирует в страницу только её исходник, соседние функции файла в
// контексте страницы отсутствуют (поэтому хелперы объявлены внутри).

function buddyPageLinks(offset, needle) {
  const PAGE = 16;
  const unreadableReason = () => {
    if (document.querySelector('script[src*="captcha"],iframe[src*="captcha"],#challenge-form,[class*="cf-chl"],[id*="cf-chl"],form[action*="challenge"]'))
      return 'anti-bot challenge page';
    const t = String((document.body && document.body.innerText) || '').slice(0, 4000);
    if (/checking your browser|verify you are|are you a robot|press & hold|attention required|access denied|подтвердите, что вы не робот|докажите, что вы не робот|проверка браузера|доступ запрещ/i.test(t))
      return 'anti-bot challenge page';
    if (!t.trim()) return 'empty page text';
    return null;
  };
  const links = [], seen = new Set();
  const want = String(needle || '').toLowerCase();
  const off = Math.max(0, offset | 0);
  let idx = 0; // позиция среди ссылок, прошедших фильтр
  for (const a of document.querySelectorAll('a[href]')) {
    if (!a.getClientRects().length) continue;
    let url;
    try { url = new URL(a.href); } catch { continue; }
    if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password ||
        [...url.searchParams.keys()].some(k => /^(?:(?:access_|auth_|refresh_)?token|(?:api_?)?key|password|signature|x-amz-.+)$/i.test(k)) ||
        url.href.length > 3000 || seen.has(url.href)) continue;
    seen.add(url.href);
    if (want && url.href.toLowerCase().indexOf(want) < 0) continue;
    if (idx++ >= off && links.length < PAGE)
      links.push({ text: String(a.innerText || a.getAttribute('aria-label') || (a.querySelector('img') && a.querySelector('img').alt) || a.title || '').trim().slice(0, 120), href: url.href });
  }
  const more = idx > off + links.length;
  const out = { view: 'links', url: location.href, title: document.title,
    links: links, matched: idx, next_offset: more ? off + links.length : null, truncated: more };
  const reason = unreadableReason();
  if (reason) { out.unreadable = true; out.reason = reason; }
  return out;
}

// offset/next_offset: без match — char-позиция одного окна 3000; с match —
// индекс вхождения литеральной (case-insensitive) подстроки, до 4 окон ±500.
function buddyPageText(offset, match) {
  const WINDOW = 1200, HALF = 500, MAX_WINDOWS = 4, PLAIN_WINDOW = 3000, MATCH_CAP = 500;
  const unreadableReason = () => {
    if (document.querySelector('script[src*="captcha"],iframe[src*="captcha"],#challenge-form,[class*="cf-chl"],[id*="cf-chl"],form[action*="challenge"]'))
      return 'anti-bot challenge page';
    const t = String((document.body && document.body.innerText) || '').slice(0, 4000);
    if (/checking your browser|verify you are|are you a robot|press & hold|attention required|access denied|подтвердите, что вы не робот|докажите, что вы не робот|проверка браузера|доступ запрещ/i.test(t))
      return 'anti-bot challenge page';
    if (!t.trim()) return 'empty page text';
    return null;
  };
  const text = String((document.body && document.body.innerText) || '');
  const out = { view: 'text', url: location.href, title: document.title,
    total: text.length, windows: [], next_offset: null, truncated: false };
  const reason = unreadableReason();
  if (reason) { out.unreadable = true; out.reason = reason; }
  const off = Math.max(0, offset | 0);
  const needle = String(match || '').toLowerCase();
  if (!needle) {
    const start = Math.min(off, text.length);
    const end = Math.min(text.length, start + PLAIN_WINDOW);
    if (end > start) out.windows.push({ start: start, end: end, text: text.slice(start, end) });
    if (end < text.length) { out.next_offset = end; out.truncated = true; }
    return out;
  }
  const low = text.toLowerCase();
  const positions = [];
  for (let i = low.indexOf(needle); i >= 0; i = low.indexOf(needle, i + needle.length)) {
    positions.push(i);
    if (positions.length >= MATCH_CAP) { out.matched_capped = true; break; }
  }
  out.matched = positions.length;
  let pos = Math.min(off, positions.length);
  while (out.windows.length < MAX_WINDOWS && pos < positions.length) {
    const s = Math.max(0, positions[pos] - HALF);
    const e = Math.min(text.length, positions[pos] + needle.length + HALF);
    out.windows.push({ start: s, end: e, text: text.slice(s, e) });
    while (pos < positions.length && positions[pos] < e) pos++;
  }
  if (pos < positions.length) { out.next_offset = pos; out.truncated = true; }
  return out;
}
