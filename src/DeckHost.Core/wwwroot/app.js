// DeckHost tablet client (SPEC \u00A74). Vanilla ES2017, zero build. Dynamic strings go through textContent only.
(function () {
  'use strict';

  const DEVICE_KEY = 'deckhost.device';
  const DIM_KEY = 'deckhost.dim';
  const THEME_KEY = 'deckhost.theme';
  const THEMES = ['graphite', 'oled', 'warm', 'terminal'];
  const STALE_AFTER_MS = 2000;      // socket open, no ping
  const OFFLINE_AFTER_MS = 1500;    // socket closed
  const GHOST_CLICK_MS = 350;
  const HOLD_MS = 450;              // long-press on app tiles opens a new window
  const SLOTS = 12;
  const HISTORY = 60;               // sparkline points (2s apart = 2 minutes)
  const ICON_PREFIX = 'data:image/png;base64,';

  const Icons = window.DeckIcons;
  const $ = function (id) { return document.getElementById(id); };
  const now = function () { return performance.now(); };

  // ---- storage (may be missing or evicted: always route back to Pair Device) ----
  function storageGet(key) {
    try { return window.localStorage.getItem(key); } catch (e) { return null; }
  }
  function storageSet(key, value) {
    try { window.localStorage.setItem(key, value); return true; } catch (e) { return false; }
  }
  function storageRemove(key) {
    try { window.localStorage.removeItem(key); } catch (e) { /* ignore */ }
  }
  function loadDevice() {
    try {
      const d = JSON.parse(storageGet(DEVICE_KEY) || 'null');
      return d && typeof d.deviceId === 'string' && typeof d.token === 'string' ? d : null;
    } catch (e) { return null; }
  }

  // ---- connection state ----
  let device = loadDevice();
  let ws = null;
  let authed = false;
  let seq = -1;
  let bootId = null;
  let webVersion = null;
  let topics = {};
  let clockOffset = null;           // tHost - performance.now()
  let lastPingAt = 0;
  let closedAt = now();
  let reconnectTimer = null;
  let backoff = 1000;
  let replaced = false;
  let alertBaseline = { bootId: null, seq: 0 };
  let aiAlertBaseline = { bootId: null, seq: 0 };
  let deskDismissed = false;
  let lastHostLocked = false;

  function hostNow() { return clockOffset === null ? Date.now() : clockOffset + now(); }
  function isOpen() { return !!ws && ws.readyState === 1 && authed; }

  function send(frame) {
    if (!isOpen()) return false;
    try { ws.send(JSON.stringify(frame)); return true; } catch (e) { return false; }
  }

  // ---- DOM helpers ----
  function setText(el, text) {
    if (el && el.textContent !== text) el.textContent = text;
  }
  function span(cls, text) {
    const s = document.createElement('span');
    s.className = cls;
    s.textContent = text || '';
    return s;
  }
  function div(cls) {
    const d = document.createElement('div');
    d.className = cls;
    return d;
  }
  function setWidth(el, pct) {
    const w = Math.max(0, Math.min(100, pct)) + '%';
    if (el.style.width !== w) el.style.width = w;
  }

  // ---- tiles and buttons ----
  const tapEls = {};        // key -> element
  const handlers = {};      // key -> function
  const holdHandlers = {};  // key -> function (long-press 450ms)
  const prevKinds = {};     // key -> last view.kind (for completion pulse)
  const okTimers = {};      // key -> timer handle
  const decorated = [];     // { el, id }
  const iconTiles = [];     // { ico, id, iconOverride, colorOverride }

  const tracker = new window.DeckCore.ActionTracker({
    send: send,
    isOpen: isOpen,
    now: now,
    hostNow: hostNow,
    setTimer: function (fn, ms) { return setTimeout(fn, ms); },
    clearTimer: function (h) { clearTimeout(h); },
    newId: function () { return Math.random().toString(36).slice(2, 12) + Date.now().toString(36); },
    render: render
  });

  const STATE_CLASSES = ['st-pending', 'st-confirm', 'st-notSent', 'st-checkPc', 'st-flash'];

  function pulseOk(key, el) {
    clearTimeout(okTimers[key]);
    el.classList.add('st-ok');
    okTimers[key] = setTimeout(function () {
      el.classList.remove('st-ok');
      delete okTimers[key];
    }, 350);
  }

  function render(key, view) {
    const el = tapEls[key];
    if (!el) return;
    const prev = prevKinds[key];
    prevKinds[key] = view.kind;
    for (let i = 0; i < STATE_CLASSES.length; i++) el.classList.remove(STATE_CLASSES[i]);
    if (view.kind !== 'idle') el.classList.add('st-' + view.kind);
    else if (prev === 'pending') pulseOk(key, el);
    const status = el.querySelector('.status');
    if (status) setText(status, view.label || '');
  }

  function register(el, key, actionId, args) {
    el.dataset.key = key;
    tapEls[key] = el;
    if (actionId) {
      handlers[key] = function () { tracker.tap(key, actionId, args); };
      if (actionId.indexOf('app.') === 0) {
        holdHandlers[key] = function () { tracker.tap(key, actionId, { mode: 'new' }); };
        el.dataset.holdLabel = 'NEW WINDOW';
      }
      decorated.push({ el: el, id: actionId });
    }
    render(key, tracker.view(key));
  }

  function validIcon(uri) {
    return typeof uri === 'string' && uri.length > ICON_PREFIX.length + 16 && uri.indexOf(ICON_PREFIX) === 0;
  }

  function appIcon(actionId) {
    const icons = topics.appIcons;
    const uri = icons && icons[actionId];
    return validIcon(uri) ? uri : null;
  }

  /** Paint an .ico box: custom icon override, real app icon, or default glyph on gradient. */
  function paintIcon(ico, actionId, imageUri, glyphOverride, colorOverride) {
    if (imageUri && !glyphOverride) {
      let img = ico.querySelector('img');
      if (!img) {
        ico.textContent = '';
        img = document.createElement('img');
        img.alt = '';
        ico.appendChild(img);
      }
      if (img.src !== imageUri) img.src = imageUri;
      ico.classList.add('is-image');
      return;
    }
    const style = Icons.styleFor(actionId);
    const name = glyphOverride || style[0];
    const color = colorOverride || style[1];
    let svg = ico.querySelector('svg');
    if (!svg) {
      ico.textContent = '';
      svg = Icons.glyph(name);
      ico.appendChild(svg);
    } else {
      Icons.setGlyph(svg, name);
    }
    ico.classList.remove('is-image');
    const bg = Icons.gradient(color);
    if (ico.style.background !== bg) ico.style.background = bg;
  }

  function makeTile(key, label, actionId, args, extraClass, iconOverride, colorOverride) {
    const el = document.createElement('button');
    el.type = 'button';
    el.className = 'tile tap' + (extraClass ? ' ' + extraClass : '');
    const ico = div('ico');
    paintIcon(ico, actionId || key, actionId && !iconOverride ? appIcon(actionId) : null, iconOverride, colorOverride);
    el.appendChild(ico);
    el.appendChild(span('label', label));
    el.appendChild(span('sub', ''));
    el.appendChild(span('status', ''));
    if (actionId) iconTiles.push({ ico: ico, id: actionId, iconOverride: iconOverride || null, colorOverride: colorOverride || null });
    register(el, key, actionId, args);
    return el;
  }

  function makeBtn(key, glyphName, actionId, args, extraClass) {
    const el = document.createElement('button');
    el.type = 'button';
    el.className = 'btn tap' + (extraClass ? ' ' + extraClass : '');
    el.appendChild(Icons.glyph(glyphName));
    el.appendChild(span('label', ''));
    el.appendChild(span('sub', ''));
    el.appendChild(span('status', ''));
    register(el, key, actionId, args);
    return el;
  }

  function emptyTile() {
    return div('tile is-empty');
  }

  function dropKeys(prefix) {
    Object.keys(tapEls).forEach(function (k) {
      if (k.indexOf(prefix) === 0) {
        delete tapEls[k];
        delete handlers[k];
        delete holdHandlers[k];
        delete prevKinds[k];
        clearTimeout(okTimers[k]);
        delete okTimers[k];
      }
    });
    for (let i = decorated.length - 1; i >= 0; i--) {
      if (decorated[i].el.dataset.key.indexOf(prefix) === 0) decorated.splice(i, 1);
    }
    for (let i = iconTiles.length - 1; i >= 0; i--) {
      if (!document.body.contains(iconTiles[i].ico) || (iconTiles[i].ico.parentNode.dataset.key || '').indexOf(prefix) === 0) iconTiles.splice(i, 1);
    }
  }

  function refreshAppIcons() {
    for (let i = 0; i < iconTiles.length; i++) {
      const t = iconTiles[i];
      paintIcon(t.ico, t.id, t.iconOverride ? null : appIcon(t.id), t.iconOverride, t.colorOverride);
    }
    decorateAll();
  }

  // ---- DECK & TOOLS (editable profiles) ----
  let deckSig = '';
  let toolsSig = '';

  function catalogById() {
    const map = {};
    (topics.catalog || []).forEach(function (a) { map[a.id] = a; });
    return map;
  }

  function fillProfileGrid(container, prefix, profile, actions) {
    const bySlot = {};
    (profile.tiles || []).forEach(function (t) { bySlot[t.slot] = t; });
    for (let slot = 0; slot < SLOTS; slot++) {
      const t = bySlot[slot];
      if (!t) { container.appendChild(emptyTile()); continue; }
      const info = actions[t.action];
      const key = prefix + profile.id + ':' + slot;
      if (!info) {
        const el = makeTile(key, t.label, null, null, 'is-disabled', t.icon, t.color);
        setText(el.querySelector('.sub'), 'MISSING');
        container.appendChild(el);
        continue;
      }
      let cls = info.allowedWhenLocked ? '' : 'needs-unlock';
      if (t.action.indexOf('mic.') === 0 || t.action.indexOf('mixer.') === 0) cls += ' stale-dim';
      const args = (t.action === 'profile.open' || t.action === 'profile.select') && t.target ? { profile: t.target } : null;
      container.appendChild(makeTile(key, t.label || info.label, t.action, args, cls, t.icon, t.color));
    }
  }

  function buildDeck() {
    const deck = topics.deck;
    const catalog = topics.catalog || [];
    const sig = JSON.stringify(deck || null) + '|' + catalog.map(function (a) { return a.id; }).join(',');
    if (sig === deckSig) return;
    deckSig = sig;

    const panel = $('panel-deck');
    dropKeys('deck:');
    panel.textContent = '';
    if (!deck || !deck.profiles) return;
    const actions = catalogById();

    deck.profiles.forEach(function (profile) {
      const layer = div('layer');
      layer.dataset.profile = profile.id;
      fillProfileGrid(layer, 'deck:', profile, actions);
      panel.appendChild(layer);
    });
    selectProfile();
    buildTools();
    renderProfileMenu();
    decorateAll();
  }

  const DEFAULT_TOOLS = [
    ['focus', 'Focus', 'pomodoro.toggle'],
    ['reset', 'Reset', 'pomodoro.reset'],
    ['skip', 'Skip', 'pomodoro.skip'],
    ['clip', 'Clear Clip', 'clipboard.clear'],
    ['deskP', 'Prev Desk', 'desktop.prev'],
    ['deskN', 'Next Desk', 'desktop.next'],
    ['deskNew', 'New Desk', 'desktop.new'],
    ['mon', 'Next Screen', 'window.nextMonitor'],
    ['lock', 'Lock PC', 'power.lock'],
    ['sleep', 'Sleep', 'power.sleep'],
    ['disp', 'Display Off', 'power.displayOff'],
    ['ai', 'AI Usage', 'ai.status']
  ];

  function buildTools() {
    const deck = topics.deck;
    const actions = catalogById();
    const toolsProfile = deck && deck.profiles ? deck.profiles.find(function (p) { return p.id === 'tools'; }) : null;
    const sig = JSON.stringify(toolsProfile || null) + '|' + Object.keys(actions).sort().join(',');
    if (sig === toolsSig) return;
    toolsSig = sig;

    const panel = $('panel-tools');
    dropKeys('tools:');
    panel.textContent = '';
    if (toolsProfile) {
      fillProfileGrid(panel, 'tools:', toolsProfile, actions);
      return;
    }
    for (let i = 0; i < DEFAULT_TOOLS.length; i++) {
      const d = DEFAULT_TOOLS[i];
      const info = actions[d[2]];
      if (!info) { panel.appendChild(emptyTile()); continue; }
      const cls = info.allowedWhenLocked ? '' : 'needs-unlock';
      panel.appendChild(makeTile('tools:' + d[0], d[1], d[2], null, cls));
    }
  }

  function activeProfileId() {
    const deck = topics.deck;
    const p = topics.profile;
    if (!deck) return null;
    const wanted = p && p.active;
    const exists = (deck.profiles || []).some(function (x) { return x.id === wanted; });
    return exists ? wanted : deck.defaultProfile;
  }

  function selectProfile() {
    const id = activeProfileId();
    const layers = $('panel-deck').children;
    for (let i = 0; i < layers.length; i++) layers[i].classList.toggle('is-active', layers[i].dataset.profile === id);

    const deck = topics.deck;
    let name = id || 'Default';
    if (deck && deck.profiles) {
      for (let i = 0; i < deck.profiles.length; i++) if (deck.profiles[i].id === id) name = deck.profiles[i].name;
    }
    const locked = !!(topics.profile && topics.profile.locked);
    const chip = $('profileChip');
    setText(chip.querySelector('.label'), (locked ? 'PIN: ' : '') + name.toUpperCase());
    chip.classList.toggle('is-on', locked);
    const back = $('backChip');
    back.classList.toggle('hidden', !(topics.profile && topics.profile.canBack));
    renderProfileMenu();
  }

  function toggleProfileMenu() {
    const menu = $('profileMenu');
    const opening = menu.classList.contains('hidden');
    if (opening) renderProfileMenu();
    menu.classList.toggle('hidden', !opening);
  }

  function closeProfileMenu() {
    $('profileMenu').classList.add('hidden');
  }

  function renderProfileMenu() {
    const menu = $('profileMenu');
    const deck = topics.deck;
    if (!deck || !deck.profiles) return;
    dropKeys('pm:');
    menu.textContent = '';
    const activeId = activeProfileId();
    const locked = !!(topics.profile && topics.profile.locked);

    deck.profiles.forEach(function (p) {
      if (p.id === 'tools') return;
      const b = document.createElement('button');
      b.type = 'button';
      b.className = 'pm-item tap' + (p.id === activeId ? ' is-active' : '');
      b.appendChild(Icons.glyph('folderOpen'));
      b.appendChild(span('label', p.name));
      b.appendChild(span('status', ''));
      const key = 'pm:sel:' + p.id;
      b.dataset.key = key;
      tapEls[key] = b;
      handlers[key] = function () {
        closeProfileMenu();
        switchTab('deck');
        tracker.tap('local:pmSelect', 'profile.select', { profile: p.id });
      };
      menu.appendChild(b);
    });

    const lockBtn = document.createElement('button');
    lockBtn.type = 'button';
    lockBtn.className = 'pm-item is-lock tap';
    lockBtn.appendChild(Icons.glyph('pin'));
    lockBtn.appendChild(span('label', locked ? 'Resume auto-switch' : 'Pin current profile'));
    lockBtn.appendChild(span('status', ''));
    lockBtn.dataset.key = 'pm:lock';
    tapEls['pm:lock'] = lockBtn;
    handlers['pm:lock'] = function () {
      closeProfileMenu();
      tracker.tap('pm:lock', 'profile.lock');
    };
    menu.appendChild(lockBtn);
  }

  // ---- decorations from host state (never optimistic) ----
  function pad2(n) { return (n < 10 ? '0' : '') + n; }
  function mmss(ms) {
    const s = Math.max(0, Math.round(ms / 1000));
    return Math.floor(s / 60) + ':' + pad2(s % 60);
  }
  function compactNum(n) {
    if (n >= 1000000) return (n / 1000000).toFixed(1) + 'M';
    if (n >= 1000) return Math.round(n / 1000) + 'K';
    return String(n);
  }

  function pomodoroInfo() {
    const p = topics.pomodoro;
    if (!p) return { sub: '' };
    const left = p.running && p.endsAt ? p.endsAt - hostNow() : p.remainingMs;
    if (p.phase === 'idle') return { sub: p.workMin + ' MIN' };
    if (!p.running) return { sub: 'PAUSED ' + mmss(left) };
    return { sub: (p.phase === 'break' ? 'BREAK ' : 'FOCUS ') + mmss(left), active: true };
  }

  function renderPomoPill() {
    const p = topics.pomodoro;
    const pill = $('pomoPill');
    if (!pill) return;
    if (!p || p.phase === 'idle') { pill.classList.add('hidden'); return; }
    const left = p.running && p.endsAt ? p.endsAt - hostNow() : p.remainingMs;
    pill.classList.remove('hidden');
    setText(pill.querySelector('.label'), mmss(left));
  }

  function decoration(id) {
    const mic = topics.mic;
    const media = topics.media;
    switch (id) {
      case 'mic.toggle':
      case 'mic.mute':
      case 'mic.unmute':
        if (!mic || !mic.available) return { sub: 'NO MIC' };
        return mic.muted ? { sub: 'MUTED', on: true } : { sub: 'LIVE' };
      case 'media.playPause': {
        const playing = !!(media && media.available && media.playing);
        if (!media || !media.available) return { sub: 'NOTHING ON', glyph: 'play' };
        return { sub: media.title || (playing ? 'PLAYING' : 'PAUSED'), active: playing, glyph: playing ? 'pause' : 'play' };
      }
      case 'media.next':
        return { disabled: !!media && media.available && !media.canNext };
      case 'media.prev':
        return { disabled: !!media && media.available && !media.canPrev };
      case 'profile.lock':
        return topics.profile && topics.profile.locked ? { sub: 'ON', active: true } : { sub: 'OFF' };
      case 'pomodoro.toggle':
        return pomodoroInfo();
      case 'pomodoro.reset':
        return topics.pomodoro ? { sub: topics.pomodoro.completedToday + ' TODAY' } : null;
      case 'clipboard.clear': {
        const c = topics.clipboard;
        if (!c || c.kind === 'empty') return { sub: 'EMPTY' };
        if (c.kind === 'text') return { sub: 'TEXT ' + compactNum(c.chars) + ' CH' };
        return { sub: String(c.kind || 'DATA').toUpperCase() };
      }
      case 'ai.status': {
        const a = topics.ai;
        if (!a || !a.available) return { sub: 'NO DATA' };
        const cBuckets = a.claude && a.claude.buckets;
        const five = cBuckets && cBuckets.find(function (b) { return b.id === 'five_hour'; });
        if (five) return { sub: '5H ' + Math.round(five.usedPct) + '%', active: !!a.active };
        if (a.active) return { sub: 'WORKING...', active: true };
        const fresh = typeof a.fresh5hTokens === 'number' ? a.fresh5hTokens : a.window5hTokens;
        return { sub: 'IN/OUT ' + compactNum(fresh || 0) };
      }
      case 'market.refresh': {
        const mk = topics.market;
        if (!mk || !mk.enabled) return { sub: 'OFF' };
        if (mk.stale && (!mk.quotes || !mk.quotes.length)) return { sub: 'STALE' };
        if (mk.quotes && mk.quotes.length) {
          const q = mk.quotes[0];
          const ch = typeof q.changePct === 'number' ? (q.changePct >= 0 ? '+' : '') + q.changePct.toFixed(1) + '%' : '';
          return { sub: q.symbol + ' ' + ch };
        }
        return { sub: '--' };
      }
      case 'weather.refresh': {
        const w = topics.weather;
        if (!w || !w.available) return { sub: w && w.stale ? 'STALE' : '--' };
        return { sub: Math.round(w.temp) + '\u00B0' + w.unit + (w.stale ? ' STALE' : '') };
      }
      case 'power.sleep':
        return topics.power && !topics.power.sleep ? { sub: 'NOT ON PC', disabled: true } : null;
      default:
        return null;
    }
  }

  function decorateAll(onlyId) {
    for (let i = 0; i < decorated.length; i++) {
      const d = decorated[i];
      if (onlyId && d.id !== onlyId) continue;
      const info = decoration(d.id);
      if (!info) continue;
      const sub = d.el.querySelector('.sub');
      if (sub && info.sub !== undefined) setText(sub, info.sub);
      d.el.classList.toggle('is-on', !!info.on);
      d.el.classList.toggle('is-active-state', !!info.active);
      if (info.disabled !== undefined) d.el.classList.toggle('is-disabled', !!info.disabled);
      if (info.glyph) {
        const svg = d.el.querySelector('svg');
        if (svg && !(d.el.querySelector('.ico') && d.el.querySelector('.ico').classList.contains('is-image'))) Icons.setGlyph(svg, info.glyph);
      }
    }
  }

  // ---- left column + desk clock ----
  let tzOffsetMin = null;
  const DAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];
  const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

  function formatShortTime(epochMs, offsetMin) {
    const d = new Date(epochMs + offsetMin * 60000);
    const h = d.getUTCHours();
    return pad2(h) + ':' + pad2(d.getUTCMinutes());
  }

  function renderWorldClockBox(el, entries, baseMs) {
    if (!el) return;
    if (!entries || !entries.length) { el.classList.add('hidden'); el.textContent = ''; return; }
    el.classList.remove('hidden');
    while (el.children.length > entries.length) el.removeChild(el.lastChild);
    for (let i = 0; i < entries.length; i++) {
      const e = entries[i];
      let item = el.children[i];
      if (!item) {
        item = span('wc-item', '');
        item.appendChild(span('wc-lbl', ''));
        item.appendChild(span('wc-val', ''));
        el.appendChild(item);
      }
      setText(item.children[0], e.label);
      setText(item.children[1], formatShortTime(baseMs, e.offsetMin));
    }
  }

  function renderClock() {
    const baseMs = hostNow();
    const off = tzOffsetMin === null ? -new Date().getTimezoneOffset() : tzOffsetMin;
    const d = new Date(baseMs + off * 60000);
    const h = d.getUTCHours();
    const hm = ((h + 11) % 12 + 1) + ':' + pad2(d.getUTCMinutes());
    const sec = pad2(d.getUTCSeconds());
    const ap = h < 12 ? 'AM' : 'PM';
    const dateStr = DAYS[d.getUTCDay()] + ', ' + MONTHS[d.getUTCMonth()] + ' ' + d.getUTCDate() + ', ' + d.getUTCFullYear();

    setText($('clock'), hm);
    setText($('clockSec'), sec);
    setText($('ampm'), ap);
    setText($('date'), dateStr);

    setText($('deskTime'), hm);
    setText($('deskSec'), sec);
    setText($('deskAmpm'), ap);
    setText($('deskDate'), dateStr);

    const wc = (topics.host && topics.host.worldClocks) || [];
    renderWorldClockBox($('worldClocks'), wc, baseMs);
    renderWorldClockBox($('deskWorld'), wc, baseMs);

    evaluateAutoDim(d.getUTCHours());
  }

  let wxGlyph = null;
  function renderWeather() {
    const w = topics.weather;
    const box = $('wxBox');
    const iconBox = $('wxIcon');
    if (!w || !w.available) {
      setText($('weather'), '--');
      setText($('wxDesc'), w && w.stale ? 'WEATHER STALE' : (w && w.location) || 'Weather');
      setText($('wxHiLo'), '');
      setText($('deskWeather'), w && w.stale ? 'Weather stale' : '');
      box.classList.toggle('is-stale', !!(w && w.stale));
      return;
    }
    const name = Icons.weatherGlyph(w.code, w.isDay);
    if (name !== wxGlyph) {
      wxGlyph = name;
      iconBox.textContent = '';
      iconBox.appendChild(Icons.glyph(name));
      iconBox.classList.toggle('is-cloud', name !== 'sun');
    }
    const temp = Math.round(w.temp) + '\u00B0';
    setText($('weather'), temp);
    setText($('wxDesc'), w.stale ? 'STALE' : w.condition);
    const hi = typeof w.high === 'number' ? 'H ' + Math.round(w.high) + '\u00B0' : '';
    const lo = typeof w.low === 'number' ? 'L ' + Math.round(w.low) + '\u00B0' : '';
    setText($('wxHiLo'), (hi + '  ' + lo).trim() || w.location || '');
    setText($('deskWeather'), temp + w.unit + '  \u00B7  ' + w.condition + (hi || lo ? '  (' + (hi + ' ' + lo).trim() + ')' : ''));
    box.classList.toggle('is-stale', !!w.stale);
  }

  const cpuHist = [];
  const gpuHist = [];
  const downHist = [];
  const upHist = [];
  let lastSystem = null;

  function push(arr, v) {
    while (arr.length < HISTORY - 1) arr.push(v);
    arr.push(v);
    if (arr.length > HISTORY) arr.shift();
  }

  function rate(bytes) {
    if (bytes >= 1048576) return (bytes / 1048576).toFixed(1) + ' MB/s';
    if (bytes >= 1024) return Math.round(bytes / 1024) + ' KB/s';
    return Math.round(bytes) + ' B/s';
  }

  function points(values, max) {
    const n = values.length;
    if (n === 0) return '';
    const out = [];
    for (let i = 0; i < n; i++) {
      const x = n === 1 ? 100 : (i / (HISTORY - 1)) * 100 + (HISTORY - n) / (HISTORY - 1) * 100;
      const y = 30 - Math.max(0, Math.min(1, values[i] / max)) * 28 - 1;
      out.push(x.toFixed(1) + ',' + y.toFixed(1));
    }
    return out.join(' ');
  }

  function spark(holder, series) {
    let svg = holder.firstChild;
    if (!svg) {
      svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
      svg.setAttribute('viewBox', '0 0 100 30');
      svg.setAttribute('preserveAspectRatio', 'none');
      holder.appendChild(svg);
    }
    while (svg.childNodes.length < series.length) svg.appendChild(document.createElementNS('http://www.w3.org/2000/svg', 'polyline'));
    for (let i = 0; i < series.length; i++) {
      const s = series[i];
      const line = svg.childNodes[i];
      line.setAttribute('class', s.cls);
      let pts = points(s.values, s.max);
      if (s.area && pts) {
        const first = pts.split(' ')[0].split(',')[0];
        const last = pts.split(' ').slice(-1)[0].split(',')[0];
        pts = first + ',30 ' + pts + ' ' + last + ',30';
      }
      line.setAttribute('points', pts);
    }
  }

  function renderSystem() {
    const s = topics.system;
    if (!s || !s.available) {
      setText($('cpuVal'), '--');
      return;
    }
    if (s !== lastSystem) {
      lastSystem = s;
      push(cpuHist, s.cpu);
      push(gpuHist, typeof s.gpu === 'number' ? s.gpu : 0);
      push(downHist, s.netDown);
      push(upHist, s.netUp);
    }
    setText($('cpuVal'), Math.round(s.cpu) + '%');
    setWidth($('cpuBar'), s.cpu);

    const hasGpu = typeof s.gpu === 'number';
    $('gpuMeter').classList.toggle('hidden', !hasGpu);
    if (hasGpu) {
      const vram = typeof s.vramUsedGb === 'number' ? ' \u00B7 ' + s.vramUsedGb.toFixed(1) + ' GB' : '';
      setText($('gpuVal'), Math.round(s.gpu) + '%' + vram);
      setWidth($('gpuBar'), s.gpu);
    }

    setText($('ramVal'), Math.round(s.ram) + '%  \u00B7  ' + s.ramUsedGb.toFixed(1) + ' / ' + Math.round(s.ramTotalGb) + ' GB');
    setWidth($('ramBar'), s.ram);
    setText($('diskVal'), Math.round(s.disk) + '% active');
    setWidth($('diskBar'), s.disk);
    setText($('netVal'), '\u2193 ' + rate(s.netDown) + '  \u2191 ' + rate(s.netUp));
    spark($('cpuSpark'), [
      { cls: 'area cpu-area', values: cpuHist, max: 100, area: true },
      { cls: 'line cpu-line', values: cpuHist, max: 100 }
    ]);
    const netMax = Math.max(16384, Math.max.apply(null, downHist.concat(upHist)) * 1.15);
    spark($('netSpark'), [
      { cls: 'line down-line', values: downHist, max: netMax },
      { cls: 'line up-line', values: upHist, max: netMax }
    ]);
    renderSysPanel();
  }

  // ---- SYS 2x2 hardware monitor tab ----
  let sysBuilt = false;

  function buildSysPanel() {
    if (sysBuilt) return;
    sysBuilt = true;
    const panel = $('panel-sys');
    panel.textContent = '';

    // Processor
    const cpuCard = div('sq-card is-cpu');
    const cpuHead = div('sq-head');
    cpuHead.appendChild(span('sq-title', 'Processor'));
    const cpuMeta = span('sq-meta', ''); cpuMeta.id = 'sqCpuName';
    cpuHead.appendChild(cpuMeta);
    cpuCard.appendChild(cpuHead);
    const cpuHero = div('sq-hero-row');
    const cpuBigWrap = div('sq-big');
    const cpuBig = span('', '--'); cpuBig.id = 'sqCpuPct';
    cpuBigWrap.appendChild(cpuBig);
    cpuBigWrap.appendChild(span('sq-big-unit', '%'));
    cpuHero.appendChild(cpuBigWrap);
    const cpuPill = span('sq-pill hidden', ''); cpuPill.id = 'sqCpuPill';
    cpuHero.appendChild(cpuPill);
    cpuCard.appendChild(cpuHero);
    const cpuChart = div('sq-chart'); cpuChart.id = 'sqCpuChart';
    cpuCard.appendChild(cpuChart);
    panel.appendChild(cpuCard);

    // Graphics
    const gpuCard = div('sq-card is-gpu');
    const gpuHead = div('sq-head');
    gpuHead.appendChild(span('sq-title', 'Graphics'));
    const gpuMeta = span('sq-meta', ''); gpuMeta.id = 'sqGpuName';
    gpuHead.appendChild(gpuMeta);
    gpuCard.appendChild(gpuHead);
    const gpuHero = div('sq-hero-row');
    const gpuBigWrap = div('sq-big');
    const gpuBig = span('', '--'); gpuBig.id = 'sqGpuPct';
    gpuBigWrap.appendChild(gpuBig);
    gpuBigWrap.appendChild(span('sq-big-unit', '%'));
    gpuHero.appendChild(gpuBigWrap);
    const gpuPill = span('sq-pill hidden', ''); gpuPill.id = 'sqGpuPill';
    gpuHero.appendChild(gpuPill);
    gpuCard.appendChild(gpuHero);
    const gpuChart = div('sq-chart'); gpuChart.id = 'sqGpuChart';
    gpuCard.appendChild(gpuChart);
    panel.appendChild(gpuCard);

    // Memory & Storage
    const memCard = div('sq-card is-mem');
    const memHead = div('sq-head');
    memHead.appendChild(span('sq-title', 'Memory'));
    const uptime = span('sq-meta', ''); uptime.id = 'sqUptime';
    memHead.appendChild(uptime);
    const tmBtn = document.createElement('button');
    tmBtn.type = 'button';
    tmBtn.className = 'sq-taskmgr needs-unlock tap';
    tmBtn.appendChild(span('label', 'Task Mgr \u203A'));
    tmBtn.appendChild(span('status', ''));
    register(tmBtn, 'sys:taskMgr', 'system.taskManager');
    memHead.appendChild(tmBtn);
    memCard.appendChild(memHead);

    const bars = div('sq-bars');
    function addBar(idPrefix, label, fillCls) {
      const row = div('sq-bar-row');
      row.id = idPrefix + 'Row';
      const lbl = div('sq-bar-lbl');
      const nm = span('sq-bar-name', label); nm.id = idPrefix + 'Name';
      const vl = span('sq-bar-val', '--'); vl.id = idPrefix + 'Val';
      lbl.appendChild(nm); lbl.appendChild(vl);
      const bar = div('sq-bar');
      const fill = div('sq-fill ' + fillCls); fill.id = idPrefix + 'Fill';
      bar.appendChild(fill);
      row.appendChild(lbl); row.appendChild(bar);
      bars.appendChild(row);
    }
    addBar('sqRam', 'RAM', 'is-ram');
    addBar('sqSwap', 'SWAP', 'is-swap');
    addBar('sqVram', 'VRAM', 'is-vram');
    memCard.appendChild(bars);

    const drives = div('sq-drives hidden'); drives.id = 'sqDrives';
    memCard.appendChild(drives);
    panel.appendChild(memCard);

    // Network
    const netCard = div('sq-card is-net');
    const netHead = div('sq-head');
    netHead.appendChild(span('sq-title', 'Network'));
    const ping = span('sq-meta', ''); ping.id = 'sqPing';
    netHead.appendChild(ping);
    netCard.appendChild(netHead);
    const rates = div('sq-rates');
    const dn = span('sq-down', '\u2193 0 B/s'); dn.id = 'sqNetDown';
    const up = span('sq-up', '\u2191 0 B/s'); up.id = 'sqNetUp';
    rates.appendChild(dn); rates.appendChild(up);
    netCard.appendChild(rates);
    const netChart = div('sq-chart'); netChart.id = 'sqNetChart';
    netCard.appendChild(netChart);
    panel.appendChild(netCard);
  }

  function renderSysPanel() {
    if (!sysBuilt) return;
    const s = topics.system;
    if (!s || !s.available) return;

    // Processor
    setText($('sqCpuPct'), String(Math.round(s.cpu)));
    setText($('sqCpuName'), s.cpuName || '');
    const cpuParts = [];
    if (typeof s.cpuGhz === 'number' && s.cpuGhz > 0) cpuParts.push(s.cpuGhz.toFixed(1) + ' GHz');
    if (typeof s.cpuThreads === 'number' && s.cpuThreads > 0) cpuParts.push(s.cpuThreads + 'T');
    $('sqCpuPill').classList.toggle('hidden', cpuParts.length === 0);
    setText($('sqCpuPill'), cpuParts.join(' \u00B7 '));
    spark($('sqCpuChart'), [
      { cls: 'area s-cpu-area', values: cpuHist, max: 100, area: true },
      { cls: 'line s-cpu-line', values: cpuHist, max: 100 }
    ]);

    // Graphics
    const hasGpu = typeof s.gpu === 'number';
    setText($('sqGpuPct'), hasGpu ? String(Math.round(s.gpu)) : '--');
    setText($('sqGpuName'), s.gpuName || (hasGpu ? 'GPU' : 'No GPU data'));
    const gParts = [];
    if (typeof s.gpuTempC === 'number') gParts.push(Math.round(s.gpuTempC) + '\u00B0C');
    if (typeof s.gpuPowerW === 'number') gParts.push(Math.round(s.gpuPowerW) + ' W');
    $('sqGpuPill').classList.toggle('hidden', gParts.length === 0);
    setText($('sqGpuPill'), gParts.join(' \u00B7 '));
    spark($('sqGpuChart'), [
      { cls: 'area s-gpu-area', values: gpuHist, max: 100, area: true },
      { cls: 'line s-gpu-line', values: gpuHist, max: 100 }
    ]);

    // Memory & Storage
    setText($('sqUptime'), typeof s.uptimeSec === 'number' && s.uptimeSec > 0
      ? 'Up ' + window.DeckCore.formatDuration(s.uptimeSec * 1000) : '');
    setText($('sqRamVal'), s.ramUsedGb.toFixed(1) + ' / ' + Math.round(s.ramTotalGb) + ' GB');
    setWidth($('sqRamFill'), s.ram);

    const hasSwap = typeof s.swapTotalGb === 'number' && s.swapTotalGb > 0 && typeof s.swapUsedGb === 'number';
    $('sqSwapRow').classList.toggle('hidden', !hasSwap);
    if (hasSwap) {
      setText($('sqSwapVal'), s.swapUsedGb.toFixed(1) + ' / ' + s.swapTotalGb.toFixed(1) + ' GB');
      setWidth($('sqSwapFill'), (s.swapUsedGb / s.swapTotalGb) * 100);
    }

    const hasVram = typeof s.vramUsedGb === 'number';
    $('sqVramRow').classList.toggle('hidden', !hasVram);
    if (hasVram) {
      const shortGpu = s.gpuName ? s.gpuName.replace(/^NVIDIA\s+/i, '') : 'GPU';
      setText($('sqVramName'), 'VRAM \u00B7 ' + shortGpu);
      if (typeof s.vramTotalGb === 'number' && s.vramTotalGb > 0) {
        setText($('sqVramVal'), s.vramUsedGb.toFixed(1) + ' / ' + s.vramTotalGb.toFixed(1) + ' GB');
        setWidth($('sqVramFill'), (s.vramUsedGb / s.vramTotalGb) * 100);
      } else {
        setText($('sqVramVal'), s.vramUsedGb.toFixed(1) + ' GB');
        setWidth($('sqVramFill'), Math.min(100, s.vramUsedGb * 8));
      }
    }

    const drivesEl = $('sqDrives');
    const drives = s.drives || [];
    drivesEl.classList.toggle('hidden', drives.length === 0);
    while (drivesEl.children.length > drives.length) drivesEl.removeChild(drivesEl.lastChild);
    for (let i = 0; i < drives.length; i++) {
      const d = drives[i];
      let item = drivesEl.children[i];
      if (!item) {
        item = div('sq-drive');
        const top = div('sq-drive-top');
        top.appendChild(span('sq-drive-name', ''));
        top.appendChild(span('sq-drive-pct', ''));
        const bar = div('sq-drive-bar');
        bar.appendChild(div('sq-drive-fill'));
        item.appendChild(top); item.appendChild(bar);
        drivesEl.appendChild(item);
      }
      setText(item.children[0].children[0], d.name);
      setText(item.children[0].children[1], d.usedPct + '%');
      const fill = item.children[1].children[0];
      setWidth(fill, d.usedPct);
      fill.className = 'sq-drive-fill' + (d.usedPct >= 92 ? ' is-high' : d.usedPct >= 80 ? ' is-warn' : '');
    }

    // Network
    if (typeof s.pingMs === 'number') {
      setText($('sqPing'), 'Ping ' + s.pingMs + ' ms \u00B7 loss ' + (s.pingLossPct || 0) + '%');
    } else if (typeof s.pingLossPct === 'number' && s.pingLossPct > 0) {
      setText($('sqPing'), 'Ping timeout \u00B7 loss ' + s.pingLossPct + '%');
    } else {
      setText($('sqPing'), '');
    }
    setText($('sqNetDown'), '\u2193 ' + rate(s.netDown));
    setText($('sqNetUp'), '\u2191 ' + rate(s.netUp));
    const netMax = Math.max(16384, Math.max.apply(null, downHist.concat(upHist)) * 1.15);
    spark($('sqNetChart'), [
      { cls: 'area s-down-area', values: downHist, max: netMax, area: true },
      { cls: 'line s-down-line', values: downHist, max: netMax },
      { cls: 'area s-up-area', values: upHist, max: netMax, area: true },
      { cls: 'line s-up-line', values: upHist, max: netMax }
    ]);
  }

  function buildMediaCard() {
    const controls = $('mediaControls');
    controls.appendChild(makeBtn('side:prev', 'prev', 'media.prev'));
    controls.appendChild(makeBtn('side:play', 'play', 'media.playPause', null, 'is-primary'));
    controls.appendChild(makeBtn('side:next', 'next', 'media.next'));

    const row = $('volumeRow');
    row.appendChild(makeBtn('side:volMute', 'speaker', 'mixer.mute', { key: 'master' }));
    row.appendChild(makeBtn('side:volDown', 'minus', 'mixer.down', { key: 'master' }));
    const vol = div('vol');
    const bar = div('bar');
    const fill = div('fill');
    fill.id = 'volFill';
    bar.appendChild(fill);
    vol.appendChild(bar);
    const val = div('vol-val');
    val.id = 'volVal';
    vol.appendChild(val);
    vol.id = 'vol';
    row.appendChild(vol);
    row.appendChild(makeBtn('side:volUp', 'plus', 'mixer.up', { key: 'master' }));
    row.appendChild(makeBtn('side:mic', 'mic', 'mic.toggle'));

    const dCtrl = $('deskControls');
    dCtrl.appendChild(makeBtn('desk:prev', 'prev', 'media.prev'));
    dCtrl.appendChild(makeBtn('desk:play', 'play', 'media.playPause', null, 'is-primary'));
    dCtrl.appendChild(makeBtn('desk:next', 'next', 'media.next'));
    dCtrl.appendChild(makeBtn('desk:mic', 'mic', 'mic.toggle'));
  }

  function renderMedia() {
    const m = topics.media;
    const playing = !!(m && m.available && m.playing);
    setText($('mediaApp'), m && m.available && m.app ? m.app : 'Media');
    setText($('mediaState'), !m || !m.available ? 'Idle' : playing ? 'Playing' : 'Paused');
    const title = m && m.available && m.title ? m.title : 'Nothing playing';
    const artist = m && m.available && m.artist ? m.artist : '';
    setText($('mediaTitle'), title);
    setText($('mediaArtist'), artist);
    setText($('deskMediaTitle'), title);
    setText($('deskMediaSub'), [m && m.app, artist].filter(Boolean).join(' \u00B7 '));
  }

  function renderVolume() {
    const entries = (topics.mixer && topics.mixer.entries) || [];
    let master = null;
    for (let i = 0; i < entries.length; i++) if (entries[i].key === 'master') master = entries[i];
    const vol = $('vol');
    if (!vol) return;
    if (!master) {
      setText($('volVal'), 'No output');
      setWidth($('volFill'), 0);
      return;
    }
    setWidth($('volFill'), master.volume);
    setText($('volVal'), (master.muted ? 'Muted \u00B7 ' : 'Vol ') + master.volume + '%');
    vol.classList.toggle('is-muted', !!master.muted);
    const muteBtn = tapEls['side:volMute'];
    if (muteBtn) {
      Icons.setGlyph(muteBtn.querySelector('svg'), master.muted ? 'speakerOff' : 'speaker');
      muteBtn.classList.toggle('is-on', !!master.muted);
    }
  }

  // ---- ticker bar (Market Watchlist + Claude Code live pill) ----
  function renderTickerBar() {
    const bar = $('tickerBar');
    const mk = topics.market;
    const ai = topics.ai;
    const showMarket = !!(mk && mk.enabled && ((mk.quotes && mk.quotes.length) || mk.stale));
    const showAi = !!(ai && ai.available);
    bar.classList.toggle('hidden', !showMarket && !showAi);
    if (!showMarket && !showAi) return;

    bar.textContent = '';
    bar.appendChild(span('status', tracker.view('side:ticker').label || ''));
    if (showMarket) {
      const qs = mk.quotes || [];
      for (let i = 0; i < qs.length; i++) {
        const q = qs[i];
        const wrap = span('tk-quote', '');
        wrap.appendChild(span('tk-sym', q.symbol));
        wrap.appendChild(span('tk-price', q.price >= 1000 ? q.price.toFixed(0) : q.price.toFixed(2)));
        if (typeof q.changePct === 'number') {
          const ch = span('tk-chg ' + (q.changePct >= 0 ? 'is-up' : 'is-down'),
            (q.changePct >= 0 ? '+' : '') + q.changePct.toFixed(1) + '%');
          wrap.appendChild(ch);
        }
        bar.appendChild(wrap);
      }
      if (mk.stale) bar.appendChild(span('tk-stale', 'STALE'));
    }
    if (showAi) {
      const pill = span('tk-ai tap' + (ai.active ? ' is-active' : ''), '');
      pill.dataset.key = 'side:tickerAi';
      pill.appendChild(span('ai-dot', ''));
      const cBuckets = ai.claude && ai.claude.buckets;
      const gBuckets = ai.gemini && ai.gemini.buckets;
      const parts = [];
      const c5 = cBuckets && cBuckets.find(function (b) { return b.id === 'five_hour'; });
      const g5 = gBuckets && gBuckets.find(function (b) { return b.windowSec <= 18000; });
      if (c5) parts.push('Claude ' + Math.round(c5.usedPct) + '%');
      else if (ai.active) parts.push('Claude Live');
      else parts.push('Claude ' + compactNum(typeof ai.fresh5hTokens === 'number' ? ai.fresh5hTokens : (ai.window5hTokens || 0)));
      if (g5) parts.push('Gem ' + Math.round(g5.usedPct) + '%');
      pill.appendChild(span('ai-txt', parts.join(' \u00B7 ')));
      bar.appendChild(pill);
    }
  }

  // ---- AI Quota tab (Claude + Gemini/Antigravity donut gauges) ----
  const SVG_NS = 'http://www.w3.org/2000/svg';

  function svgEl(tag, attrs) {
    const el = document.createElementNS(SVG_NS, tag);
    Object.keys(attrs).forEach(function (k) { el.setAttribute(k, String(attrs[k])); });
    return el;
  }

  function makeRing(bucket, colorCls, showLeft, compact, nowMs, offMin) {
    const r = 46;
    const circ = 2 * Math.PI * r;
    const used = Math.max(0, Math.min(100, Number(bucket.usedPct) || 0));
    const dashOffset = circ * (1 - used / 100);
    const pace = window.DeckCore.computePace(used, bucket.resetsAtMs, bucket.windowSec, nowMs);

    const item = div('ai-ring-item');
    const wrap = div('ai-ring-wrap');
    const svg = svgEl('svg', { viewBox: '0 0 120 120', class: 'ai-ring-svg', 'aria-hidden': 'true' });
    svg.appendChild(svgEl('circle', { cx: 60, cy: 60, r: r, class: 'ai-track' }));
    if (used > 0.2) {
      svg.appendChild(svgEl('circle', {
        cx: 60, cy: 60, r: r,
        class: 'ai-arc ' + (pace.statusKind === 'warn' && used >= 85 ? 'is-warn' : colorCls),
        'stroke-dasharray': circ.toFixed(2),
        'stroke-dashoffset': dashOffset.toFixed(2),
        transform: 'rotate(-90 60 60)'
      }));
    }
    if (pace.elapsedPct !== null) {
      const deg = (pace.elapsedPct * 3.6).toFixed(1);
      svg.appendChild(svgEl('line', {
        x1: 60, y1: 6, x2: 60, y2: 22,
        class: 'ai-tick',
        transform: 'rotate(' + deg + ' 60 60)'
      }));
    }
    wrap.appendChild(svg);

    const pct = div('ai-pct');
    pct.appendChild(span('', String(Math.round(used))));
    pct.appendChild(span('ai-pct-sym', '%'));
    wrap.appendChild(pct);
    item.appendChild(wrap);

    item.appendChild(span('ai-ring-label', bucket.label || 'Limit'));
    if (showLeft) item.appendChild(span('ai-ring-left', Math.round(100 - used) + '% left'));
    const resetText = window.DeckCore.formatReset(bucket.resetsAtMs, offMin, nowMs);
    if (resetText) item.appendChild(span('ai-ring-reset', resetText));
    if (!compact || pace.statusKind === 'warn') {
      item.appendChild(span('ai-ring-pace is-' + pace.statusKind, pace.statusText));
    }
    return item;
  }

  function makeAiCardHead(cls, glyphName, title, plan, updatedAtMs, refreshKey, nowMs) {
    const head = div('ai-head');
    const logo = div('ai-logo');
    logo.appendChild(Icons.glyph(glyphName));
    head.appendChild(logo);
    head.appendChild(span('ai-name', title));
    if (plan) head.appendChild(span('ai-plan', plan));
    head.appendChild(span('spacer', ''));
    const ago = window.DeckCore.formatAgo(updatedAtMs, nowMs);
    if (ago) head.appendChild(span('ai-ago', ago));
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'ai-refresh tap';
    btn.setAttribute('aria-label', 'Refresh ' + title);
    btn.appendChild(Icons.glyph('refresh'));
    btn.appendChild(span('status', ''));
    register(btn, refreshKey, 'ai.status');
    head.appendChild(btn);
    return head;
  }

  function renderAiPanel() {
    const panel = $('panel-ai');
    if (!panel) return;
    dropKeys('ai:');
    panel.textContent = '';

    const a = topics.ai || {};
    const c = a.claude || {};
    const g = a.gemini || {};
    const nowMs = hostNow();
    const offMin = tzOffsetMin === null ? -new Date().getTimezoneOffset() : tzOffsetMin;

    // ---- Claude card ----
    const cCard = div('ai-card is-claude');
    cCard.appendChild(makeAiCardHead('is-claude', 'sparkle', 'Claude', c.plan || null, c.updatedAtMs, 'ai:refresh:claude', nowMs));
    const cBuckets = c.buckets || [];
    if (cBuckets.length > 0) {
      const compact = cBuckets.length >= 4;
      const grid = div('ai-rings ' + (compact ? 'cols-2 is-compact' : 'cols-' + Math.min(3, cBuckets.length)));
      cBuckets.forEach(function (b) { grid.appendChild(makeRing(b, 'is-claude', false, compact, nowMs, offMin)); });
      cCard.appendChild(grid);
    } else {
      const empty = div('ai-empty');
      empty.appendChild(span('ai-empty-title', 'Connect live quota limits'));
      empty.appendChild(span('ai-empty-sub', 'Open Tray \u2192 Settings \u2192 AI Usage and copy the statusLine snippet into ~/.claude/settings.json to display 5-hour & weekly limits here.'));
      empty.appendChild(span('ai-empty-code', 'claude-limits.json waiting for first turn'));
      cCard.appendChild(empty);
    }
    const sess = c.session;
    if (sess && (sess.model || sess.inputTokens || sess.outputTokens || sess.cacheReadTokens)) {
      const foot = div('ai-foot');
      const r1 = div('ai-foot-row');
      r1.appendChild(span('', 'Latest local session'));
      r1.appendChild(span('ai-foot-strong', sess.model || 'Claude Code'));
      foot.appendChild(r1);
      const r2 = div('ai-foot-row');
      r2.appendChild(span('', 'Fresh tokens (In + Out)'));
      r2.appendChild(span('ai-foot-strong', compactNum((sess.inputTokens || 0) + (sess.outputTokens || 0))));
      foot.appendChild(r2);
      foot.appendChild(span('ai-foot-detail',
        'In ' + compactNum(sess.inputTokens || 0) +
        ' \u00B7 Out ' + compactNum(sess.outputTokens || 0) +
        ' \u00B7 Cached ' + compactNum(sess.cacheReadTokens || 0) +
        (a.cacheHitPct ? ' (' + a.cacheHitPct + '% hit)' : '')));
      if (sess.contextUsed && sess.contextMax) {
        foot.appendChild(span('ai-foot-detail', 'Context ' + compactNum(sess.contextUsed) + ' / ' + compactNum(sess.contextMax)));
      }
      cCard.appendChild(foot);
    }
    panel.appendChild(cCard);

    // ---- Gemini / Antigravity card ----
    const gCard = div('ai-card is-gemini');
    gCard.appendChild(makeAiCardHead('is-gemini', 'bolt', 'Gemini', g.plan || null, g.updatedAtMs, 'ai:refresh:gemini', nowMs));
    const gBuckets = g.buckets || [];
    if (gBuckets.length > 0) {
      const compact = gBuckets.length >= 4;
      const grid = div('ai-rings ' + (compact ? 'cols-2 is-compact' : 'cols-' + Math.min(3, gBuckets.length)));
      gBuckets.forEach(function (b) {
        grid.appendChild(makeRing(b, b.group === 'third_party' ? 'is-third_party' : 'is-gemini', true, compact, nowMs, offMin));
      });
      gCard.appendChild(grid);
    } else {
      const empty = div('ai-empty');
      if (g.status === 'error') {
        empty.appendChild(span('ai-empty-title', 'Could not read agy usage'));
        empty.appendChild(span('ai-empty-sub', 'Make sure you are signed in to the Antigravity CLI, then tap refresh.'));
        empty.appendChild(span('ai-empty-code', 'agy usage --json'));
      } else {
        empty.appendChild(span('ai-empty-title', 'Install Antigravity CLI'));
        empty.appendChild(span('ai-empty-sub', 'Run this once in PowerShell, sign in with agy, and DeckHost will show live 5-hour & weekly quotas for Gemini and Claude/GPT models.'));
        empty.appendChild(span('ai-empty-code', 'irm https://antigravity.google/cli/install.ps1 | iex'));
      }
      gCard.appendChild(empty);
    }
    if (typeof g.credits === 'number' || g.status === 'ok') {
      const foot = div('ai-foot');
      const r1 = div('ai-foot-row');
      r1.appendChild(span('', 'Source'));
      r1.appendChild(span('ai-foot-strong', 'Antigravity CLI (agy)'));
      foot.appendChild(r1);
      if (typeof g.credits === 'number') {
        const r2 = div('ai-foot-row');
        r2.appendChild(span('', 'AI Credits'));
        r2.appendChild(span('ai-foot-strong', Math.round(g.credits).toLocaleString()));
        foot.appendChild(r2);
      }
      gCard.appendChild(foot);
    }
    panel.appendChild(gCard);
  }

  // ---- MIXER tab ----
  let mixerSig = null;
  const mixerRows = {};

  function mixerIcon(ico, key, glyphName) {
    const icons = topics.mixerIcons;
    const uri = icons && icons[key];
    if (validIcon(uri)) { paintIcon(ico, 'app.' + key, uri); return; }
    paintIcon(ico, key === 'master' ? 'power.displayOff' : 'url.' + key, null, glyphName);
  }

  function buildMicRow(panel, unavailable) {
    const row = div('card mrow mic stale-dim' + (unavailable ? ' is-unavailable' : ''));
    const ico = div('ico');
    paintIcon(ico, 'mic.toggle', null);
    row.appendChild(ico);
    const info = div('info');
    info.appendChild(span('name', 'Microphone'));
    info.appendChild(span('value', ''));
    row.appendChild(info);
    row.appendChild(makeBtn('mx:mic', 'mic', 'mic.toggle'));
    panel.appendChild(row);
    mixerRows.$mic = { row: row, value: info.querySelector('.value'), mute: tapEls['mx:mic'] };
  }

  function buildAppRow(panel, entry) {
    const row = div('card mrow stale-dim');
    const ico = div('ico');
    mixerIcon(ico, entry.key, entry.key === 'master' ? 'speaker' : entry.key === 'system' ? 'bolt' : 'apps');
    row.appendChild(ico);
    const info = div('info');
    info.appendChild(span('name', entry.name));
    const bar = div('bar');
    const fill = div('fill');
    bar.appendChild(fill);
    info.appendChild(bar);
    info.appendChild(span('value', ''));
    row.appendChild(info);
    const args = { key: entry.key };
    row.appendChild(makeBtn('mx:down:' + entry.key, 'minus', 'mixer.down', args));
    row.appendChild(makeBtn('mx:up:' + entry.key, 'plus', 'mixer.up', args));
    const mute = makeBtn('mx:mute:' + entry.key, 'speaker', 'mixer.mute', args);
    row.appendChild(mute);
    panel.appendChild(row);
    mixerRows[entry.key] = { row: row, fill: fill, value: info.querySelector('.value'), mute: mute, ico: ico };
  }

  function renderMixer() {
    const panel = $('panel-mixer');
    const mixer = topics.mixer || {};
    const entries = mixer.entries || [];
    const mic = topics.mic || {};
    const micAvail = !!mic.available;
    const sig = (micAvail ? 'M1|' : 'M0|') + entries.map(function (e) { return e.key + '|' + e.name; }).join(',');
    if (sig !== mixerSig) {
      mixerSig = sig;
      dropKeys('mx:');
      Object.keys(mixerRows).forEach(function (k) { delete mixerRows[k]; });
      panel.textContent = '';
      if (micAvail) buildMicRow(panel, false);
      entries.forEach(function (e) { buildAppRow(panel, e); });
      if (entries.length === 0) panel.appendChild(span('empty', mixer.available === false ? 'No audio device found.' : 'No apps are playing audio.'));
      if (!micAvail) buildMicRow(panel, true);
    }

    const m = mixerRows.$mic;
    if (m) {
      setText(m.value, mic.available ? (mic.muted ? 'MUTED' : 'Live') + (mic.device ? ' \u00B7 ' + mic.device : '') : 'No microphone');
      m.row.classList.toggle('is-muted', !!mic.muted);
      m.mute.classList.toggle('is-on', !!mic.muted);
    }
    entries.forEach(function (e) {
      const r = mixerRows[e.key];
      if (!r) return;
      const vol = Math.max(0, Math.min(100, e.volume | 0));
      setWidth(r.fill, vol);
      setText(r.value, (e.muted ? 'MUTED \u00B7 ' : '') + vol + '%');
      r.row.classList.toggle('is-muted', !!e.muted);
      Icons.setGlyph(r.mute.querySelector('svg'), e.muted ? 'speakerOff' : 'speaker');
      r.mute.classList.toggle('is-on', !!e.muted);
    });
    renderVolume();
  }

  function refreshMixerIcons() {
    Object.keys(mixerRows).forEach(function (k) {
      const r = mixerRows[k];
      if (r.ico) mixerIcon(r.ico, k, k === 'master' ? 'speaker' : k === 'system' ? 'bolt' : 'apps');
    });
  }

  // ---- status & ambient desk clock ----
  let lastBadge = '';
  let lastStale = null;
  let lastLocked = null;

  function renderStatus() {
    const open = isOpen();
    const stale = open && now() - lastPingAt > STALE_AFTER_MS;
    const locked = open && !!(topics.host && topics.host.locked);
    if (stale !== lastStale) { document.body.classList.toggle('is-stale', stale); lastStale = stale; }
    if (locked !== lastLocked) { document.body.classList.toggle('is-locked', locked); lastLocked = locked; }

    if (locked && !lastHostLocked) deskDismissed = false;
    lastHostLocked = locked;
    const showDesk = open && locked && !deskDismissed && $('pair').classList.contains('hidden');
    $('deskClock').classList.toggle('hidden', !showDesk);

    let text = 'LIVE';
    let cls = '';
    if (!open) { text = 'OFFLINE'; cls = 'is-bad'; }
    else if (stale) { text = 'STALE'; cls = 'is-warn'; }
    else if (locked) { text = 'PC LOCKED'; cls = 'is-warn'; }
    const sig = text + cls;
    if (sig !== lastBadge) {
      lastBadge = sig;
      const b = $('badge');
      b.textContent = text;
      b.className = 'badge' + (cls ? ' ' + cls : '');
      $('dot').className = 'dot' + (!open ? '' : cls ? ' is-warn' : ' is-live');
      document.body.classList.toggle('is-offline', !open);
    }

    const veilOn = replaced || (!open && closedAt !== null && now() - closedAt > OFFLINE_AFTER_MS);
    const veil = $('veil');
    if (veilOn) {
      const asleep = !!(topics.power && topics.power.asleep);
      setText($('veilText'), replaced ? 'OPEN ELSEWHERE' : asleep ? 'PC ASLEEP' : 'OFFLINE');
      setText($('veilSub'), replaced ? 'Tap to use DeckHost on this screen.' : asleep ? 'Wake the PC to continue.' : 'Waiting for the PC...');
      veil.classList.toggle('is-asleep', asleep && !replaced);
    }
    veil.classList.toggle('hidden', !veilOn || !$('pair').classList.contains('hidden'));
  }

  // ---- Pomodoro full-screen alert & AI banner ----
  let flashTimer = null;
  let aiBannerTimer = null;

  function checkPomodoroAlert() {
    const p = topics.pomodoro;
    if (!p) return;
    if (alertBaseline.bootId !== bootId) { alertBaseline = { bootId: bootId, seq: p.alertSeq }; return; }
    if (p.alertSeq > alertBaseline.seq) {
      alertBaseline.seq = p.alertSeq;
      showFlash(p.alertKind === 'workDone' ? 'BREAK TIME' : 'BACK TO WORK');
    }
  }

  function checkAiAlert() {
    const a = topics.ai;
    if (!a) return;
    if (aiAlertBaseline.bootId !== bootId) { aiAlertBaseline = { bootId: bootId, seq: a.alertSeq || 0 }; return; }
    if ((a.alertSeq || 0) > aiAlertBaseline.seq) {
      aiAlertBaseline.seq = a.alertSeq;
      showAiBanner(a.alertText || 'Claude update', a.alertKind === 'attention');
    }
  }

  function showAiBanner(text, attention) {
    const b = $('aiBanner');
    setText($('aiBannerText'), text);
    b.classList.toggle('is-attention', !!attention);
    b.classList.remove('hidden');
    clearTimeout(aiBannerTimer);
    aiBannerTimer = setTimeout(hideAiBanner, 15000);
  }

  function hideAiBanner() {
    clearTimeout(aiBannerTimer);
    $('aiBanner').classList.add('hidden');
  }

  function showFlash(text) {
    setText($('flashText'), text);
    $('flash').classList.remove('hidden');
    clearTimeout(flashTimer);
    flashTimer = setTimeout(hideFlash, 30000);
  }

  function hideFlash() {
    clearTimeout(flashTimer);
    $('flash').classList.add('hidden');
  }

  // ---- topics ----
  function onTopic(topic) {
    switch (topic) {
      case 'deck':
      case 'catalog':
        buildDeck();
        buildTools();
        decorateAll();
        break;
      case 'appIcons':
        refreshAppIcons();
        break;
      case 'mixerIcons':
        refreshMixerIcons();
        break;
      case 'profile':
        selectProfile();
        decorateAll('profile.lock');
        break;
      case 'mic':
      case 'mixer':
        renderMixer();
        decorateAll();
        break;
      case 'media':
        renderMedia();
        decorateAll();
        break;
      case 'power':
        decorateAll();
        break;
      case 'weather':
        renderWeather();
        decorateAll();
        break;
      case 'pomodoro':
        renderPomoPill();
        decorateAll();
        checkPomodoroAlert();
        break;
      case 'clipboard':
        decorateAll('clipboard.clear');
        break;
      case 'ai':
        renderTickerBar();
        renderAiPanel();
        decorateAll('ai.status');
        checkAiAlert();
        break;
      case 'market':
        renderTickerBar();
        decorateAll('market.refresh');
        break;
      case 'system':
        renderSystem();
        break;
      case 'host': {
        tzOffsetMin = topics.host ? topics.host.tzOffsetMin : null;
        const name = topics.host && topics.host.name ? topics.host.name : 'DeckHost';
        setText($('hostName'), name);
        setText($('deskHost'), name);
        renderClock();
        renderStatus();
        break;
      }
    }
  }

  function renderAll() {
    ['deck', 'appIcons', 'profile', 'mic', 'mixerIcons', 'media', 'weather', 'pomodoro', 'clipboard', 'ai', 'market', 'system', 'host'].forEach(onTopic);
    renderClock();
  }

  // ---- socket ----
  function connect() {
    clearTimeout(reconnectTimer);
    reconnectTimer = null;
    device = device || loadDevice();
    if (!device) { showPair(''); return; }
    replaced = false;
    if (ws) { const old = ws; ws = null; try { old.close(1000); } catch (e) { /* ignore */ } }

    let sock;
    try { sock = new WebSocket('ws://' + location.host + '/ws'); } catch (e) { scheduleReconnect(); return; }
    ws = sock;
    authed = false;
    sock.onopen = function () {
      sock.send(JSON.stringify({ type: 'auth', v: 1, deviceId: device.deviceId, token: device.token }));
    };
    sock.onmessage = function (e) {
      if (sock !== ws) return;
      let m;
      try { m = JSON.parse(e.data); } catch (err) { return; }
      onMessage(m);
    };
    sock.onerror = function () { /* onclose follows */ };
    sock.onclose = function (e) {
      if (sock !== ws) return;
      ws = null;
      onClosed(e.code);
    };
  }

  function onClosed(code) {
    const wasAuthed = authed;
    authed = false;
    closedAt = now();
    tracker.onClose();
    if (code === 4401 || code === 4403) {
      device = null;
      storageRemove(DEVICE_KEY);
      showPair(code === 4403 ? 'This tablet was removed on the PC. Pair it again.' : 'The PC no longer knows this tablet. Pair it again.');
      return;
    }
    if (code === 4409) { replaced = true; renderStatus(); return; }
    if (wasAuthed) backoff = 1000;
    renderStatus();
    scheduleReconnect();
  }

  function scheduleReconnect() {
    clearTimeout(reconnectTimer);
    reconnectTimer = setTimeout(connect, backoff);
    backoff = Math.min(backoff + 1000, 3000);
  }

  function sendQuery(ids) {
    if (ids.length) send({ type: 'query', actionIds: ids });
  }

  function onMessage(m) {
    switch (m.type) {
      case 'ping':
        clockOffset = m.tHost - now();
        lastPingAt = now();
        return;
      case 'snapshot': {
        const nextVer = m.state && m.state.host && m.state.host.webVersion;
        if (webVersion !== null && nextVer && nextVer !== webVersion) {
          location.reload();
          return;
        }
        if (nextVer) webVersion = nextVer;
        authed = true;
        lastPingAt = now();
        closedAt = null;
        backoff = 1000;
        seq = m.seq;
        bootId = m.bootId;
        topics = m.state || {};
        renderAll();
        renderStatus();
        sendQuery(tracker.onSnapshot(bootId));
        return;
      }
      case 'delta':
        if (m.seq !== seq + 1) { send({ type: 'resync' }); return; }
        seq = m.seq;
        topics[m.topic] = m.state;
        onTopic(m.topic);
        return;
      case 'ack':
        tracker.onAck(m.actionId);
        return;
      case 'result':
        tracker.onResult(m);
        return;
      case 'queryResult': {
        const again = tracker.onQueryResult(m);
        if (again.length) setTimeout(function () { sendQuery(again); }, 1000);
        return;
      }
    }
  }

  // ---- pairing ----
  function showPair(message) {
    $('app').classList.add('hidden');
    $('veil').classList.add('hidden');
    $('deskClock').classList.add('hidden');
    $('pair').classList.remove('hidden');
    const msg = $('pairMsg');
    msg.textContent = message || '';
    msg.classList.toggle('is-error', !!message);
  }

  function showApp() {
    $('pair').classList.add('hidden');
    $('app').classList.remove('hidden');
  }

  let pairing = false;

  function pair() {
    const pin = $('pin').value.replace(/\D/g, '');
    const msg = $('pairMsg');
    if (pin.length !== 6) { msg.textContent = 'Enter the 6-digit PIN shown on the PC.'; msg.classList.add('is-error'); return; }
    if (pairing) return;
    pairing = true;
    msg.textContent = 'Pairing...';
    msg.classList.remove('is-error');

    let sock;
    try { sock = new WebSocket('ws://' + location.host + '/ws'); } catch (e) { pairing = false; return; }
    let answered = false;
    sock.onopen = function () {
      sock.send(JSON.stringify({ type: 'pair', v: 1, pin: pin, name: /Android/.test(navigator.userAgent) ? 'Android tablet' : 'Browser' }));
    };
    sock.onmessage = function (e) {
      let m;
      try { m = JSON.parse(e.data); } catch (err) { return; }
      answered = true;
      pairing = false;
      if (m.type === 'paired') {
        device = { deviceId: m.deviceId, token: m.token };
        const saved = storageSet(DEVICE_KEY, JSON.stringify(device));
        $('pin').value = '';
        showApp();
        if (!saved) showFlash('STORAGE OFF');
        connect();
        return;
      }
      msg.classList.add('is-error');
      if (m.reason === 'WRONG_PIN') msg.textContent = 'Wrong PIN.' + (m.attemptsLeft ? ' ' + m.attemptsLeft + ' tries left.' : '');
      else if (m.reason === 'LOCKED_OUT') msg.textContent = 'Too many wrong PINs. Pairing is locked for 15 minutes.';
      else msg.textContent = 'Pairing is closed. Open the tray menu on the PC and choose Pair a tablet... first.';
    };
    sock.onclose = function () {
      pairing = false;
      if (!answered) { msg.textContent = 'Cannot reach the PC. Is the USB cable connected?'; msg.classList.add('is-error'); }
    };
  }

  // ---- local controls: dim, auto-dim, theme, tabs ----
  let dimmed = storageGet(DIM_KEY) === '1';
  let autoDimLast = null;

  function inHourWindow(hour, start, end) {
    if (start === end) return false;
    return start < end ? (hour >= start && hour < end) : (hour >= start || hour < end);
  }

  function evaluateAutoDim(hour) {
    const cfg = topics.host && topics.host.nightDim;
    if (!cfg) return;
    const locked = !!(topics.host && topics.host.locked);
    const desired = (cfg.enabled && inHourWindow(hour, cfg.startHour, cfg.endHour)) || (cfg.dimOnLock && locked);
    if (autoDimLast === null) {
      autoDimLast = desired;
      if (desired) { dimmed = true; applyDim(); }
      return;
    }
    if (desired !== autoDimLast) {
      autoDimLast = desired;
      dimmed = desired;
      storageSet(DIM_KEY, dimmed ? '1' : '0');
      applyDim();
    }
  }

  function toggleDim() {
    dimmed = !dimmed;
    storageSet(DIM_KEY, dimmed ? '1' : '0');
    applyDim();
  }

  function applyDim() {
    $('dim').classList.toggle('hidden', !dimmed);
    $('dimChip').classList.toggle('is-on', dimmed);
  }

  let theme = storageGet(THEME_KEY);
  if (THEMES.indexOf(theme) < 0) theme = 'graphite';

  function applyTheme() {
    document.documentElement.dataset.theme = theme;
  }

  function cycleTheme() {
    theme = THEMES[(THEMES.indexOf(theme) + 1) % THEMES.length];
    storageSet(THEME_KEY, theme);
    applyTheme();
  }

  function switchTab(name) {
    closeProfileMenu();
    $('app').classList.toggle('is-full-view', name === 'ai' || name === 'sys');
    ['deck', 'mixer', 'tools', 'ai', 'sys'].forEach(function (t) {
      $('panel-' + t).classList.toggle('is-active', t === name);
      tapEls['local:tab:' + t].classList.toggle('is-active', t === name);
    });
    if (name === 'ai') renderAiPanel();
    if (name === 'sys') renderSysPanel();
  }

  function chipContent(el, glyphName, text) {
    el.textContent = '';
    el.appendChild(Icons.glyph(glyphName));
    if (text) el.appendChild(span('label', text));
    el.appendChild(span('status', ''));
  }

  function registerStatic() {
    const chip = $('profileChip');
    chipContent(chip, 'pin', 'DEFAULT');
    tapEls['local:profileMenu'] = chip;
    handlers['local:profileMenu'] = toggleProfileMenu;

    const back = $('backChip');
    chipContent(back, 'back', '');
    tapEls['strip:back'] = back;
    handlers['strip:back'] = function () { tracker.tap('strip:back', 'profile.back'); };

    const pomo = $('pomoPill');
    chipContent(pomo, 'timer', '0:00');
    tapEls['strip:pomo'] = pomo;
    handlers['strip:pomo'] = function () { switchTab('tools'); };

    const themeBtn = $('themeChip');
    chipContent(themeBtn, 'palette', '');
    tapEls['local:theme'] = themeBtn;
    handlers['local:theme'] = cycleTheme;

    const dim = $('dimChip');
    chipContent(dim, 'moon', '');
    dim.classList.add('icon-chip');
    dim.setAttribute('aria-label', 'Night Dim');
    tapEls['local:dim'] = dim;
    handlers['local:dim'] = toggleDim;

    const reload = $('reloadChip');
    chipContent(reload, 'refresh', '');
    tapEls['local:reload'] = reload;
    handlers['local:reload'] = function () { location.reload(); };

    ['deck', 'mixer', 'tools', 'ai', 'sys'].forEach(function (t) {
      const el = document.querySelector('[data-key="local:tab:' + t + '"]');
      tapEls['local:tab:' + t] = el;
      handlers['local:tab:' + t] = function () { switchTab(t); };
    });

    handlers['local:pair'] = pair;
    handlers['local:flash'] = hideFlash;
    handlers['local:aiBanner'] = hideAiBanner;
    handlers['local:deskDismiss'] = function () { deskDismissed = true; renderStatus(); };
    handlers['local:veil'] = function () { if (replaced) connect(); };

    const wx = $('wxBox');
    tapEls['side:weather'] = wx;
    handlers['side:weather'] = function () { tracker.tap('side:weather', 'weather.refresh'); };

    const sys = $('sysCard');
    sys.classList.add('tap');
    sys.dataset.key = 'side:sys';
    tapEls['side:sys'] = sys;
    handlers['side:sys'] = function () { switchTab('sys'); };

    const ticker = $('tickerBar');
    ticker.classList.add('tap');
    ticker.dataset.key = 'side:ticker';
    tapEls['side:ticker'] = ticker;
    handlers['side:ticker'] = function () {
      if (topics.market && topics.market.enabled) tracker.tap('side:ticker', 'market.refresh');
      else switchTab('ai');
    };
    handlers['side:tickerAi'] = function () { switchTab('ai'); };

    $('veil').classList.add('tap');
    $('veil').dataset.key = 'local:veil';
    $('pin').addEventListener('keydown', function (e) { if (e.key === 'Enter') pair(); });
  }

  // ---- touch: press feedback, 450ms hold for new window, fire on touchend inside bounds ----
  const SLOP_PX = 10;
  let active = null;          // { el, id, x, y, moved, held, holdTimer }
  let lastTouchEnd = -Infinity;

  function tapTarget(node) {
    while (node && node !== document) {
      if (node.classList && node.classList.contains('tap')) return node;
      node = node.parentNode;
    }
    return null;
  }

  function touchById(list, id) {
    for (let i = 0; i < list.length; i++) if (list[i].identifier === id) return list[i];
    return null;
  }

  function inside(el, touch) {
    const r = el.getBoundingClientRect();
    return touch.clientX >= r.left && touch.clientX <= r.right && touch.clientY >= r.top && touch.clientY <= r.bottom;
  }

  function cancelHold(a) {
    if (a && a.holdTimer) { clearTimeout(a.holdTimer); a.holdTimer = null; }
    if (a && a.el) a.el.classList.remove('is-holding');
  }

  function fire(el, held) {
    const key = el.dataset.key;
    const fn = held && holdHandlers[key] ? holdHandlers[key] : handlers[key];
    if (!fn) return;
    if (typeof navigator.vibrate === 'function') { try { navigator.vibrate(held ? 30 : 15); } catch (e) { /* no motor */ } }
    fn();
  }

  function isPinInput(node) { return node && node.id === 'pin'; }

  document.addEventListener('touchstart', function (e) {
    if (active) return;
    const el = tapTarget(e.target);
    if (!el) {
      if (!$('profileMenu').classList.contains('hidden') && !$('profileMenu').contains(e.target)) closeProfileMenu();
      return;
    }
    const t = e.changedTouches[0];
    const rec = { el: el, id: t.identifier, x: t.clientX, y: t.clientY, moved: false, held: false, holdTimer: null };
    active = rec;
    el.classList.add('is-pressed');
    if (holdHandlers[el.dataset.key]) {
      rec.holdTimer = setTimeout(function () {
        if (active !== rec || rec.moved) return;
        rec.held = true;
        rec.holdTimer = null;
        el.classList.remove('is-pressed');
        el.classList.add('is-holding');
        const status = el.querySelector('.status');
        if (status) setText(status, el.dataset.holdLabel || 'NEW WINDOW');
      }, HOLD_MS);
    }
  }, { passive: true });

  document.addEventListener('touchmove', function (e) {
    if (!active) return;
    const t = touchById(e.changedTouches, active.id);
    if (!t) return;
    if (!active.moved && Math.abs(t.clientX - active.x) + Math.abs(t.clientY - active.y) > SLOP_PX) {
      active.moved = true;
      cancelHold(active);
      const status = active.el.querySelector('.status');
      if (active.held && status) setText(status, '');
      active.held = false;
    }
    active.el.classList.toggle('is-pressed', !active.moved && !active.held && inside(active.el, t));
  }, { passive: true });

  document.addEventListener('touchend', function (e) {
    if (!active) return;
    const t = touchById(e.changedTouches, active.id);
    if (!t) return;
    const el = active.el;
    const moved = active.moved;
    const held = active.held;
    cancelHold(active);
    active = null;
    el.classList.remove('is-pressed');
    lastTouchEnd = now();
    if (e.cancelable) e.preventDefault();
    if (!moved && inside(el, t)) fire(el, held);
  }, { passive: false });

  document.addEventListener('touchcancel', function () {
    if (!active) return;
    cancelHold(active);
    active.el.classList.remove('is-pressed');
    active = null;
  }, { passive: true });

  document.addEventListener('click', function (e) {
    if (now() - lastTouchEnd < GHOST_CLICK_MS && !isPinInput(e.target)) {
      e.preventDefault();
      e.stopPropagation();
      return;
    }
    const el = tapTarget(e.target);
    if (el) { fire(el, false); return; }
    if (!$('profileMenu').classList.contains('hidden') && !$('profileMenu').contains(e.target)) closeProfileMenu();
  }, true);

  // ---- viewport, wake lock, service worker ----
  function lockHeight() {
    document.documentElement.style.setProperty('--app-h', window.innerHeight + 'px');
  }

  let wakeLock = null;
  async function keepAwake() {
    if (!('wakeLock' in navigator) || document.visibilityState !== 'visible' || wakeLock) return;
    try {
      wakeLock = await navigator.wakeLock.request('screen');
      wakeLock.addEventListener('release', function () { wakeLock = null; });
    } catch (e) { wakeLock = null; }
  }

  window.addEventListener('load', lockHeight);
  window.addEventListener('resize', lockHeight);
  window.addEventListener('orientationchange', lockHeight);
  document.addEventListener('visibilitychange', function () {
    if (document.visibilityState !== 'visible') return;
    keepAwake();
    if (!ws && device && !replaced) connect();
  });

  if ('serviceWorker' in navigator) {
    navigator.serviceWorker.register('sw.js').catch(function () { /* optional */ });
  }

  // ---- start ----
  applyTheme();
  registerStatic();
  buildMediaCard();
  buildTools();
  buildSysPanel();
  renderMixer();
  renderMedia();
  renderTickerBar();
  applyDim();
  lockHeight();
  keepAwake();
  let aiTick = 0;
  setInterval(function () {
    renderStatus();
    renderClock();
    renderPomoPill();
    decorateAll('pomodoro.toggle');
    aiTick = (aiTick + 1) % 4;
    if (aiTick === 0 && $('panel-ai').classList.contains('is-active')) renderAiPanel();
  }, 250);

  if (device) { showApp(); connect(); } else { showPair(''); }
})();
