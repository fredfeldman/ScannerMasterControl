// Scanner Master Control: remote web UI. Plain JS, no build step.
'use strict';

const $ = (sel) => document.querySelector(sel);
const LONG_PRESS_MS = 600;
const EDIT_GRACE_MS = 2500;
const MAX_CALLS = 200;

const state = {
  scanners: [],
  selected: localStorage.getItem('smc.selected') || null, // scanner id or 'all'
  calls: [],
  filter: '',
  events: null,
  editedAt: { volume: 0, squelch: 0 },
  playingId: null,
  control: true,   // false when signed in with the listen-only code
  live: null,      // { id, abort, ctx, next } while listening
};

// ------------------------------------------------------------------ helpers

function el(tag, cls, text) {
  const e = document.createElement(tag);
  if (cls) e.className = cls;
  if (text !== undefined && text !== null) e.textContent = text;
  return e;
}

let toastTimer = 0;
function toast(message) {
  const t = $('#toast');
  t.textContent = message;
  t.classList.add('show');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => t.classList.remove('show'), 2600);
}

function vibrate(ms) {
  if (navigator.vibrate) navigator.vibrate(ms);
}

async function api(path, options = {}) {
  const res = await fetch(path, {
    credentials: 'same-origin',
    ...options,
    headers: { 'Content-Type': 'application/json', 'X-SMC': '1', ...(options.headers || {}) },
  });
  if (res.status === 401 && path !== '/api/login') {
    showLogin();
    throw new Error('signed out');
  }
  return res;
}

async function post(path, body) {
  try {
    const res = await api(path, { method: 'POST', body: JSON.stringify(body) });
    let json = {};
    try { json = await res.json(); } catch { /* empty body */ }
    if (!res.ok) toast(json.message || `Request failed (${res.status})`);
    return json;
  } catch (e) {
    if (e.message !== 'signed out') toast('Cannot reach Scanner Master Control.');
    return { ok: false };
  }
}

function current() {
  return state.scanners.find((s) => s.id === state.selected) || null;
}

function timeText(iso) {
  const d = new Date(iso);
  const sameDay = d.toDateString() === new Date().toDateString();
  const time = d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
  return sameDay ? time : `${d.toLocaleDateString([], { month: 'short', day: 'numeric' })} ${time}`;
}

// ------------------------------------------------------------------ sign-in

function showLogin(message) {
  if (state.events) { state.events.close(); state.events = null; }
  stopListening();
  $('#app').hidden = true;
  $('#login').hidden = false;
  $('#login-error').textContent = message || '';
  $('#code').focus();
}

async function login(code) {
  $('#login-error').textContent = '';
  let res;
  try {
    res = await fetch('/api/login', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ code }),
    });
  } catch {
    showLogin('Cannot reach Scanner Master Control.');
    return;
  }
  if (res.ok) {
    $('#code').value = '';
    await start();
    return;
  }
  let message = 'Sign-in failed.';
  try { message = (await res.json()).message || message; } catch { /* ignore */ }
  showLogin(message);
}

$('#login-form').addEventListener('submit', (e) => {
  e.preventDefault();
  login($('#code').value);
});

$('#logout').addEventListener('click', async () => {
  await post('/api/logout', {});
  showLogin('Signed out.');
});

// ------------------------------------------------------------------ start-up and live updates

async function boot() {
  // The app's QR code carries the access code in the URL fragment (never sent to the server).
  const m = location.hash.match(/code=([^&]+)/);
  if (m) {
    history.replaceState(null, '', location.pathname);
    await login(decodeURIComponent(m[1]));
    return;
  }
  try {
    const res = await fetch('/api/scanners', { credentials: 'same-origin' });
    if (res.status === 401) { showLogin(); return; }
    state.scanners = await res.json();
    await start();
  } catch {
    showLogin('Cannot reach Scanner Master Control.');
  }
}

