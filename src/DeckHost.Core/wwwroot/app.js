// DeckHost tablet client (SPEC \u00A74). Vanilla ES2017, zero build. Dynamic strings go through textContent only.
(function () {
  'use strict';

  const DEVICE_KEY = 'deckhost.device';
  const DIM_KEY = 'deckhost.dim';
  const STALE_AFTER_MS = 2000;      // socket open, no ping
  const OFFLINE_AFTER_MS = 1500;    // socket closed
  const GHOST_CLICK_MS = 350;
  const SLOTS = 12;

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
  let topics = {};
  let clockOffset = null;           // tHost - performance.now()
  let lastPingAt = 0;
  let closedAt = now();
  let reconnectTimer = null;
  let backoff = 1000;
  let replaced = false;
  let alertBaseline = { bootId: null, seq: 0 };

  function hostNow() { return clockOffset === null ? Date.now() : clockOffset + now(); }
  function isOpen() { return !!ws && ws.readyState === 1 && authed; }

  function send(frame) {
    if (!isOpen()) return false;
    try { ws.send(JSON.stringify(frame)); return true; } catch (e) { return false; }
  }

  // ---- tiles ----
  const tapEls = {};        // key -> element
  const handlers = {};      // key -> function
  const decorated = [];     // { el, id }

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

  function render(key, view) {
    const el = tapEls[key];
    if (!el) return;
    for (let i = 0; i < STATE_CLASSES.length; i++) el.classList.remove(STATE_CLASSES[i]);
    if (view.kind !== 'idle') el.classList.add('st-' + view.kind);
    const status = el.querySelector('.status');
    if (status) setText(status, view.label || '');
  }

  function setText(el, text) {
    if (el.textContent !== text) el.textContent = text;
  }

  function span(cls, text) {
    const s = document.createElement('span');
    s.className = cls;
    s.textContent = text || '';
    return s;
  }

  function makeTile(key, label, actionId, args, extraClass) {
    const el = document.createElement('button');
    el.type = 'button';
    el.className = 'tile tap' + (extraClass ? ' ' + extraClass : '');
    el.dataset.key = key;
    el.appendChild(span('label', label));
    el.appendChild(span('sub', ''));
    el.appendChild(span('status', ''));
    tapEls[key] = el;
    if (actionId) {
      handlers[key] = function () { tracker.tap(key, actionId, args); };
      decorated.push({ el: el, id: actionId });
    }
    render(key, tracker.view(key));
    return el;
  }

  function makeLocalTile(key, label, fn, extraClass) {
    const el = makeTile(key, label, null, null, extraClass);
    handlers[key] = fn;
    return el;
  }

  function emptyTile() {
    const el = document.createElement('div');
    el.className = 'tile is-empty';
    return el;
  }

  function dropKeys(prefix) {
    Object.keys(tapEls).forEach(function (k) {
      if (k.indexOf(prefix) === 0) { delete tapEls[k]; delete handlers[k]; }
    });
    for (let i = decorated.length - 1; i >= 0; i--) {
      if (decorated[i].el.dataset.key.indexOf(prefix) === 0) decorated.splice(i, 1);
    }
  }

  // ---- DECK: every profile pre-rendered as a layer, switched by class ----
  let deckSig = '';

  function catalogById() {
    const map = {};
    (topics.catalog || []).forEach(function (a) { map[a.id] = a; });
    return map;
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
      const layer = document.createElement('div');
      layer.className = 'layer';
      layer.dataset.profile = profile.id;
      const bySlot = {};
      (profile.tiles || []).forEach(function (t) { bySlot[t.slot] = t; });
      for (let slot = 0; slot < SLOTS; slot++) {
        const t = bySlot[slot];
        if (!t) { layer.appendChild(emptyTile()); continue; }
        const info = actions[t.action];
        const key = 'deck:' + profile.id + ':' + slot;
        if (!info) {
          const el = makeTile(key, t.label, null, null, 'is-disabled');
          setText(el.querySelector('.sub'), 'MISSING');
          layer.appendChild(el);
          continue;
        }
        let cls = info.allowedWhenLocked ? '' : 'needs-unlock';
        if (t.action.indexOf('mic.') === 0 || t.action.indexOf('mixer.') === 0) cls += ' stale-dim';
        layer.appendChild(makeTile(key, t.label || info.label, t.action, null, cls));
      }
      panel.appendChild(layer);
    });
    selectProfile();
    decorateAll();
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
    setText(chip.querySelector('.label'), (locked ? 'LOCKED: ' : '') + name.toUpperCase());
    chip.classList.toggle('is-on', locked);
  }

  // ---- tile decorations from host state (never optimistic) ----
  function pad2(n) { return (n < 10 ? '0' : '') + n; }
  function mmss(ms) {
    const s = Math.max(0, Math.round(ms / 1000));
    return Math.floor(s / 60) + ':' + pad2(s % 60);
  }

  function pomodoroInfo() {
    const p = topics.pomodoro;
    if (!p) return { sub: '' };
    const left = p.running && p.endsAt ? p.endsAt - hostNow() : p.remainingMs;
    if (p.phase === 'idle') return { sub: p.workMin + ' MIN' };
    if (!p.running) return { sub: 'PAUSED ' + mmss(left) };
    return { sub: (p.phase === 'break' ? 'BREAK ' : 'FOCUS ') + mmss(left), active: true };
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
      case 'media.playPause':
        if (!media || !media.available) return { sub: 'NOTHING ON' };
        return { sub: media.title || (media.playing ? 'PLAYING' : 'PAUSED'), active: media.playing };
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
      case 'weather.refresh': {
        const w = topics.weather;
        if (!w || !w.available) return { sub: w && w.stale ? 'STALE' : '--' };
        return { sub: Math.round(w.temp) + '\u00B0' + w.unit + (w.stale ? ' STALE' : '') };
      }
      case 'power.sleep':
        return topics.power && !topics.power.sleep ? { sub: 'NOT ON THIS PC', disabled: true } : null;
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
    }
  }

  // ---- MIXER: mic row + one row per app; tap-only, static fill bars ----
  let mixerSig = null;
  const mixerRows = {};   // key -> { row, fill, value, mute }

  function buildMicRow(panel) {
    const row = document.createElement('div');
    row.className = 'mrow mic stale-dim';
    const info = document.createElement('div');
    info.className = 'info';
    info.appendChild(span('name', 'MICROPHONE'));
    info.appendChild(span('value', ''));
    row.appendChild(info);
    row.appendChild(makeTile('mx:mic', 'MUTE', 'mic.toggle', null, ''));
    panel.appendChild(row);
    mixerRows.$mic = { row: row, value: info.querySelector('.value'), mute: tapEls['mx:mic'] };
  }

  function buildAppRow(panel, entry) {
    const row = document.createElement('div');
    row.className = 'mrow stale-dim';
    const info = document.createElement('div');
    info.className = 'info';
    info.appendChild(span('name', entry.name));
    const bar = document.createElement('div');
    bar.className = 'bar';
    const fill = document.createElement('div');
    fill.className = 'fill';
    bar.appendChild(fill);
    info.appendChild(bar);
    info.appendChild(span('value', ''));
    row.appendChild(info);
    const args = { key: entry.key };
    row.appendChild(makeTile('mx:down:' + entry.key, '-10%', 'mixer.down', args, ''));
    row.appendChild(makeTile('mx:up:' + entry.key, '+10%', 'mixer.up', args, ''));
    const mute = makeTile('mx:mute:' + entry.key, 'MUTE', 'mixer.mute', args, '');
    row.appendChild(mute);
    panel.appendChild(row);
    mixerRows[entry.key] = { row: row, fill: fill, value: info.querySelector('.value'), mute: mute };
  }

  function renderMixer() {
    const panel = $('panel-mixer');
    const mixer = topics.mixer || {};
    const entries = mixer.entries || [];
    const sig = entries.map(function (e) { return e.key + '|' + e.name; }).join(',');
    if (sig !== mixerSig) {
      mixerSig = sig;
      dropKeys('mx:');
      Object.keys(mixerRows).forEach(function (k) { delete mixerRows[k]; });
      panel.textContent = '';
      buildMicRow(panel);
      entries.forEach(function (e) { buildAppRow(panel, e); });
      if (entries.length === 0) panel.appendChild(span('empty', mixer.available === false ? 'No audio device found.' : 'No apps are playing audio.'));
    }

    const mic = topics.mic || {};
    const m = mixerRows.$mic;
    if (m) {
      setText(m.value, mic.available ? (mic.muted ? 'MUTED' : 'LIVE') + (mic.device ? ' \u00B7 ' + mic.device : '') : 'No microphone');
      m.row.classList.toggle('is-muted', !!mic.muted);
      setText(m.mute.querySelector('.label'), mic.muted ? 'UNMUTE' : 'MUTE');
    }
    entries.forEach(function (e) {
      const r = mixerRows[e.key];
      if (!r) return;
      const vol = Math.max(0, Math.min(100, e.volume | 0));
      const width = vol + '%';
      if (r.fill.style.width !== width) r.fill.style.width = width;
      setText(r.value, (e.muted ? 'MUTED \u00B7 ' : '') + vol + '%');
      r.row.classList.toggle('is-muted', !!e.muted);
      setText(r.mute.querySelector('.label'), e.muted ? 'UNMUTE' : 'MUTE');
    });
  }

  // ---- TOOLS ----
  function buildTools() {
    const p = $('panel-tools');
    p.appendChild(makeTile('tools:focus', 'Focus', 'pomodoro.toggle'));
    p.appendChild(makeTile('tools:reset', 'Reset', 'pomodoro.reset'));
    p.appendChild(makeTile('tools:skip', 'Skip', 'pomodoro.skip'));
    p.appendChild(makeLocalTile('tools:dim', 'Night Dim', toggleDim));
    p.appendChild(makeTile('tools:prev', 'Prev', 'media.prev'));
    p.appendChild(makeTile('tools:play', 'Play/Pause', 'media.playPause'));
    p.appendChild(makeTile('tools:next', 'Next', 'media.next'));
    p.appendChild(makeTile('tools:mic', 'Mic', 'mic.toggle', null, 'stale-dim'));
    p.appendChild(makeTile('tools:lock', 'Lock PC', 'power.lock', null, 'needs-unlock'));
    p.appendChild(makeTile('tools:sleep', 'Sleep', 'power.sleep', null, 'needs-unlock'));
    p.appendChild(makeTile('tools:displayOff', 'Display Off', 'power.displayOff', null, 'needs-unlock'));
    p.appendChild(makeTile('tools:weather', 'Weather', 'weather.refresh'));
  }

  // ---- status strip ----
  let tzOffsetMin = null;

  function renderClock() {
    const t = hostNow() + (tzOffsetMin === null ? -new Date().getTimezoneOffset() : tzOffsetMin) * 60000;
    const d = new Date(t);
    const h = d.getUTCHours();
    setText($('clock'), ((h + 11) % 12 + 1) + ':' + pad2(d.getUTCMinutes()) + (h < 12 ? ' AM' : ' PM'));
  }

  function renderWeather() {
    const w = topics.weather;
    const el = $('weather');
    if (!w || !w.available) {
      setText(el, w && w.stale ? 'WEATHER STALE' : '--');
      el.classList.toggle('is-stale', !!(w && w.stale));
      return;
    }
    setText(el, Math.round(w.temp) + '\u00B0' + w.unit + ' ' + w.condition + (w.stale ? ' \u00B7 WEATHER STALE' : ''));
    el.classList.toggle('is-stale', !!w.stale);
  }

  function renderSystem() {
    const s = topics.system;
    if (!s || !s.available) { setText($('sys'), ''); return; }
    setText($('sys'), 'CPU ' + Math.round(s.cpu) + '%  RAM ' + Math.round(s.ram) + '%  DSK ' + Math.round(s.disk) + '%');
  }

  let lastBadge = '';
  let lastStale = null;
  let lastLocked = null;

  function renderStatus() {
    const open = isOpen();
    const stale = open && now() - lastPingAt > STALE_AFTER_MS;
    const locked = open && !!(topics.host && topics.host.locked);
    if (stale !== lastStale) { document.body.classList.toggle('is-stale', stale); lastStale = stale; }
    if (locked !== lastLocked) { document.body.classList.toggle('is-locked', locked); lastLocked = locked; }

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
      document.body.classList.toggle('is-offline', !open);
    }

    // Offline veil only after the socket has been closed for >1.5s, so a short USB blip doesn't flash it.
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

  // ---- Pomodoro full-screen alert ----
  let flashTimer = null;

  function checkPomodoroAlert() {
    const p = topics.pomodoro;
    if (!p) return;
    if (alertBaseline.bootId !== bootId) { alertBaseline = { bootId: bootId, seq: p.alertSeq }; return; }
    if (p.alertSeq > alertBaseline.seq) {
      alertBaseline.seq = p.alertSeq;
      showFlash(p.alertKind === 'workDone' ? 'BREAK TIME' : 'BACK TO WORK');
    }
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
        decorateAll();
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
      case 'power':
      case 'weather':
        decorateAll();
        if (topic === 'weather') renderWeather();
        break;
      case 'pomodoro':
        decorateAll();
        checkPomodoroAlert();
        break;
      case 'system':
        renderSystem();
        break;
      case 'host':
        tzOffsetMin = topics.host ? topics.host.tzOffsetMin : null;
        renderClock();
        renderStatus();
        break;
    }
  }

  function renderAll() {
    ['deck', 'profile', 'mic', 'weather', 'pomodoro', 'system', 'host'].forEach(onTopic);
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
    if (code === 4409) { replaced = true; renderStatus(); return; }   // another tab took over: don't fight it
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
        return;   // healthy pings never touch the DOM
      case 'snapshot':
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
        if (!saved) showFlash('STORAGE OFF');   // works now, but needs pairing again after a reload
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

  // ---- local controls ----
  let dimmed = storageGet(DIM_KEY) === '1';

  function toggleDim() {
    dimmed = !dimmed;
    storageSet(DIM_KEY, dimmed ? '1' : '0');
    applyDim();
  }

  function applyDim() {
    $('dim').classList.toggle('hidden', !dimmed);
    $('dimChip').classList.toggle('is-on', dimmed);
    const t = tapEls['tools:dim'];
    if (t) t.classList.toggle('is-active-state', dimmed);
  }

  function switchTab(name) {
    ['deck', 'mixer', 'tools'].forEach(function (t) {
      $('panel-' + t).classList.toggle('is-active', t === name);
      tapEls['local:tab:' + t].classList.toggle('is-active', t === name);
    });
  }

  function registerStatic() {
    const chip = $('profileChip');
    chip.textContent = '';
    chip.appendChild(span('label', 'DEFAULT'));
    chip.appendChild(span('status', ''));
    tapEls['strip:profile'] = chip;
    handlers['strip:profile'] = function () { tracker.tap('strip:profile', 'profile.lock'); };

    tapEls['local:dim'] = $('dimChip');
    handlers['local:dim'] = toggleDim;
    ['deck', 'mixer', 'tools'].forEach(function (t) {
      const el = document.querySelector('[data-key="local:tab:' + t + '"]');
      tapEls['local:tab:' + t] = el;
      handlers['local:tab:' + t] = function () { switchTab(t); };
    });
    handlers['local:pair'] = pair;
    handlers['local:flash'] = hideFlash;
    handlers['local:veil'] = function () { if (replaced) connect(); };
    $('veil').classList.add('tap');
    $('veil').dataset.key = 'local:veil';
    $('pin').addEventListener('keydown', function (e) { if (e.key === 'Enter') pair(); });
  }

  // ---- touch: press feedback on touchstart, fire on touchend inside the tile only ----
  let active = null;          // { el, id }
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

  function fire(el) {
    const fn = handlers[el.dataset.key];
    if (!fn) return;
    if (typeof navigator.vibrate === 'function') { try { navigator.vibrate(15); } catch (e) { /* no motor */ } }
    fn();
  }

  function isPinInput(node) { return node && node.id === 'pin'; }

  document.addEventListener('touchstart', function (e) {
    if (active) return;     // one finger at a time
    const el = tapTarget(e.target);
    if (!el) return;
    const t = e.changedTouches[0];
    active = { el: el, id: t.identifier };
    el.classList.add('is-pressed');
  }, { passive: true });

  document.addEventListener('touchmove', function (e) {
    if (!active) return;
    const t = touchById(e.changedTouches, active.id);
    if (t) active.el.classList.toggle('is-pressed', inside(active.el, t));
  }, { passive: true });

  document.addEventListener('touchend', function (e) {
    if (!active) return;
    const t = touchById(e.changedTouches, active.id);
    if (!t) return;
    const el = active.el;
    active = null;
    el.classList.remove('is-pressed');
    lastTouchEnd = now();
    if (e.cancelable) e.preventDefault();    // no synthetic mouse events / click
    if (inside(el, t)) fire(el);
  }, { passive: false });

  document.addEventListener('touchcancel', function () {
    if (!active) return;
    active.el.classList.remove('is-pressed');
    active = null;
  }, { passive: true });

  // Mouse/desktop clicks, with a ghost-click lock after touches (PIN input exempt).
  document.addEventListener('click', function (e) {
    if (now() - lastTouchEnd < GHOST_CLICK_MS && !isPinInput(e.target)) {
      e.preventDefault();
      e.stopPropagation();
      return;
    }
    const el = tapTarget(e.target);
    if (el) fire(el);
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
  registerStatic();
  buildTools();
  renderMixer();
  applyDim();
  lockHeight();
  keepAwake();
  setInterval(function () {
    renderStatus();
    renderClock();
    decorateAll('pomodoro.toggle');
  }, 250);

  if (device) { showApp(); connect(); } else { showPair(''); }
})();
