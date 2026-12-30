// DevRpc dashboard. Everything that comes from targets is untrusted: it is only ever written with textContent.
'use strict';

const STORE_KEY = 'devrpc.apiKey';
const $ = (id) => document.getElementById(id);
let apiKey = sessionStorage.getItem(STORE_KEY) || localStorage.getItem(STORE_KEY) || '';
let timer = null;
const secrets = {};

async function api(path, options = {}) {
  const res = await fetch(path, {
    ...options,
    headers: { ...(options.headers || {}), Authorization: 'Bearer ' + apiKey },
    cache: 'no-store',
  });
  if (res.status === 401 || res.status === 403) throw new AuthError(res.status === 403 ? 'Nyckeln är en targetnyckel; logga in med API-nyckeln (agentnyckeln).' : 'Fel API-nyckel.');
  if (res.status === 429) throw new AuthError('För många felaktiga försök från den här adressen. Vänta en stund.');
  if (!res.ok) throw new Error('Servern svarade ' + res.status);
  return res.json();
}

class AuthError extends Error {}

function el(tag, className, text) {
  const e = document.createElement(tag);
  if (className) e.className = className;
  if (text !== undefined && text !== null) e.textContent = String(text);
  return e;
}

function ago(iso) {
  if (!iso) return '';
  const s = Math.max(0, (Date.now() - new Date(iso).getTime()) / 1000);
  if (s < 60) return Math.round(s) + ' s sedan';
  if (s < 3600) return Math.round(s / 60) + ' min sedan';
  if (s < 172800) return (s / 3600).toFixed(1).replace('.', ',') + ' h sedan';
  return Math.round(s / 86400) + ' dagar sedan';
}

function endpointCell(ep, kind) {
  const td = el('td', 'endpoint');
  if (!ep) {
    td.append(el('span', 'state none', kind === 'host' ? 'ingen sidecar' : 'aldrig ansluten'));
    return td;
  }
  const h = ep.hello || {};
  const state = el('span', 'state ' + (ep.connected ? 'on' : 'off'));
  state.append(el('span', 'dot'), document.createTextNode(ep.connected ? 'ansluten' : 'frånkopplad ' + ago(ep.disconnectedAt)));
  td.append(state);
  const lines = [];
  if (kind === 'host') {
    const caps = h.capabilities || {};
    lines.push(['devrpc-host ' + (h.appVersion || ''), caps.mode ? 'läge ' + caps.mode : '', caps.allowShell ? 'shell tillåtet' : ''].filter(Boolean).join(' · '));
    if (caps.appDir) lines.push(caps.appDir);
  } else {
    lines.push([h.appVersion || h.processName, h.pid ? 'pid ' + h.pid : '', h.hosted ? 'under sidecar' : ''].filter(Boolean).join(' · '));
    if (h.startedAt) lines.push('startad ' + ago(h.startedAt));
  }
  lines.push([h.machine, h.runtime, h.os].filter(Boolean).join(' · '));
  if (ep.remoteIp) lines.push('från ' + ep.remoteIp + (ep.connected ? ' · ansluten ' + ago(ep.connectedAt) : ''));
  for (const line of lines) if (line) td.append(el('div', 'detail', line));
  return td;
}

function renderTargets(targets) {
  const body = $('targets');
  body.replaceChildren();
  let apps = 0, hosts = 0;
  for (const t of targets) {
    if (t.app && t.app.connected) apps++;
    if (t.host && t.host.connected) hosts++;
    const tr = el('tr');
    tr.append(el('td', 'name', t.name), endpointCell(t.app, 'app'), endpointCell(t.host, 'host'), el('td', 'detail', ago(t.lastLogAt)));
    body.append(tr);
  }
  $('empty').hidden = targets.length > 0;
  $('summary').textContent = targets.length ? `${apps} app(ar) och ${hosts} sidecar(s) anslutna av ${targets.length} kända` : '';
}