async function start() {
  $('#login').hidden = true;
  $('#app').hidden = false;
  if (!state.scanners.length) {
    try { state.scanners = await (await api('/api/scanners')).json(); } catch { return; }
  }
  try { state.control = (await (await api('/api/me')).json()).control !== false; } catch { state.control = true; }
  document.body.classList.toggle('listen-only', !state.control);
  $('#listen-only').hidden = state.control;
  chooseDefaultSelection();
  render();
  connectEvents();
  loadCalls();
}

function chooseDefaultSelection() {
  const ids = state.scanners.map((s) => s.id);
  if (state.selected === 'all' && ids.length > 1) return;
  if (ids.includes(state.selected)) return;
  state.selected = ids.length === 1 ? ids[0] : 'all';
}

function connectEvents() {
  if (state.events) state.events.close();
  const es = new EventSource('/api/events');
  state.events = es;
  es.addEventListener('open', () => {
    // Back after an outage: fetch the calls heard meanwhile (live events were missed).
    if (state.linkDown) loadCalls();
    setLink(true);
  });
  es.addEventListener('scanners', (e) => {
    state.scanners = JSON.parse(e.data);
    const before = state.selected;
    chooseDefaultSelection();
    render();
    if (before !== state.selected) loadCalls();
  });
  es.addEventListener('call', (e) => onCall(JSON.parse(e.data)));
  es.addEventListener('callupdate', (e) => onCallUpdate(JSON.parse(e.data)));
  es.addEventListener('alert', (e) => onAlert(JSON.parse(e.data)));
  es.addEventListener('error', async () => {
    setLink(false);
    // EventSource can't see HTTP status; check whether we were signed out.
    try {
      const res = await fetch('/api/scanners', { credentials: 'same-origin' });
      if (res.status === 401) showLogin('Your session ended. Sign in again.');
    } catch { /* app not reachable: EventSource keeps retrying */ }
  });
}

function setLink(up) {
  const link = $('#link');
  link.className = 'link ' + (up ? 'up' : 'down');
  link.title = up ? 'Live' : 'Reconnecting…';
  link.setAttribute('aria-label', link.title);
  state.linkDown = !up;
  // Phones don't show tooltips: say it in a banner, and grey out controls that can't reach the scanner.
  $('#offline').hidden = up;
  document.body.classList.toggle('offline', !up);
}

// ------------------------------------------------------------------ rendering

function select(id) {
  if (state.selected === id) return;
  stopListening();
  state.selected = id;
  localStorage.setItem('smc.selected', id);
  render();
  loadCalls();
}

function dotClass(s) {
  if (s.isReceiving) return 'dot rx';
  if (s.state === 'Connected') return 'dot connected';
  if (s.state === 'Connecting…' || s.state === 'Reconnecting…') return 'dot connecting';
  return 'dot';
}

function renderTabs() {
  const tabs = $('#tabs');
  tabs.replaceChildren();
  const make = (id, label, dot) => {
    const b = el('button', 'tab');
    b.setAttribute('role', 'tab');
    b.setAttribute('aria-selected', String(state.selected === id));
    if (dot) b.append(el('span', dot));
    b.append(el('span', null, label));
    b.addEventListener('click', () => select(id));
    tabs.append(b);
  };
  if (state.scanners.length > 1) make('all', 'All');
  for (const s of state.scanners) make(s.id, s.name, dotClass(s));
}

function render() {
  renderTabs();
  const all = state.selected === 'all';
  $('#overview').hidden = !all;
  $('#scanner').hidden = all;
  if (all) renderOverview();
  else if (current()) renderScanner(current());
  document.title = all || !current() ? 'Scanner Master Control' : `${current().name} · Scanner Master Control`;
}

function renderOverview() {
  const grid = $('#overview');
  grid.replaceChildren();
  for (const s of state.scanners) {
    const tile = el('button', 'tile' + (s.isReceiving ? ' rx' : ''));
    const name = el('div', 'name');
    name.append(el('span', dotClass(s)), el('span', null, s.name), el('span', 'lcd-dim small', s.identity));
    tile.append(
      name,
      el('div', 'line lcd-dim small', s.state),
      el('div', 'line', s.system),
      el('div', 'line lcd-dim', s.department),
      el('div', 'line channel', s.channel || '—'),
      el('div', 'line', [s.talkgroup, s.unit, s.rssi].filter(Boolean).join('  ')),
    );
    tile.addEventListener('click', () => select(s.id));
    grid.append(tile);
  }
  $('#calls-empty').hidden = true;
}

