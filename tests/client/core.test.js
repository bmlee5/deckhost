// Client state-machine tests: node --test tests/client
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const { ActionTracker, compactCode } = require(path.join(__dirname, '..', '..', 'src', 'DeckHost.Core', 'wwwroot', 'core.js'));

/** Deterministic clock + timers + socket. */
function harness() {
  const h = { time: 0, timers: [], sent: [], open: true, views: {}, nextId: 0 };
  h.tracker = new ActionTracker({
    send: (f) => { if (!h.open) return false; h.sent.push(f); return true; },
    isOpen: () => h.open,
    now: () => h.time,
    hostNow: () => 1700000000000 + h.time,
    setTimer: (fn, ms) => { const t = { fn, at: h.time + ms, done: false }; h.timers.push(t); return t; },
    clearTimer: (t) => { t.done = true; },
    newId: () => 'a' + (++h.nextId),
    render: (key, view) => { h.views[key] = view; }
  });
  h.advance = (ms) => {
    const end = h.time + ms;
    for (;;) {
      const due = h.timers.filter((t) => !t.done && t.at <= end).sort((a, b) => a.at - b.at)[0];
      if (!due) break;
      h.time = due.at;
      due.done = true;
      due.fn();
    }
    h.time = end;
  };
  h.kind = (key) => (h.views[key] || { kind: 'idle' }).kind;
  h.label = (key) => (h.views[key] || {}).label;
  h.result = (frame, extra) => h.tracker.onResult(Object.assign({ type: 'result', actionId: frame.actionId, ok: true }, extra || {}));
  return h;
}

test('a tap sends one stamped frame and locks the tile until the result', () => {
  const h = harness();
  h.tracker.onSnapshot('boot1');
  assert.equal(h.tracker.tap('t1', 'media.next'), 'sent');
  assert.equal(h.sent.length, 1);
  assert.equal(h.sent[0].id, 'media.next');
  assert.equal(h.sent[0].t, 1700000000000);
  assert.equal(h.kind('t1'), 'pending');
  assert.equal(h.tracker.tap('t1', 'media.next'), 'locked');
  assert.equal(h.sent.length, 1);

  h.tracker.onAck(h.sent[0].actionId);
  h.advance(1000);
  assert.equal(h.kind('t1'), 'pending');           // ack arrived; result may take up to 5s
  h.result(h.sent[0]);
  assert.equal(h.kind('t1'), 'idle');
});

test('tap while the socket is closed shows NOT SENT and sends nothing', () => {
  const h = harness();
  h.open = false;
  assert.equal(h.tracker.tap('t1', 'mic.toggle'), 'notSent');
  assert.equal(h.label('t1'), 'NOT SENT');
  assert.equal(h.sent.length, 0);
  h.advance(1500);
  assert.equal(h.kind('t1'), 'idle');
});

test('missing ack within 400ms turns the tile amber CHECK PC', () => {
  const h = harness();
  h.tracker.tap('t1', 'mic.toggle');
  h.advance(399);
  assert.equal(h.kind('t1'), 'pending');
  h.advance(1);
  assert.equal(h.kind('t1'), 'checkPc');
  assert.equal(h.label('t1'), 'CHECK PC');
});

test('missing result within 5s turns the tile CHECK PC; a late result still resolves it', () => {
  const h = harness();
  h.tracker.tap('t1', 'app.code');
  h.tracker.onAck(h.sent[0].actionId);
  h.advance(5000);
  assert.equal(h.kind('t1'), 'checkPc');
  h.result(h.sent[0]);
  assert.equal(h.kind('t1'), 'idle');
});