function renderEvents(entries) {
  const list = $('events');
  list.replaceChildren();
  for (const e of entries.slice().reverse()) {
    const li = el('li', e.level);
    const t = new Date(e.ts);
    li.append(
      el('span', 'time', t.toLocaleTimeString('sv-SE')),
      el('span', 'who', e.target || ''),
      el('span', 'msg', e.message));
    list.append(li);
  }
  if (!entries.length) list.append(el('li', 'muted', 'Inga händelser ännu.'));
}

async function refresh() {
  try {
    const [info, targets, events] = await Promise.all([
      api('api/info'),
      api('api/targets'),
      api('api/logs?tail=true&limit=40&types=lifecycle,rpc,operator'),
    ]);
    $('version').textContent = 'CC-server ' + info.version;
    renderTargets(targets);
    renderEvents(events.entries || []);
    $('live').textContent = 'uppdaterad ' + new Date().toLocaleTimeString('sv-SE');
  } catch (err) {
    if (err instanceof AuthError) return logout(err.message);
    $('live').textContent = 'kan inte nå servern: ' + err.message;
  }
}

async function loadKeys() {
  const k = await api('api/keys');
  secrets['api-key'] = apiKey;
  secrets['target-key'] = k.targetKey || apiKey;
  if (!k.targetKey) $('target-key').title = 'Ingen separat targetnyckel är satt: targets använder API-nyckeln.';
  secrets['server-url'] = location.origin;
  $('server-url').textContent = location.origin;
}

function showDashboard() {
  $('login').hidden = true;
  $('dashboard').hidden = false;
  $('logout').hidden = false;
  refresh();
  loadKeys().catch(() => {});
  clearInterval(timer);
  timer = setInterval(refresh, 3000);
}

function logout(message) {
  clearInterval(timer);
  apiKey = '';
  sessionStorage.removeItem(STORE_KEY);
  localStorage.removeItem(STORE_KEY);
  for (const k of Object.keys(secrets)) delete secrets[k];
  $('dashboard').hidden = true;
  $('logout').hidden = true;
  $('login').hidden = false;
  $('live').textContent = '';
  $('login-error').textContent = message || '';
  $('key').value = '';
  $('key').focus();
}

$('login-form').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  apiKey = $('key').value.trim();
  $('login-error').textContent = '';
  try {
    await api('api/info');
  } catch (err) {
    apiKey = '';
    $('login-error').textContent = err.message;
    return;
  }
  sessionStorage.setItem(STORE_KEY, apiKey);
  if ($('remember').checked) localStorage.setItem(STORE_KEY, apiKey);
  showDashboard();
});

$('logout').addEventListener('click', () => logout(''));

$('bound-form').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  const name = $('bound-name').value.trim();
  if (!name) return;
  try {
    const r = await api('api/targets/' + encodeURIComponent(name) + '/key');
    secrets['bound-key'] = r.key;
    $('bound-key').textContent = r.name + ': ' + r.key;
    $('bound-result').hidden = false;
  } catch (err) {
    $('bound-key').textContent = err.message;
    $('bound-result').hidden = false;
  }
});

document.addEventListener('click', async (ev) => {
  const btn = ev.target.closest('button');
  if (!btn) return;
  const toggle = btn.dataset.toggle;
  if (toggle) {
    const code = $(toggle);
    const shown = btn.textContent === 'Dölj';
    code.textContent = shown ? '••••••••' : (secrets[toggle] || '');
    btn.textContent = shown ? 'Visa' : 'Dölj';
  }
  const copy = btn.dataset.copy;
  if (copy) {
    const value = secrets[copy] || $(copy).textContent;
    try {
      await navigator.clipboard.writeText(value);
      const old = btn.textContent;
      btn.textContent = 'Kopierad';
      setTimeout(() => (btn.textContent = old), 1500);
    } catch {
      btn.textContent = 'Kunde inte kopiera';
    }
  }
});

if (apiKey) showDashboard();
else logout('');