function setText(id, value) {
  const e = document.getElementById(id);
  if (e.textContent !== value) e.textContent = value;
}

function renderScanner(s) {
  $('#lcd').classList.toggle('rx', s.isReceiving);
  setText('mode', s.mode);
  setText('p25', s.p25Status);
  const bars = Math.max(0, Math.min(5, s.signalBars));
  setText('bars', '▮'.repeat(bars) + '▯'.repeat(5 - bars));
  setText('rssi', s.rssi);
  setText('system', s.system);
  setText('dept', s.department);
  setText('channel', s.channel || (s.isConnected ? 'Scanning…' : '—'));
  setText('tg', s.talkgroup);
  setText('unit', s.unit);
  setText('service', s.service);
  setText('freq', s.frequency);
  setText('site', s.site);
  setText('overlay', s.overlay);
  setText('state', [s.state, s.identity].filter(Boolean).join(' · '));
  $('#sys-hold').hidden = !s.systemHold;
  $('#dept-hold').hidden = !s.departmentHold;
  $('#ch-hold').hidden = !s.channelHold;
  $('#ch-avoid').hidden = !s.channelAvoided;
  $('#rec').hidden = !s.recording;

  for (const b of document.querySelectorAll('#keys button.key, #tune-form button')) b.disabled = !s.isConnected;
  for (const kind of ['volume', 'squelch']) {
    const input = document.getElementById(kind);
    input.disabled = !s.isConnected;
    // Don't yank the slider while the user is moving it or their change is in flight.
    if (Date.now() - state.editedAt[kind] > EDIT_GRACE_MS) {
      input.value = s[kind];
      setText(`${kind}-out`, String(s[kind]));
    }
  }
}

// ------------------------------------------------------------------ keys

function sendKey(key, longPress) {
  const s = current();
  if (!s) return;
  post(`/api/scanners/${encodeURIComponent(s.id)}/key`, { key, long: longPress });
}

function bindKey(btn) {
  let timer = null;
  let fired = false;

  btn.addEventListener('pointerdown', (e) => {
    if (btn.disabled || e.button > 0) return;
    btn.setPointerCapture(e.pointerId);
    fired = false;
    btn.classList.add('pressed');
    timer = setTimeout(() => {
      fired = true;
      btn.classList.add('long');
      vibrate(35);
      sendKey(btn.dataset.key, true);
    }, LONG_PRESS_MS);
  });

  const finish = (e) => {
    if (timer === null) return;
    clearTimeout(timer);
    timer = null;
    btn.classList.remove('pressed', 'long');
    if (!fired && e.type === 'pointerup') {
      vibrate(10);
      sendKey(btn.dataset.key, false);
    }
  };
  btn.addEventListener('pointerup', finish);
  btn.addEventListener('pointercancel', finish);
  btn.addEventListener('contextmenu', (e) => e.preventDefault());
  // Keyboard: Enter/Space = press, Shift+Enter = long press.
  btn.addEventListener('keydown', (e) => {
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      e.stopPropagation(); // not also a global shortcut
      sendKey(btn.dataset.key, e.shiftKey);
    }
  });
}

document.querySelectorAll('#keys button.key').forEach(bindKey);

// PC shortcuts: digits = keypad, ← → = knob, Space = knob push (not while typing).
document.addEventListener('keydown', (e) => {
  if (!state.control || state.selected === 'all' || !current() || !current().isConnected) return;
  if (e.target instanceof HTMLInputElement || e.target instanceof HTMLTextAreaElement || e.target instanceof HTMLSelectElement || e.ctrlKey || e.metaKey || e.altKey) return;
  if (e.key === ' ' && e.target instanceof HTMLButtonElement) return; // Space activates the focused button instead
  const map = { ArrowLeft: '<', ArrowRight: '>', ' ': '^' };
  const key = /^[0-9]$/.test(e.key) ? e.key : map[e.key];
  if (key) {
    e.preventDefault();
    sendKey(key, false);
  }
});

