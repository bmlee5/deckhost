// M1 debug client: pair -> connect -> ping -> echo action. Not the tablet UI (that is M4).
(function () {
  'use strict';
  const KEY = 'deckhost.device';
  const $ = (id) => document.getElementById(id);
  let ws = null;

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

  function open(firstFrame, onMessage) {
    const sock = new WebSocket('ws://' + location.host + '/ws');
    sock.onopen = () => sock.send(JSON.stringify(firstFrame));
    sock.onmessage = (e) => onMessage(JSON.parse(e.data), sock);
    sock.onclose = (e) => { log('closed ' + e.code + ' ' + e.reason); if (sock === ws) { $('status').textContent = 'closed'; ws = null; } };
    return sock;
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
    ws = open({ type: 'auth', v: 1, deviceId: d.deviceId, token: d.token }, (m) => {
      if (m.type === 'ping') { $('ping').textContent = new Date(m.tHost).toLocaleTimeString(); return; }
      if (m.type === 'snapshot') $('status').textContent = 'connected (boot ' + m.bootId.slice(0, 8) + ')';
      log(JSON.stringify(m));
    });
  };

  $('disconnect').onclick = () => { if (ws) ws.close(1000, 'bye'); };

  $('echo').onclick = () => {
    if (!ws || ws.readyState !== 1) { log('NOT SENT (socket closed)'); return; }
    const actionId = Math.random().toString(36).slice(2) + Date.now().toString(36);
    ws.send(JSON.stringify({ type: 'action', actionId: actionId, id: 'debug.echo', args: { hello: 'world' } }));
    log('sent ' + actionId);
  };
})();
