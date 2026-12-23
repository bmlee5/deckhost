// DeckHost tablet client (SPEC \u00A74). Vanilla ES2017, zero build. Dynamic strings go through textContent only.
(function () {
  'use strict';

  const DEVICE_KEY = 'deckhost.device';
  const DIM_KEY = 'deckhost.dim';
  const STALE_AFTER_MS = 2000;      // socket open, no ping
  const OFFLINE_AFTER_MS = 1500;    // socket closed
  const GHOST_CLICK_MS = 350;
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
  const decorated = [];     // { el, id }
  const iconTiles = [];     // { ico, id } : tiles whose icon may become a real app icon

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

  function register(el, key, actionId, args) {
    el.dataset.key = key;
    tapEls[key] = el;
    if (actionId) {
      handlers[key] = function () { tracker.tap(key, actionId, args); };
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

  /** Paint an .ico box: a real app icon when the PC sent one, otherwise a glyph on a gradient. */
  function paintIcon(ico, actionId, imageUri, glyphOverride) {
    if (imageUri) {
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
    let svg = ico.querySelector('svg');
    if (!svg) {
      ico.textContent = '';
      svg = Icons.glyph(name);
      ico.appendChild(svg);
    } else {
      Icons.setGlyph(svg, name);
    }
    ico.classList.remove('is-image');
    const bg = Icons.gradient(style[1]);
    if (ico.style.background !== bg) ico.style.background = bg;
  }

  function makeTile(key, label, actionId, args, extraClass) {
    const el = document.createElement('button');
    el.type = 'button';
    el.className = 'tile tap' + (extraClass ? ' ' + extraClass : '');
    const ico = div('ico');
    paintIcon(ico, actionId || key, actionId ? appIcon(actionId) : null);
    el.appendChild(ico);
    el.appendChild(span('label', label));
    el.appendChild(span('sub', ''));
    el.appendChild(span('status', ''));
    if (actionId) iconTiles.push({ ico: ico, id: actionId });
    register(el, key, actionId, args);
    return el;
  }

  function makeLocalTile(key, label, glyphName, fn) {
    const el = makeTile(key, label, null, null, '');
    paintIcon(el.querySelector('.ico'), glyphName === 'moon' ? 'power.sleep' : key, null, glyphName);
    handlers[key] = fn;
    return el;
  }

  /** Compact icon-only button (media card, volume, mixer rows). */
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
      if (k.indexOf(prefix) === 0) { delete tapEls[k]; delete handlers[k]; }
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
      paintIcon(t.ico, t.id, appIcon(t.id));
    }
    decorateAll();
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
      const layer = div('layer');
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
    setText(chip.querySelector('.label'), (locked ? 'PINNED: ' : '') + name.toUpperCase());
    chip.classList.toggle('is-on', locked);
  }

  // ---- decorations from host state (never optimistic) ----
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
      if (info.glyph) {
        const svg = d.el.querySelector('svg');
        if (svg && !(d.el.querySelector('.ico') && d.el.querySelector('.ico').classList.contains('is-image'))) Icons.setGlyph(svg, info.glyph);
      }
    }
  }

  // ---- left column: clock, weather, system, media ----
  let tzOffsetMin = null;
  const DAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];
  const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

  function renderClock() {
    const t = hostNow() + (tzOffsetMin === null ? -new Date().getTimezoneOffset() : tzOffsetMin) * 60000;
    const d = new Date(t);
    const h = d.getUTCHours();
    setText($('clock'), ((h + 11) % 12 + 1) + ':' + pad2(d.getUTCMinutes()));
    setText($('clockSec'), pad2(d.getUTCSeconds()));
    setText($('ampm'), h < 12 ? 'AM' : 'PM');
    setText($('date'), DAYS[d.getUTCDay()] + ', ' + MONTHS[d.getUTCMonth()] + ' ' + d.getUTCDate() + ', ' + d.getUTCFullYear());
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
    setText($('weather'), Math.round(w.temp) + '\u00B0');
    setText($('wxDesc'), w.stale ? 'WEATHER STALE' : w.condition);
    const hi = typeof w.high === 'number' ? 'H ' + Math.round(w.high) + '\u00B0' : '';
    const lo = typeof w.low === 'number' ? 'L ' + Math.round(w.low) + '\u00B0' : '';
    setText($('wxHiLo'), (hi + '  ' + lo).trim() || w.location || '');
    box.classList.toggle('is-stale', !!w.stale);
  }

  const cpuHist = [];
  const downHist = [];
  const upHist = [];
  let lastSystem = null;

  function push(arr, v) {
    while (arr.length < HISTORY - 1) arr.push(v);   // a flat line right away instead of an empty chart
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
      push(downHist, s.netDown);
      push(upHist, s.netUp);
    }
    setText($('cpuVal'), Math.round(s.cpu) + '%');
    setWidth($('cpuBar'), s.cpu);
    setText($('ramVal'), Math.round(s.ram) + '%  \u00B7  ' + s.ramUsedGb.toFixed(1) + ' / ' + Math.round(s.ramTotalGb) + ' GB');
    setWidth($('ramBar'), s.ram);
    setText($('diskVal'), Math.round(s.disk) + '% active');
    setWidth($('diskBar'), s.disk);
    setText($('netVal'), '\u2193 ' + rate(s.netDown) + '   \u2191 ' + rate(s.netUp));
    spark($('cpuSpark'), [
      { cls: 'area cpu-area', values: cpuHist, max: 100, area: true },
      { cls: 'line cpu-line', values: cpuHist, max: 100 }
    ]);
    const netMax = Math.max(16384, Math.max.apply(null, downHist.concat(upHist)) * 1.15);
    spark($('netSpark'), [
      { cls: 'line down-line', values: downHist, max: netMax },
      { cls: 'line up-line', values: upHist, max: netMax }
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
  }

  function renderMedia() {
    const m = topics.media;
    const playing = !!(m && m.available && m.playing);
    setText($('mediaApp'), m && m.available && m.app ? m.app : 'Media');
    setText($('mediaState'), !m || !m.available ? 'Idle' : playing ? 'Playing' : 'Paused');
    setText($('mediaTitle'), m && m.available && m.title ? m.title : 'Nothing playing');
    setText($('mediaArtist'), m && m.available && m.artist ? m.artist : '');
  }

  function renderVolume() {
    const entries = (topics.mixer && topics.mixer.entries) || [];
    let master = null;
    for (let i = 0; i < entries.length; i++) if (entries[i].key === 'master') master = entries[i];
    const vol = $('vol');
    if (!vol) return;
    if (!master) {
      setText($('volVal'), 'No output device');
      setWidth($('volFill'), 0);
      return;
    }
    setWidth($('volFill'), master.volume);
    setText($('volVal'), (master.muted ? 'Muted \u00B7 ' : 'Volume ') + master.volume + '%');
    vol.classList.toggle('is-muted', !!master.muted);
    const muteBtn = tapEls['side:volMute'];
    if (muteBtn) {
      Icons.setGlyph(muteBtn.querySelector('svg'), master.muted ? 'speakerOff' : 'speaker');
      muteBtn.classList.toggle('is-on', !!master.muted);
    }
  }

  // ---- MIXER tab ----
  let mixerSig = null;
  const mixerRows = {};   // key -> { row, fill, value, mute, ico }

  function mixerIcon(ico, key, glyphName) {
    const icons = topics.mixerIcons;
    const uri = icons && icons[key];
    if (validIcon(uri)) { paintIcon(ico, 'app.' + key, uri); return; }
    paintIcon(ico, key === 'master' ? 'power.displayOff' : 'url.' + key, null, glyphName);
  }

  function buildMicRow(panel) {
    const row = div('card mrow mic stale-dim');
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

  // ---- TOOLS ----
  function buildTools() {
    const p = $('panel-tools');
    p.appendChild(makeTile('tools:focus', 'Focus', 'pomodoro.toggle'));
    p.appendChild(makeTile('tools:reset', 'Reset', 'pomodoro.reset'));
    p.appendChild(makeTile('tools:skip', 'Skip', 'pomodoro.skip'));
    p.appendChild(makeLocalTile('tools:dim', 'Night Dim', 'moon', toggleDim));
    p.appendChild(makeTile('tools:prev', 'Prev', 'media.prev'));
    p.appendChild(makeTile('tools:play', 'Play/Pause', 'media.playPause'));
    p.appendChild(makeTile('tools:next', 'Next', 'media.next'));
    p.appendChild(makeTile('tools:mic', 'Mic', 'mic.toggle', null, 'stale-dim'));
    p.appendChild(makeTile('tools:lock', 'Lock PC', 'power.lock', null, 'needs-unlock'));
    p.appendChild(makeTile('tools:sleep', 'Sleep', 'power.sleep', null, 'needs-unlock'));
    p.appendChild(makeTile('tools:displayOff', 'Display Off', 'power.displayOff', null, 'needs-unlock'));
    p.appendChild(makeTile('tools:weather', 'Weather', 'weather.refresh'));
  }

  // ---- status ----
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
      $('dot').className = 'dot' + (!open ? '' : cls ? ' is-warn' : ' is-live');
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
        decorateAll();
        checkPomodoroAlert();
        break;
      case 'system':
        renderSystem();
        break;
      case 'host':
        tzOffsetMin = topics.host ? topics.host.tzOffsetMin : null;
        setText($('hostName'), topics.host && topics.host.name ? topics.host.name : 'DeckHost');
        renderClock();
        renderStatus();
        break;
    }
  }

  function renderAll() {
    ['deck', 'appIcons', 'profile', 'mic', 'mixerIcons', 'media', 'weather', 'pomodoro', 'system', 'host'].forEach(onTopic);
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

  function chipContent(el, glyphName, text) {
    el.textContent = '';
    el.appendChild(Icons.glyph(glyphName));
    el.appendChild(span('label', text));
    el.appendChild(span('status', ''));
  }

  function registerStatic() {
    const chip = $('profileChip');
    chipContent(chip, 'pin', 'DEFAULT');
    tapEls['strip:profile'] = chip;
    handlers['strip:profile'] = function () { tracker.tap('strip:profile', 'profile.lock'); };

    const dim = $('dimChip');
    chipContent(dim, 'moon', 'NIGHT DIM');
    tapEls['local:dim'] = dim;
    handlers['local:dim'] = toggleDim;
    ['deck', 'mixer', 'tools'].forEach(function (t) {
      const el = document.querySelector('[data-key="local:tab:' + t + '"]');
      tapEls['local:tab:' + t] = el;
      handlers['local:tab:' + t] = function () { switchTab(t); };
    });
    handlers['local:pair'] = pair;
    handlers['local:flash'] = hideFlash;
    handlers['local:veil'] = function () { if (replaced) connect(); };

    // Tapping the System card opens Task Manager on the PC.
    const sys = $('sysCard');
    sys.classList.add('tap');
    sys.dataset.key = 'side:sys';
    tapEls['side:sys'] = sys;
    handlers['side:sys'] = function () { tracker.tap('side:sys', 'system.taskManager'); };
    $('veil').classList.add('tap');
    $('veil').dataset.key = 'local:veil';
    $('pin').addEventListener('keydown', function (e) { if (e.key === 'Enter') pair(); });
  }

  // ---- touch: press feedback on touchstart, fire on touchend inside the tile only ----
  const SLOP_PX = 10;         // more movement than this is a scroll/drag, not a tap
  let active = null;          // { el, id, x, y, moved }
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
    active = { el: el, id: t.identifier, x: t.clientX, y: t.clientY, moved: false };
    el.classList.add('is-pressed');
  }, { passive: true });

  document.addEventListener('touchmove', function (e) {
    if (!active) return;
    const t = touchById(e.changedTouches, active.id);
    if (!t) return;
    if (!active.moved && Math.abs(t.clientX - active.x) + Math.abs(t.clientY - active.y) > SLOP_PX) active.moved = true;
    active.el.classList.toggle('is-pressed', !active.moved && inside(active.el, t));
  }, { passive: true });

  document.addEventListener('touchend', function (e) {
    if (!active) return;
    const t = touchById(e.changedTouches, active.id);
    if (!t) return;
    const el = active.el;
    const moved = active.moved;
    active = null;
    el.classList.remove('is-pressed');
    lastTouchEnd = now();
    if (e.cancelable) e.preventDefault();    // no synthetic mouse events / click
    if (!moved && inside(el, t)) fire(el);   // a scroll that ends on a button is not a tap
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
  buildMediaCard();
  buildTools();
  renderMixer();
  renderMedia();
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