// ------------------------------------------------------------------ volume / squelch

for (const kind of ['volume', 'squelch']) {
  const input = document.getElementById(kind);
  input.addEventListener('input', () => {
    state.editedAt[kind] = Date.now();
    setText(`${kind}-out`, input.value);
  });
  input.addEventListener('change', () => {
    state.editedAt[kind] = Date.now();
    const s = current();
    if (s) post(`/api/scanners/${encodeURIComponent(s.id)}/level`, { kind, value: Number(input.value) });
  });
}

// ------------------------------------------------------------------ tune

$('#tune-form').addEventListener('submit', async (e) => {
  e.preventDefault();
  const s = current();
  const mhz = Number($('#tune-mhz').value.trim().replace(',', '.'));
  if (!s) return;
  if (!Number.isFinite(mhz) || mhz <= 0) { toast('Enter a frequency in MHz, e.g. 154.43'); return; }
  const mode = $('#tune-mode').value || null;
  const r = await post(`/api/scanners/${encodeURIComponent(s.id)}/tune`, { mhz, mode });
  if (r.ok) toast(`Holding on ${mhz.toFixed(4)} MHz`);
});

// ------------------------------------------------------------------ live audio

// The app streams frames of [int32 LE sample rate][int32 LE length][16-bit mono PCM]. They are queued about a
// quarter second ahead so network jitter doesn't cause gaps; if playback falls more than 1.5 s behind it catches up.
const LIVE_LEAD_S = 0.25;
const LIVE_MAX_LAG_S = 1.5;

$('#listen').addEventListener('click', () => {
  if (state.live) stopListening();
  else startListening();
});

function setListenUi(on, text) {
  const b = $('#listen');
  b.setAttribute('aria-pressed', String(on));
  b.textContent = on ? '■ Stop listening' : '▶ Listen live';
  setText('listen-state', text || '');
}

function stopListening() {
  const live = state.live;
  if (!live) return;
  state.live = null;
  live.abort.abort();
  live.ctx.close().catch(() => {});
  setListenUi(false);
}

async function startListening() {
  const s = current();
  if (!s) return;
  if (state.playingId !== null) { player.pause(); state.playingId = null; renderCalls(); }
  const AudioCtx = window.AudioContext || window.webkitAudioContext;
  if (!AudioCtx) { toast('This browser cannot play live audio.'); return; }
  // Created in the click so mobile browsers allow sound.
  const live = { id: s.id, abort: new AbortController(), ctx: new AudioCtx(), next: -1 };
  live.ctx.resume().catch(() => {});
  // Phones suspend audio when locked or switched away; say so rather than show "Live" in silence.
  live.ctx.addEventListener('statechange', () => {
    if (state.live !== live) return;
    setListenUi(true, live.ctx.state === 'running' ? 'Live' : 'Paused by the phone: tap anywhere on the page to resume');
  });
  state.live = live;
  setListenUi(true, 'Connecting…');
  let res;
  try {
    res = await api(`/api/scanners/${encodeURIComponent(s.id)}/live`, { signal: live.abort.signal });
  } catch (e) {
    if (state.live === live) { stopListening(); if (e.message !== 'signed out') toast('Cannot reach Scanner Master Control.'); }
    return;
  }
  if (!res.ok || !res.body) {
    let message = 'Live audio is not available.';
    try { message = (await res.json()).message || message; } catch { /* not JSON */ }
    if (state.live === live) stopListening();
    toast(message);
    return;
  }
  setListenUi(true, 'Live');
  const reader = res.body.getReader();
  let buf = new Uint8Array(0);
  try {
    for (;;) {
      const { value, done } = await reader.read();
      if (done || state.live !== live) break;
      buf = concat(buf, value);
      let off = 0;
      while (buf.length - off >= 8) {
        const view = new DataView(buf.buffer, buf.byteOffset + off);
        const rate = view.getInt32(0, true);
        const len = view.getInt32(4, true);
        if (buf.length - off - 8 < len) break;
        playPcm(live, buf.subarray(off + 8, off + 8 + len), rate);
        off += 8 + len;
      }
      buf = buf.slice(off);
    }
  } catch { /* aborted or connection lost */ }
  if (state.live === live) { stopListening(); toast('Live audio stopped.'); }
}