test('500ms USB blip: in-flight tap becomes CHECK PC, resolves from the ring buffer, never re-sent', () => {
  const h = harness();
  h.tracker.onSnapshot('boot1');
  h.tracker.tap('t1', 'app.code');
  const frame = h.sent[0];

  h.open = false;                       // cable wiggle
  h.tracker.onClose();
  assert.equal(h.kind('t1'), 'checkPc');
  assert.equal(h.tracker.tap('t2', 'media.next'), 'notSent');   // taps during the blip are not queued
  h.advance(500);
  h.open = true;                        // reconnected, same host boot

  const ask = h.tracker.onSnapshot('boot1');
  assert.deepEqual(ask, [frame.actionId]);
  const again = h.tracker.onQueryResult({
    type: 'queryResult', bootId: 'boot1',
    items: [{ actionId: frame.actionId, status: 'done', result: { type: 'result', actionId: frame.actionId, ok: true } }]
  });
  assert.deepEqual(again, []);
  assert.equal(h.kind('t1'), 'idle');
  assert.equal(h.sent.length, 1, 'nothing was ever sent twice');
});

test('host restarted (bootId changed): CHECK PC stays amber and the next tap only dismisses', () => {
  const h = harness();
  h.tracker.onSnapshot('boot1');
  h.tracker.tap('t1', 'app.code');
  h.tracker.onClose();

  assert.deepEqual(h.tracker.onSnapshot('boot2'), []);
  assert.equal(h.kind('t1'), 'checkPc');
  assert.equal(h.tracker.tap('t1', 'app.code'), 'dismissed');
  assert.equal(h.kind('t1'), 'idle');
  assert.equal(h.sent.length, 1);
  assert.equal(h.tracker.tap('t1', 'app.code'), 'sent');       // a fresh, deliberate tap fires again
});

test('query says unknown or pending: unknown stays amber, pending is asked again', () => {
  const h = harness();
  h.tracker.onSnapshot('b');
  h.tracker.tap('t1', 'x.one');
  h.tracker.tap('t2', 'x.two');
  h.tracker.onClose();
  const ask = h.tracker.onSnapshot('b');
  assert.equal(ask.length, 2);
  const again = h.tracker.onQueryResult({ bootId: 'b', items: [
    { actionId: ask[0], status: 'unknown' },
    { actionId: ask[1], status: 'pending' }
  ] });
  assert.deepEqual(again, [ask[1]]);
  assert.equal(h.kind('t1'), 'checkPc');
  assert.equal(h.kind('t2'), 'checkPc');
});

test('a query answer from another boot is ignored', () => {
  const h = harness();
  h.tracker.onSnapshot('b1');
  h.tracker.tap('t1', 'x');
  h.tracker.onClose();
  h.tracker.onSnapshot('b1');
  h.tracker.onQueryResult({ bootId: 'b0', items: [{ actionId: h.sent[0].actionId, status: 'done', result: { actionId: h.sent[0].actionId, ok: true } }] });
  assert.equal(h.kind('t1'), 'checkPc');
});

test('TAP AGAIN only after the host nonce, needs 200ms, carries the nonce, auto-cancels at 3s', () => {
  const h = harness();
  h.tracker.tap('lock', 'power.lock');
  assert.equal(h.kind('lock'), 'pending');                    // no optimistic TAP AGAIN
  h.result(h.sent[0], { ok: false, code: 'CONFIRM_REQUIRED', confirmNonce: 'n1', confirmExpiresInMs: 3000 });
  assert.equal(h.label('lock'), 'TAP AGAIN');

  h.advance(150);
  assert.equal(h.tracker.tap('lock', 'power.lock'), 'tooFast');
  assert.equal(h.sent.length, 1);
  h.advance(100);
  assert.equal(h.tracker.tap('lock', 'power.lock'), 'sent');
  assert.equal(h.sent[1].confirmNonce, 'n1');

  // A new prompt that is ignored expires back to idle.
  h.result(h.sent[1], { ok: false, code: 'CONFIRM_REQUIRED', confirmNonce: 'n2', confirmExpiresInMs: 3000 });
  h.advance(3000);
  assert.equal(h.kind('lock'), 'idle');
  h.tracker.tap('lock', 'power.lock');
  assert.equal(h.sent[2].confirmNonce, undefined);
});

test('confirmation is dropped if the socket closes', () => {
  const h = harness();
  h.tracker.tap('lock', 'power.lock');
  h.result(h.sent[0], { ok: false, code: 'CONFIRM_REQUIRED', confirmNonce: 'n1' });
  h.tracker.onClose();
  assert.equal(h.kind('lock'), 'idle');
});

