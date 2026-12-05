// matinee admin: a small client for the admin API (see src/Matinee/Hosting/Admin.cs). It polls the server's state
// once a second and sends commands; the login token lives in this tab only (sessionStorage).

// Where the API is: ?api=https://host/admin/api/, or next to this page.
const API = new URL(new URLSearchParams(location.search).get('api') || 'api/', location.href);

const $ = (s) => document.querySelector(s);
const store = {
  get(k) { try { return sessionStorage.getItem(k); } catch { return null; } },
  set(k, v) { try { v == null ? sessionStorage.removeItem(k) : sessionStorage.setItem(k, v); } catch { } },
};

let token = store.get('admin-token');
let timer = null;
let seeking = false;       // the position slider is in the admin's hands: don't move it under them
let lastRoom = null;

class ApiError extends Error {
  constructor(status, message) { super(message); this.status = status; }
}

async function api(op, body) {
  const headers = {};
  if (token) headers.Authorization = `Bearer ${token}`;
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  let res;
  try {
    res = await fetch(new URL(op, API), {
      method: body === undefined ? 'GET' : 'POST',
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
      cache: 'no-store',
    });
  } catch {
    throw new ApiError(0, "can't reach the server");
  }
  let data = {};
  try { data = await res.json(); } catch { }
  if (!res.ok) throw new ApiError(res.status, data.error || `${res.status} ${res.statusText}`);
  return data;
}

// ---- login ----

$('#login form').addEventListener('submit', async (e) => {
  e.preventDefault();
  const err = $('#login .err');
  err.textContent = '';
  const button = e.submitter || $('#login button');
  button.disabled = true;
  try {
    token = null;
    const r = await api('login', { password: $('#password').value });
    token = r.token;
    store.set('admin-token', token);
    $('#password').value = '';
    show();
  } catch (x) {
    err.textContent = x.message;
  } finally {
    button.disabled = false;
  }
});

$('#logout').addEventListener('click', async () => {
  try { await api('logout', {}); } catch { }
  loggedOut();
});

function loggedOut(message) {
  token = null;
  store.set('admin-token', null);
  clearInterval(timer);
  timer = null;
  $('#panel').hidden = true;
  $('#login').hidden = false;
  $('#login .err').textContent = message || '';
  $('#password').focus();
}

function show() {
  $('#login').hidden = true;
  $('#panel').hidden = false;
  refresh();
  clearInterval(timer);
  timer = setInterval(refresh, 1000);
}

// ---- commands ----

let flashTimer = null;
function flash(message) {
  const el = $('#flash');
  el.textContent = message;
  el.hidden = !message;
  clearTimeout(flashTimer);
  if (message) flashTimer = setTimeout(() => { el.hidden = true; }, 8000);
}

async function command(op, body = {}) {
  try {
    await api(op, body);
    flash('');
  } catch (x) {
    if (x.status === 401) return loggedOut('logged out (the server restarted, or the session expired)');
    flash(x.message);
  }
  refresh();
}

/** "1:02:03", "62:03", "90" or "90.5" → seconds (NaN if it isn't a time). */
function parseTime(s) {
  s = s.trim();
  if (!s) return 0;
  if (!/^\d+(:\d{1,2}){0,2}(\.\d+)?$/.test(s)) return NaN;
  return s.split(':').reduce((t, part) => t * 60 + Number(part), 0);
}

function clock(s) {
  if (!Number.isFinite(s) || s < 0) s = 0;
  s = Math.floor(s);
  const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), sec = s % 60;
  const mm = h ? String(m).padStart(2, '0') : String(m);
  return `${h ? h + ':' : ''}${mm}:${String(sec).padStart(2, '0')}`;
}

function ago(s) {
  if (s < 60) return `${s}s`;
  if (s < 3600) return `${Math.floor(s / 60)}m`;
  return `${Math.floor(s / 3600)}h${String(Math.floor((s % 3600) / 60)).padStart(2, '0')}`;
}

$('#play-form').addEventListener('submit', (e) => {
  e.preventDefault();
  const at = parseTime($('#start').value);
  if (Number.isNaN(at)) return flash('start at: a time like 1:02:03, or seconds');
  const body = { url: $('#url').value.trim(), at };
  const title = $('#title').value.trim();
  if (title) body.title = title;
  command('play', body);
});
$('#pause').addEventListener('click', () => command('pause'));
$('#resume').addEventListener('click', () => command('resume'));
$('#stop').addEventListener('click', () => command('stop'));

const seek = $('#seek');
seek.addEventListener('input', () => { seeking = true; $('#pos').textContent = clock(Number(seek.value)); });
seek.addEventListener('change', async () => {
  await command('seek', { at: Number(seek.value) });
  seeking = false;
});

$('#room-form').addEventListener('submit', (e) => {
  e.preventDefault();
  const body = { mode: $('#mode').value };
  const delay = Number($('#delay').value);
  if (Number.isFinite(delay) && delay > 0) body.delay = delay;
  command('room', body);
});
$('#reset').addEventListener('click', () => command('room', { reset: true }));

