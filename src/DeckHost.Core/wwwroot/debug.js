// Debug client (M1/M2): pair -> connect -> live state + catalog buttons. Not the tablet UI (that is M4).
(function () {
  'use strict';
  const KEY = 'deckhost.device';
  const $ = (id) => document.getElementById(id);
  let ws = null;
  let seq = -1;
  let topics = {};
  let clockOffset = null;              // tHost - performance.now(), from the latest ping
  const confirms = {};                 // action id -> { nonce, timer }
  const buttons = {};                  // action id -> button

  function log(text) {
    const line = new Date().toLocaleTimeString() + '  ' + text + '\n';
    $('log').textContent = (line + $('log').textContent).slice(0, 20000);
  }

  function loadDevice() {
    try { return JSON.parse(localStorage.getItem(KEY) || 'null'); } catch (e) { return null; }
  }
  function saveDevice(d) {
    try { localStorage.setItem(KEY, JSON.stringify(d)); return true; } catch (e) { return false; }
  }

  function hostNow() { return clockOffset === null ? Date.now() : clockOffset + performance.now(); }

  function open(firstFrame, onMessage) {
    const sock = new WebSocket('ws://' + location.host + '/ws');
    sock.onopen = () => sock.send(JSON.stringify(firstFrame));
    sock.onmessage = (e) => onMessage(JSON.parse(e.data), sock);
    sock.onclose = (e) => {
      log('closed ' + e.code + ' ' + e.reason);
      if (sock === ws) { $('status').textContent = 'closed'; ws = null; }
    };
    return sock;
  }

  function renderState() {
    $('state').textContent = JSON.stringify(Object.assign({}, topics, { catalog: undefined, deck: undefined }), null, 2);
  }

  function renderCatalog() {
    const box = $('actions');
    box.textContent = '';
    Object.keys(buttons).forEach((k) => delete buttons[k]);
    (topics.catalog || []).forEach((a) => {
      const b = document.createElement('button');
      b.textContent = a.label + (a.requiresConfirm ? ' *' : '');
      b.title = a.id;
      b.onclick = () => sendAction(a.id);
      buttons[a.id] = b;
      box.appendChild(b);
    });
  }

  function onMessage(m) {
    switch (m.type) {
      case 'ping':
        clockOffset = m.tHost - performance.now();
        $('ping').textContent = new Date(m.tHost).toLocaleTimeString();
        return;
      case 'snapshot':
        seq = m.seq;
        topics = m.state || {};
        $('status').textContent = 'connected (boot ' + m.bootId.slice(0, 8) + ', seq ' + seq + ')';
        renderCatalog();
        renderState();
        log('snapshot seq ' + seq);
        return;
      case 'delta':
        if (m.seq !== seq + 1) {
          log('seq gap (' + seq + ' -> ' + m.seq + '), resyncing');
          ws.send(JSON.stringify({ type: 'resync' }));
          return;
        }
        seq = m.seq;
        topics[m.topic] = m.state;
        if (m.topic === 'catalog') renderCatalog();
        renderState();
        return;
      case 'result':
        onResult(m);
        return;
      default:
        log(JSON.stringify(m));
    }
  }

  function onResult(m) {
    log('result ' + m.actionId.slice(0, 6) + ': ' + (m.ok ? 'OK' : m.code));
    const pending = sent[m.actionId];
    delete sent[m.actionId];
    if (!pending || m.code !== 'CONFIRM_REQUIRED') return;
    const b = buttons[pending];
    if (!b) return;
    const label = b.textContent;
    b.textContent = 'TAP AGAIN';
    const timer = setTimeout(() => { delete confirms[pending]; b.textContent = label; }, m.confirmExpiresInMs || 3000);
    confirms[pending] = { nonce: m.confirmNonce, timer: timer, label: label };
  }

  const sent = {}; // actionId -> action id, to match results to buttons

  function sendAction(id) {
    if (!ws || ws.readyState !== 1) { log('NOT SENT (socket closed)'); return; }
    const actionId = Math.random().toString(36).slice(2) + Date.now().toString(36);
    const frame = { type: 'action', actionId: actionId, id: id, t: Math.round(hostNow()) };
    const c = confirms[id];
    if (c) {
      frame.confirmNonce = c.nonce;
      clearTimeout(c.timer);
      buttons[id].textContent = c.label;
      delete confirms[id];
    }
    if (id === 'debug.echo') frame.args = { hello: 'world' };
    if (id.indexOf('mixer.') === 0) frame.args = { key: document.getElementById('mixerKey').value.trim() };
    sent[actionId] = id;
    ws.send(JSON.stringify(frame));
    log('sent ' + id + ' (' + actionId.slice(0, 6) + ')');
  }

  $('pair').onclick = () => {
    const pin = $('pin').value.trim();
    open({ type: 'pair', v: 1, pin: pin, name: 'Debug page' }, (m) => {
      if (m.type === 'paired') {
        saveDevice({ deviceId: m.deviceId, token: m.token });
        log('paired as ' + m.deviceId.slice(0, 8) + '...');
      } else {
        log('pair failed: ' + m.reason + (m.attemptsLeft ? ' (' + m.attemptsLeft + ' left)' : ''));
      }
    });
  };

  $('forget').onclick = () => { try { localStorage.removeItem(KEY); } catch (e) { } log('device forgotten'); };

  $('connect').onclick = () => {
    const d = loadDevice();
    if (!d) { log('not paired'); return; }
    if (ws) ws.close();
    $('status').textContent = 'connecting';
    ws = open({ type: 'auth', v: 1, deviceId: d.deviceId, token: d.token }, onMessage);
  };

  $('disconnect').onclick = () => { if (ws) ws.close(1000, 'bye'); };
})();