test('refusals flash a compact amber label for 1.5s', () => {
  const h = harness();
  for (const [code, label] of [['ADMIN', 'ADMIN'], ['RELEASE_KEYS', 'RELEASE KEYS'], ['CHANGED', 'CHANGED'], ['PC_LOCKED', 'PC LOCKED']]) {
    h.tracker.tap('t', 'hotkey.x');
    h.result(h.sent[h.sent.length - 1], { ok: false, code });
    assert.equal(h.kind('t'), 'flash');
    assert.equal(h.label('t'), label);
    assert.ok(h.label('t').length <= 12);
    h.advance(1500);
    assert.equal(h.kind('t'), 'idle');
  }
});

test('every compact label fits a 12-character tile', () => {
  for (const code of ['ADMIN', 'RELEASE_KEYS', 'FOCUS_CHANGED', 'CHANGED', 'MISSING', 'PC_LOCKED', 'NEEDS_ADMIN',
    'UNSUPPORTED', 'STALE', 'TIMEOUT', 'CONFIRM_INVALID', 'UNKNOWN_ACTION', 'BAD_ARGS', 'ERROR', 'SOMETHING_NEW']) {
    assert.ok(compactCode(code).length <= 12, code);
  }
});

test('a result for a dismissed tile does not resurrect it', () => {
  const h = harness();
  h.tracker.tap('t1', 'x');
  h.tracker.onClose();
  h.tracker.tap('t1', 'x');            // dismiss
  assert.equal(h.tracker.onResult({ actionId: h.sent[0].actionId, ok: false, code: 'ADMIN' }), false);
  assert.equal(h.kind('t1'), 'idle');
});

test('ack and result delivered synchronously inside send() are not lost', () => {
  const h = harness();
  let deliver = null;
  const tracker = new ActionTracker({
    send: (f) => { h.sent.push(f); if (deliver) deliver(f); return true; },
    isOpen: () => true, now: () => h.time, hostNow: () => h.time,
    setTimer: (fn, ms) => { const t = { fn, at: h.time + ms, done: false }; h.timers.push(t); return t; },
    clearTimer: (t) => { t.done = true; }, newId: () => 'x' + (++h.nextId),
    render: (key, view) => { h.views[key] = view; }
  });
  deliver = (f) => { tracker.onAck(f.actionId); tracker.onResult({ actionId: f.actionId, ok: false, code: 'ADMIN' }); };
  tracker.tap('a', 'hotkey.x');
  assert.equal(h.label('a'), 'ADMIN');

  deliver = (f) => tracker.onAck(f.actionId);      // ack only: no false CHECK PC at 400ms
  tracker.tap('b', 'media.next');
  h.advance(1000);
  assert.equal(h.kind('b'), 'pending');
});

test('computePace classifies plenty left, on pace, ahead of pace, and limit reached', () => {
  const { computePace, formatDuration } = require('../../src/DeckHost.Core/wwwroot/core.js');
  const winSec = 18000; // 5h
  const nowMs = 1_700_000_000_000;
  const resetsAt = nowMs + (winSec * 1000) / 2; // 50% elapsed

  const good = computePace(20, resetsAt, winSec, nowMs);
  assert.equal(good.statusKind, 'good');
  assert.equal(good.statusText, 'Plenty left');
  assert.equal(Math.round(good.elapsedPct), 50);

  const onPace = computePace(48, resetsAt, winSec, nowMs);
  assert.equal(onPace.statusKind, 'neutral');
  assert.equal(onPace.statusText, 'On pace');

  const hot = computePace(80, resetsAt, winSec, nowMs);
  assert.equal(hot.statusKind, 'warn');
  assert.match(hot.statusText, /^At this pace: full in /);

  const full = computePace(100, resetsAt, winSec, nowMs);
  assert.equal(full.statusKind, 'warn');
  assert.equal(full.statusText, 'Limit reached');

  assert.equal(formatDuration(45 * 60000), '45 min');
  assert.equal(formatDuration((2 * 60 + 36) * 60000), '2 h 36 min');
  assert.equal(formatDuration((3 * 24 + 4) * 3600000), '3 d 4 h');
});