function concat(a, b) {
  if (!a.length) return b;
  const out = new Uint8Array(a.length + b.length);
  out.set(a);
  out.set(b, a.length);
  return out;
}

function playPcm(live, bytes, rate) {
  const n = bytes.length >> 1;
  if (!n || rate < 3000 || rate > 768000) return;
  const ctx = live.ctx;
  const buffer = ctx.createBuffer(1, n, rate);
  const ch = buffer.getChannelData(0);
  const view = new DataView(bytes.buffer, bytes.byteOffset, n * 2);
  for (let i = 0; i < n; i++) ch[i] = view.getInt16(i * 2, true) / 32768;
  const now = ctx.currentTime;
  if (live.next < now || live.next - now > LIVE_MAX_LAG_S) live.next = now + LIVE_LEAD_S;
  const src = ctx.createBufferSource();
  src.buffer = buffer;
  src.connect(ctx.destination);
  src.start(live.next);
  live.next += buffer.duration;
}

// ------------------------------------------------------------------ calls

let filterTimer = 0;
$('#filter').addEventListener('input', (e) => {
  clearTimeout(filterTimer);
  filterTimer = setTimeout(() => {
    state.filter = e.target.value.trim();
    loadCalls();
  }, 350);
});

async function loadCalls() {
  if (state.selected === 'all') return;
  const s = current();
  if (!s) return;
  const q = new URLSearchParams({ scanner: s.name, limit: '100' });
  if (state.filter) q.set('filter', state.filter);
  try {
    state.calls = await (await api('/api/calls?' + q)).json();
    renderCalls();
  } catch { /* shown elsewhere */ }
}

// The phone woke or the tab came back: resume live audio the browser paused. Some phones only allow it from a
// tap, so any tap on the page tries too.
function resumeLive() {
  if (state.live && state.live.ctx.state !== 'running') state.live.ctx.resume().catch(() => {});
}
document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible') resumeLive(); });
document.addEventListener('pointerdown', resumeLive);

let filteredReload = 0;
function onCall(call) {
  const s = current();
  if (!s || call.scanner !== s.name) return;
  if (state.filter) {
    // The server applies the filter: fetch again (at most every 2 s) instead of dropping new calls.
    clearTimeout(filteredReload);
    filteredReload = setTimeout(loadCalls, 2000);
    return;
  }
  state.calls.unshift(call);
  state.calls.length = Math.min(state.calls.length, MAX_CALLS);
  renderCalls(call.id);
}

// A call's upload results or transcript arrived after it was listed.
function onCallUpdate(call) {
  const i = state.calls.findIndex((c) => c.id === call.id);
  if (i < 0) return;
  state.calls[i] = call;
  renderCalls();
}

// ------------------------------------------------------------------ alerts

const MAX_ALERTS = 5;
state.alertSound = localStorage.getItem('smc.alertSound') === 'on';

function showAlertSoundButton() {
  const b = $('#alert-sound');
  b.textContent = state.alertSound ? '🔔' : '🔕';
  b.title = state.alertSound ? 'Alert sound on' : 'Alert sound off';
  b.setAttribute('aria-pressed', String(state.alertSound));
}

$('#alert-sound').addEventListener('click', () => {
  state.alertSound = !state.alertSound;
  localStorage.setItem('smc.alertSound', state.alertSound ? 'on' : 'off');
  showAlertSoundButton();
  if (state.alertSound) {
    beep();   // a tap lets the browser play sound later
    // Notifications only work over HTTPS (or on the PC itself); elsewhere the banner, sound and vibration still do.
    if ('Notification' in window && Notification.permission === 'default') Notification.requestPermission().catch(() => {});
  }
});
showAlertSoundButton();

