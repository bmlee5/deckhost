// DeckHost client core (SPEC §4): per-tile action state machine, no DOM. ES2017, zero build.
// Loaded by the tablet page as a plain script (window.DeckCore) and by Node tests (module.exports).
(function (root, factory) {
  'use strict';
  if (typeof module === 'object' && module.exports) module.exports = factory();
  else root.DeckCore = factory();
})(this, function () {
  'use strict';

  const ACK_TIMEOUT_MS = 400;
  const RESULT_TIMEOUT_MS = 5000;
  const FLASH_MS = 1500;
  const CONFIRM_MIN_GAP_MS = 200;
  const CONFIRM_DEFAULT_MS = 3000;

  // Compact, ≤12-char tile labels for host result codes.
  const CODE_LABELS = {
    ADMIN: 'ADMIN',
    RELEASE_KEYS: 'RELEASE KEYS',
    FOCUS_CHANGED: 'FOCUS MOVED',
    CHANGED: 'CHANGED',
    MISSING: 'MISSING',
    PC_LOCKED: 'PC LOCKED',
    NEEDS_ADMIN: 'NEEDS ADMIN',
    UNSUPPORTED: 'UNAVAILABLE',
    STALE: 'RETRY',
    TIMEOUT: 'CHECK PC',
    CONFIRM_INVALID: 'EXPIRED',
    CONFIRM_TOO_FAST: 'TAP AGAIN',
    UNKNOWN_ACTION: 'MISSING',
    BAD_ARGS: 'ERROR',
    ERROR: 'ERROR'
  };

  function compactCode(code) {
    return CODE_LABELS[code] || 'ERROR';
  }

  /**
   * Tracks every tile's action lifecycle.
   * opts: send(frame) -> bool, isOpen() -> bool, now() -> ms (monotonic), hostNow() -> host ms,
   *       setTimer(fn, ms) -> handle, clearTimer(handle), newId() -> string, render(key, view)
   * view: { kind: 'idle'|'pending'|'confirm'|'notSent'|'checkPc'|'flash', label: string|null }
   */
  function ActionTracker(opts) {
    this.o = opts;
    this.tiles = {};      // key -> tile record
    this.inflight = {};   // frame actionId -> { key, id, bootId, confirm }
    this.bootId = null;
  }

  ActionTracker.prototype.tile = function (key) {
    let t = this.tiles[key];
    if (!t) {
      t = { kind: 'idle', label: null, actionId: null, ackTimer: null, resultTimer: null, flashTimer: null, confirm: null };
      this.tiles[key] = t;
    }
    return t;
  };

  ActionTracker.prototype.view = function (key) {
    const t = this.tiles[key];
    return t ? { kind: t.kind, label: t.label } : { kind: 'idle', label: null };
  };

  ActionTracker.prototype.set = function (key, kind, label) {
    const t = this.tile(key);
    t.kind = kind;
    t.label = label;
    this.o.render(key, { kind: kind, label: label });
  };

  ActionTracker.prototype.clearTimers = function (t) {
    const o = this.o;
    if (t.ackTimer) { o.clearTimer(t.ackTimer); t.ackTimer = null; }
    if (t.resultTimer) { o.clearTimer(t.resultTimer); t.resultTimer = null; }
    if (t.flashTimer) { o.clearTimer(t.flashTimer); t.flashTimer = null; }
    if (t.confirm && t.confirm.timer) { o.clearTimer(t.confirm.timer); t.confirm.timer = null; }
  };

  ActionTracker.prototype.flash = function (key, kind, label) {
    const self = this;
    const t = this.tile(key);
    this.clearTimers(t);
    t.confirm = null;
    t.actionId = null;
    this.set(key, kind, label);
    t.flashTimer = this.o.setTimer(function () {
      t.flashTimer = null;
      if (t.kind === kind) self.set(key, 'idle', null);
    }, FLASH_MS);
  };

  ActionTracker.prototype.idle = function (key) {
    const t = this.tile(key);
    this.clearTimers(t);
    t.confirm = null;
    t.actionId = null;
    this.set(key, 'idle', null);
  };

  /** A finger lifted inside a tile. Returns what happened, for tests and logging. */
  ActionTracker.prototype.tap = function (key, id, args) {
    const o = this.o;
    const self = this;
    const t = this.tile(key);

    if (t.kind === 'pending') return 'locked';
    if (t.kind === 'checkPc') {           // outcome unknown: never re-fire on the same tap
      this.forget(t.actionId);
      this.idle(key);
      return 'dismissed';
    }
    let confirm = null;
    if (t.kind === 'confirm' && t.confirm && t.confirm.id === id) {
      if (o.now() - t.confirm.shownAt < CONFIRM_MIN_GAP_MS) return 'tooFast';
      confirm = t.confirm;
    }

    if (!o.isOpen()) {
      this.flash(key, 'notSent', 'NOT SENT');
      return 'notSent';
    }

    const frame = { type: 'action', actionId: o.newId(), id: id, t: Math.round(o.hostNow()) };
    if (args !== undefined && args !== null) frame.args = args;
    if (confirm) frame.confirmNonce = confirm.nonce;

    this.clearTimers(t);
    t.confirm = null;
    // Register before sending: the ack/result may be delivered before send() returns.
    t.actionId = frame.actionId;
    const record = { key: key, id: id, bootId: this.bootId, confirm: confirm, acked: false };
    this.inflight[frame.actionId] = record;
    this.set(key, 'pending', null);
    if (!o.send(frame)) {
      this.forget(frame.actionId);
      this.flash(key, 'notSent', 'NOT SENT');
      return 'notSent';
    }
    if (t.actionId !== frame.actionId || t.kind !== 'pending') return 'sent';   // already resolved
    if (!record.acked) {
      t.ackTimer = o.setTimer(function () {
        t.ackTimer = null;
        if (t.actionId === frame.actionId && t.kind === 'pending') self.checkPc(key);
      }, ACK_TIMEOUT_MS);
    }
    t.resultTimer = o.setTimer(function () {
      t.resultTimer = null;
      if (t.actionId === frame.actionId && t.kind === 'pending') self.checkPc(key);
    }, RESULT_TIMEOUT_MS);
    return 'sent';
  };

  ActionTracker.prototype.checkPc = function (key) {
    const t = this.tile(key);
    this.clearTimers(t);
    this.set(key, 'checkPc', 'CHECK PC');
  };

  ActionTracker.prototype.forget = function (actionId) {
    if (actionId) delete this.inflight[actionId];
  };

  ActionTracker.prototype.onAck = function (actionId) {
    const f = this.inflight[actionId];
    if (!f) return;
    f.acked = true;
    const t = this.tile(f.key);
    if (t.actionId === actionId && t.ackTimer) { this.o.clearTimer(t.ackTimer); t.ackTimer = null; }
  };

  /** A result frame, or a resolved queryResult item, for an action this client sent. */
  ActionTracker.prototype.onResult = function (m) {
    const f = this.inflight[m.actionId];
    if (!f) return false;
    delete this.inflight[m.actionId];
    const t = this.tile(f.key);
    if (t.actionId !== m.actionId) return false;  // tile moved on (dismissed, re-tapped)
    this.clearTimers(t);
    t.actionId = null;

    if (m.ok) { this.set(f.key, 'idle', null); return true; }

    const self = this;
    const key = f.key;
    if (m.code === 'CONFIRM_REQUIRED' && m.confirmNonce) {
      t.confirm = { id: f.id, nonce: m.confirmNonce, shownAt: this.o.now(), timer: null };
      this.set(key, 'confirm', 'TAP AGAIN');
      t.confirm.timer = this.o.setTimer(function () {
        if (t.kind === 'confirm') { t.confirm = null; self.set(key, 'idle', null); }
      }, m.confirmExpiresInMs || CONFIRM_DEFAULT_MS);
      return true;
    }
    if (m.code === 'CONFIRM_TOO_FAST' && f.confirm) {
      // The host keeps the nonce valid; show TAP AGAIN again for whatever lifetime is left.
      t.confirm = { id: f.id, nonce: f.confirm.nonce, shownAt: this.o.now(), timer: null };
      this.set(key, 'confirm', 'TAP AGAIN');
      t.confirm.timer = this.o.setTimer(function () {
        if (t.kind === 'confirm') { t.confirm = null; self.set(key, 'idle', null); }
      }, CONFIRM_DEFAULT_MS);
      return true;
    }
    this.flash(key, 'flash', compactCode(m.code));
    return true;
  };

  /** Socket closed: anything in flight has an unknown outcome. Open confirmations are dropped. */
  ActionTracker.prototype.onClose = function () {
    const keys = Object.keys(this.tiles);
    for (let i = 0; i < keys.length; i++) {
      const t = this.tiles[keys[i]];
      if (t.kind === 'pending') this.checkPc(keys[i]);
      else if (t.kind === 'confirm') this.idle(keys[i]);
    }
  };

  /**
   * New snapshot. Returns the actionIds worth asking the host about: only CHECK PC tiles sent during this
   * same host boot can be resolved by its ring buffer. After a restart they stay amber (next tap dismisses).
   */
  ActionTracker.prototype.onSnapshot = function (bootId) {
    this.bootId = bootId;
    const ids = [];
    const keys = Object.keys(this.inflight);
    for (let i = 0; i < keys.length; i++) {
      const f = this.inflight[keys[i]];
      const t = this.tiles[f.key];
      if (!t || t.actionId !== keys[i] || t.kind !== 'checkPc') continue;
      if (f.bootId !== null && f.bootId === bootId) ids.push(keys[i]);
    }
    return ids.slice(0, 20);
  };

  /** Returns actionIds still pending on the host (ask again shortly). */
  ActionTracker.prototype.onQueryResult = function (m) {
    if (m.bootId !== this.bootId) return [];
    const again = [];
    const items = m.items || [];
    for (let i = 0; i < items.length; i++) {
      const it = items[i];
      if (it.status === 'done' && it.result) this.onResult(it.result);
      else if (it.status === 'pending') again.push(it.actionId);
      // unknown: stays CHECK PC; the next tap only dismisses it
    }
    return again;
  };

  function formatDuration(ms) {
    const totalMin = Math.max(0, Math.round(ms / 60000));
    if (totalMin < 60) return totalMin + ' min';
    const totalHours = Math.floor(totalMin / 60);
    const remMin = totalMin % 60;
    if (totalHours < 24) return remMin > 0 ? totalHours + ' h ' + remMin + ' min' : totalHours + ' h';
    const days = Math.floor(totalHours / 24);
    const remH = totalHours % 24;
    return remH > 0 ? days + ' d ' + remH + ' h' : days + ' d';
  }

  function formatReset(resetsAtMs, tzOffsetMin, nowMs) {
    if (!resetsAtMs || resetsAtMs <= 0) return '';
    const days = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];
    const off = typeof tzOffsetMin === 'number' ? tzOffsetMin : 0;
    const d = new Date(resetsAtMs + off * 60000);
    const hh = (d.getUTCHours() < 10 ? '0' : '') + d.getUTCHours();
    const mm = (d.getUTCMinutes() < 10 ? '0' : '') + d.getUTCMinutes();
    const stamp = days[d.getUTCDay()] + ' ' + hh + ':' + mm;
    const leftMs = resetsAtMs - nowMs;
    if (leftMs <= 0) return stamp + ' \u00B7 resetting';
    return stamp + ' \u00B7 in ' + formatDuration(leftMs);
  }

  function formatAgo(updatedAtMs, nowMs) {
    if (!updatedAtMs || updatedAtMs <= 0) return '';
    const sec = Math.max(0, Math.floor((nowMs - updatedAtMs) / 1000));
    if (sec < 60) return 'just now';
    const min = Math.floor(sec / 60);
    if (min < 60) return min + ' min ago';
    const hr = Math.floor(min / 60);
    return hr + ' h ago';
  }

  /**
   * Computes elapsed fraction of a rolling quota window and a pace verdict.
   * Returns { elapsedPct: number|null, remainingMs: number, statusKind: 'good'|'neutral'|'warn', statusText: string }.
   */
  function computePace(usedPct, resetsAtMs, windowSec, nowMs) {
    const used = Math.max(0, Math.min(100, Number(usedPct) || 0));
    const winMs = (Number(windowSec) || 0) * 1000;
    if (!resetsAtMs || resetsAtMs <= 0 || winMs <= 0) {
      return {
        elapsedPct: null,
        remainingMs: 0,
        statusKind: used >= 90 ? 'warn' : used <= 40 ? 'good' : 'neutral',
        statusText: used >= 100 ? 'Limit reached' : (Math.round(100 - used) + '% remaining')
      };
    }
    const remainingMs = Math.max(0, resetsAtMs - nowMs);
    const elapsedMs = Math.max(0, Math.min(winMs, winMs - remainingMs));
    const elapsedPct = Math.max(0, Math.min(100, (elapsedMs / winMs) * 100));

    if (used >= 100) {
      return { elapsedPct: elapsedPct, remainingMs: remainingMs, statusKind: 'warn', statusText: 'Limit reached' };
    }
    if (elapsedPct < 3 || used <= 1) {
      return { elapsedPct: elapsedPct, remainingMs: remainingMs, statusKind: 'good', statusText: 'Plenty left' };
    }
    const projectedFullMs = ((100 - used) / used) * elapsedMs;
    if (projectedFullMs < remainingMs * 0.9) {
      return {
        elapsedPct: elapsedPct,
        remainingMs: remainingMs,
        statusKind: 'warn',
        statusText: 'At this pace: full in ' + formatDuration(projectedFullMs)
      };
    }
    if (used <= elapsedPct * 0.85) {
      return { elapsedPct: elapsedPct, remainingMs: remainingMs, statusKind: 'good', statusText: 'Plenty left' };
    }
    return { elapsedPct: elapsedPct, remainingMs: remainingMs, statusKind: 'neutral', statusText: 'On pace' };
  }

  return {
    ActionTracker: ActionTracker,
    compactCode: compactCode,
    computePace: computePace,
    formatDuration: formatDuration,
    formatReset: formatReset,
    formatAgo: formatAgo,
    ACK_TIMEOUT_MS: ACK_TIMEOUT_MS,
    RESULT_TIMEOUT_MS: RESULT_TIMEOUT_MS,
    FLASH_MS: FLASH_MS,
    CONFIRM_MIN_GAP_MS: CONFIRM_MIN_GAP_MS
  };
});