$('#say-form').addEventListener('submit', async (e) => {
  e.preventDefault();
  await command('say', { text: $('#say').value });
  $('#say').value = '';
});

$('#viewers tbody').addEventListener('click', (e) => {
  const b = e.target.closest('button[data-kick]');
  if (!b) return;
  const reason = prompt(`Remove @${b.dataset.nick} from the room? Reason (optional, shown to them):`, '');
  if (reason === null) return;
  command('kick', { id: Number(b.dataset.kick), reason });
});

// ---- state ----

let refreshing = false;
async function refresh() {
  if (refreshing || !token) return;
  refreshing = true;
  try {
    render(await api('state'));
  } catch (x) {
    if (x.status === 401) loggedOut('logged out (the server restarted, or the session expired)');
    else $('#source').textContent = x.message;
  } finally {
    refreshing = false;
  }
}

const SOURCES = { rtmp: 'OBS (RTMP) is publishing', file: 'playing a video', none: 'no source' };

function render(s) {
  const live = $('#live');
  live.textContent = s.live ? 'live' : 'off air';
  live.classList.toggle('on', s.live);

  const p = s.player;
  let source;
  if (s.uplink) {
    source = s.uplink.connected ? `from home: ${SOURCES[p.source] || p.source}` : 'home is not connected';
  } else {
    source = SOURCES[s.source] || s.source;
    if (s.source === 'rtmp' && s.publisher) source += ` from ${s.publisher}`;
  }
  $('#source').textContent = `${source} · up ${ago(s.uptime)}`;

  // Player.
  $('#where').textContent = p.where === 'home' ? '(on the home box)' : '';
  const active = ['starting', 'playing', 'paused'].includes(p.state);
  const off = p.state === 'off' || p.state === 'unreachable';
  $('#play-form button').disabled = off;
  $('#pause').disabled = !['starting', 'playing'].includes(p.state);
  $('#resume').disabled = !['paused', 'ended', 'failed'].includes(p.state);
  $('#stop').disabled = !active;
  const words = {
    off: 'playback is off on this server (play on)', unreachable: "the home box isn't connected",
    idle: 'nothing playing', starting: 'starting', playing: 'playing', paused: 'paused', ended: 'finished', failed: 'failed',
  };
  const titleEl = $('#now-title');
  titleEl.textContent = '';
  if (p.title && p.state !== 'idle' && !off) {
    const b = document.createElement('b');
    b.textContent = p.title;
    titleEl.append(`${words[p.state] || p.state}: `, b);
  } else {
    titleEl.textContent = words[p.state] || p.state;
  }
  const dur = Number.isFinite(p.dur) ? p.dur : null;
  seek.disabled = !(dur && (p.state === 'playing' || p.state === 'paused'));
  seek.max = String(Math.floor(dur || 0));
  if (!seeking) {
    seek.value = String(Math.floor(p.pos || 0));
    $('#pos').textContent = active || p.state === 'failed' ? clock(p.pos) : '0:00';
  }
  $('#dur').textContent = dur ? clock(dur) : (active ? 'live' : '–');
  $('#player-error').textContent = p.state === 'off' ? '' : p.error || '';

  // Room settings: don't fight the admin's edits; fill the form only when the server's values change.
  const room = s.room;
  const key = `${room.mode}/${room.delay}`;
  if (key !== lastRoom) {
    $('#mode').value = room.mode;
    $('#delay').value = String(room.delay);
    lastRoom = key;
  }
  $('#delay').max = String(room.maxDelay);
  $('#reset').hidden = !room.overridden;
  const bits = [`max delay ${room.maxDelay} ms`, `${room.maxViewers} seats`];
  if (!room.password) bits.push('no viewer password');
  if (room.adapt) bits.push('adaptive re-encodes on');
  if (room.hls) bits.push('HLS on');
  if (room.overridden) bits.push('changed here (a config reload keeps it)');
  $('#room-info').textContent = bits.join(' · ');

  // Viewers.
  $('#count').textContent = `(${s.viewers.length})`;
  const rows = s.viewers.map((v) => {
    const tr = document.createElement('tr');
    const dropPct = v.sent + v.dropped > 0 ? (100 * v.dropped) / (v.sent + v.dropped) : 0;
    const cells = [
      `@${v.nick}`, v.remote, ago(v.for), v.stream,
      `${dropPct.toFixed(dropPct < 10 ? 1 : 0)}%`,
      v.ahead == null ? '–' : `${(v.ahead / 1000).toFixed(1)}s`,
      String(v.gaps ?? 0),
    ];
    cells.forEach((text, i) => {
      const td = document.createElement('td');
      td.textContent = text;
      if (i === 4 && dropPct >= 5) td.className = 'bad';
      tr.append(td);
    });
    const td = document.createElement('td');
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'danger';
    b.textContent = 'remove';
    b.dataset.kick = String(v.id);
    b.dataset.nick = v.nick;
    td.append(b);
    tr.append(td);
    return tr;
  });
  $('#viewers tbody').replaceChildren(...rows);
  $('#streams').textContent = s.streams.length > 1 ? `streams: ${s.streams.join(', ')}` : '';
}

if (token) show(); else $('#password').focus();