let beepCtx;
function beep() {
  try {
    beepCtx = beepCtx || new (window.AudioContext || window.webkitAudioContext)();
    beepCtx.resume();
    const t = beepCtx.currentTime;
    for (const [at, f] of [[0, 880], [0.18, 1175]]) {
      const o = beepCtx.createOscillator();
      const g = beepCtx.createGain();
      o.frequency.value = f;
      g.gain.setValueAtTime(0.0001, t + at);
      g.gain.exponentialRampToValueAtTime(0.3, t + at + 0.02);
      g.gain.exponentialRampToValueAtTime(0.0001, t + at + 0.16);
      o.connect(g).connect(beepCtx.destination);
      o.start(t + at);
      o.stop(t + at + 0.17);
    }
  } catch { /* no audio */ }
}

function onAlert(alert) {
  const list = $('#alerts');
  const item = el('div', 'alert');
  item.setAttribute('role', 'alert');
  const text = el('div', 'alert-text');
  text.append(el('strong', '', alert.title), el('span', 'dim small', ' ' + timeText(alert.time)), el('div', '', alert.text));
  const close = el('button', 'icon-btn', '×');
  close.setAttribute('aria-label', 'Dismiss alert');
  close.addEventListener('click', () => item.remove());
  item.append(text, close);
  list.prepend(item);
  while (list.children.length > MAX_ALERTS) list.lastElementChild.remove();
  vibrate([200, 100, 200]);
  if (state.alertSound) beep();
  if (document.visibilityState !== 'visible' && 'Notification' in window && Notification.permission === 'granted') {
    try { new Notification(alert.title, { body: alert.text, icon: 'icon.png', tag: 'smc-alert' }); } catch { /* not allowed here */ }
  }
}

function renderCalls(newId) {
  const list = $('#calls');
  // Keep keyboard / screen-reader focus on the same call's button across the rebuild.
  const focusedId = document.activeElement && list.contains(document.activeElement)
    ? document.activeElement.closest('li')?.dataset.id : undefined;
  list.replaceChildren();
  for (const c of state.calls) {
    const li = el('li', 'call' + (c.id === newId ? ' new' : ''));
    li.dataset.id = String(c.id);
    const play = el('button', 'play' + (state.playingId === c.id ? ' playing' : ''), state.playingId === c.id ? '■' : '▶');
    play.disabled = !c.hasAudio;
    play.setAttribute('aria-label', state.playingId === c.id ? 'Stop' : 'Play recording');
    play.addEventListener('click', () => togglePlay(c.id));
    const sub = [c.talkgroup && `TG ${c.talkgroup}`, c.unit && `UID ${c.unit}`, c.department].filter(Boolean).join(' · ');
    li.append(
      play,
      el('div', 'title', c.channel || '(unknown)'),
      el('div', 'when', timeText(c.start)),
      el('div', 'sub', sub),
      el('div', 'len', c.seconds != null ? `${c.seconds.toFixed(1)} s` : ''),
    );
    if (c.transcript) li.append(el('div', 'said', '“' + c.transcript + '”'));
    if (c.upload) li.append(el('div', 'upload', '⇧ ' + c.upload));
    list.append(li);
  }
  $('#calls-empty').hidden = state.calls.length > 0;
  if (focusedId) list.querySelector(`li[data-id="${focusedId}"] button`)?.focus();
}

const player = $('#player');
function togglePlay(id) {
  if (state.playingId === id) {
    player.pause();
    state.playingId = null;
  } else {
    player.src = `/api/calls/${id}/audio`;
    player.play().catch(() => toast('Could not play this recording.'));
    state.playingId = id;
  }
  renderCalls();
}
player.addEventListener('ended', () => { state.playingId = null; renderCalls(); });
player.addEventListener('error', () => {
  if (state.playingId !== null) toast('Could not play this recording.');
  state.playingId = null;
  renderCalls();
});

// A QR code scanned (or link opened) while this page is already loaded only changes the fragment.
window.addEventListener('hashchange', () => {
  const m = location.hash.match(/code=([^&]+)/);
  if (!m) return;
  history.replaceState(null, '', location.pathname);
  login(decodeURIComponent(m[1]));
});

// Collapse the keypad by default on phones; open on larger screens.
$('#keypad').open = window.matchMedia('(min-width: 768px)').matches;

boot();
