// DeckHost icon set: 24x24 SVG glyphs + gradient palette. Built with DOM APIs only (CSP-safe, no innerHTML).
(function (root) {
  'use strict';
  const NS = 'http://www.w3.org/2000/svg';

  const G = {
    mic: 'M12 14a3 3 0 0 0 3-3V5a3 3 0 0 0-6 0v6a3 3 0 0 0 3 3zm5-3a5 5 0 0 1-10 0H5a7 7 0 0 0 6 6.92V21h2v-3.08A7 7 0 0 0 19 11h-2z',
    play: 'M8 5.14v13.72a1 1 0 0 0 1.52.85l10.6-6.86a1 1 0 0 0 0-1.7L9.52 4.29A1 1 0 0 0 8 5.14z',
    pause: 'M7 5h3.5v14H7zM13.5 5H17v14h-3.5z',
    next: 'M5 6.2v11.6a1 1 0 0 0 1.55.83L15 13v5h2.5V6H15v5L6.55 5.37A1 1 0 0 0 5 6.2z',
    prev: 'M19 6.2v11.6a1 1 0 0 1-1.55.83L9 13v5H6.5V6H9v5l8.45-5.63A1 1 0 0 1 19 6.2z',
    lock: 'M17 9h-1V7a4 4 0 0 0-8 0v2H7a2 2 0 0 0-2 2v9a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2v-9a2 2 0 0 0-2-2zm-7-2a2 2 0 0 1 4 0v2h-4zm2 11a2 2 0 1 1 0-4 2 2 0 0 1 0 4z',
    moon: 'M12.4 2.05A10 10 0 1 0 21.95 11.6 7.5 7.5 0 0 1 12.4 2.05z',
    display: 'M3 4h18a1 1 0 0 1 1 1v11a1 1 0 0 1-1 1h-7v2h3v2H7v-2h3v-2H3a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1zm1 2v9h16V6z',
    timer: 'M9 1h6v2H9zm10.03 6.39 1.42-1.42-1.42-1.41-1.42 1.42A9 9 0 1 0 19.03 7.39zM12 20a7 7 0 1 1 0-14 7 7 0 0 1 0 14zm1-11h-2v5.5l4.2 2.5 1-1.6-3.2-1.9z',
    refresh: 'M17.65 6.35A8 8 0 1 0 19.73 14h-2.08A6 6 0 1 1 12 6c1.66 0 3.14.69 4.22 1.78L13 11h7V4z',
    skip: 'M4 6.2v11.6a1 1 0 0 0 1.55.83L13 13.6v4.2a1 1 0 0 0 1.55.83l8.4-5.8a1 1 0 0 0 0-1.66l-8.4-5.8A1 1 0 0 0 13 6.2v4.2L5.55 5.37A1 1 0 0 0 4 6.2z',
    pin: 'M14.5 2.5l7 7-2.12.7-3.53 3.54.7 4.24-1.41 1.41-4.25-4.24L5.4 20.6 3.4 20.6l0-2 5.5-5.49-4.24-4.25L6.07 7.45l4.24.7 3.54-3.53z',
    cloud: 'M19.35 10.04A7.49 7.49 0 0 0 12 4a7.5 7.5 0 0 0-6.65 4.04A6 6 0 0 0 6 20h13a5 5 0 0 0 .35-9.96z',
    sun: 'M12 7a5 5 0 1 0 0 10 5 5 0 0 0 0-10zM11 1h2v3h-2zm0 19h2v3h-2zM1 11h3v2H1zm19 0h3v2h-3zM4.22 5.64l1.42-1.42 2.12 2.12-1.42 1.42zm12.02 12.02 1.42-1.42 2.12 2.12-1.42 1.42zM4.22 18.36l2.12-2.12 1.42 1.42-2.12 2.12zM16.24 6.34l2.12-2.12 1.42 1.42-2.12 2.12z',
    rain: 'M19.35 8.04A7.49 7.49 0 0 0 12 2a7.5 7.5 0 0 0-6.65 4.04A6 6 0 0 0 6 18h13a5 5 0 0 0 .35-9.96zM7 19.5l1.5 1-1.5 2.5-1.5-1zm5 0 1.5 1L12 23l-1.5-1zm5 0 1.5 1-1.5 2.5-1.5-1z',
    snow: 'M19.35 8.04A7.49 7.49 0 0 0 12 2a7.5 7.5 0 0 0-6.65 4.04A6 6 0 0 0 6 18h13a5 5 0 0 0 .35-9.96zM7 19a1.5 1.5 0 1 1 0 3 1.5 1.5 0 0 1 0-3zm5 0a1.5 1.5 0 1 1 0 3 1.5 1.5 0 0 1 0-3zm5 0a1.5 1.5 0 1 1 0 3 1.5 1.5 0 0 1 0-3z',
    storm: 'M19.35 8.04A7.49 7.49 0 0 0 12 2a7.5 7.5 0 0 0-6.65 4.04A6 6 0 0 0 6 18h3.5l2.5-4h3l-1.6 3H16l-4.5 6.5L12.3 19H10l1.7-1H19a5 5 0 0 0 .35-9.96z',
    folder: 'M10 4H4a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-8z',
    folderOpen: 'M20 6h-8l-2-2H4c-1.1 0-2 .9-2 2v12c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V8c0-1.1-.9-2-2-2zm0 12H4V8h16v10z',
    globe: 'M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm6.93 6h-2.95a15.65 15.65 0 0 0-1.38-3.56A8.03 8.03 0 0 1 18.93 8zM12 4.04c.83 1.2 1.48 2.53 1.91 3.96h-3.82c.43-1.43 1.08-2.76 1.91-3.96zM4.26 14a8.2 8.2 0 0 1 0-4h3.38a16.5 16.5 0 0 0 0 4zm.82 2h2.95c.32 1.25.78 2.45 1.38 3.56A7.99 7.99 0 0 1 5.08 16zm2.95-8H5.08a7.99 7.99 0 0 1 4.33-3.56A15.65 15.65 0 0 0 8.03 8zM12 19.96c-.83-1.2-1.48-2.53-1.91-3.96h3.82c-.43 1.43-1.08 2.76-1.91 3.96zM14.34 14H9.66a14.7 14.7 0 0 1 0-4h4.68a14.7 14.7 0 0 1 0 4zm.25 5.56c.6-1.11 1.06-2.31 1.38-3.56h2.95a8.03 8.03 0 0 1-4.33 3.56zM16.36 14a16.5 16.5 0 0 0 0-4h3.38a8.2 8.2 0 0 1 0 4z',
    keyboard: 'M20 5H4a2 2 0 0 0-2 2v10a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2V7a2 2 0 0 0-2-2zm-9 3h2v2h-2zm0 3h2v2h-2zM8 8h2v2H8zm0 3h2v2H8zm-1 2H5v-2h2zm0-3H5V8h2zm9 7H8v-2h8zm0-4h-2v-2h2zm0-3h-2V8h2zm3 3h-2v-2h2zm0-3h-2V8h2z',
    text: 'M16 2H8a2 2 0 0 0-2 2v1H5a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2V7a2 2 0 0 0-2-2h-1V4a2 2 0 0 0-2-2zM8 4h8v3H8zm0 8h8v2H8zm0 4h6v2H8z',
    apps: 'M4 4h7v7H4zm9 0h7v7h-7zM4 13h7v7H4zm9 0h7v7h-7z',
    speaker: 'M3 9v6h4l5 5V4L7 9zm13.5 3A4.5 4.5 0 0 0 14 7.97v8.05A4.48 4.48 0 0 0 16.5 12zM14 3.23v2.06a7 7 0 0 1 0 13.42v2.06a9 9 0 0 0 0-17.54z',
    speakerOff: 'M3 9v6h4l5 5V4L7 9zm13.59 3L14 9.41 15.41 8 18 10.59 20.59 8 22 9.41 19.41 12 22 14.59 20.59 16 18 13.41 15.41 16 14 14.59z',
    minus: 'M5 11h14v2H5z',
    plus: 'M11 5h2v6h6v2h-6v6h-2v-6H5v-2h6z',
    bolt: 'M13 2 4 14h6l-1 8 9-12h-6z',
    snapLeft: 'M3 4h18a1 1 0 0 1 1 1v14a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1zm1 2v12h7V6H4zm9 0v12h7V6h-7zM5 7h5v10H5z',
    snapRight: 'M3 4h18a1 1 0 0 1 1 1v14a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1zm1 2v12h7V6H4zm9 0v12h7V6h-7zm1 1h5v10h-5z',
    maximize: 'M4 4h16a1 1 0 0 1 1 1v14a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1zm2 4v10h12V8H6z',
    monitor: 'M2 5a1 1 0 0 1 1-1h8a1 1 0 0 1 1 1v6a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1V5zm10 4a1 1 0 0 1 1-1h8a1 1 0 0 1 1 1v6a1 1 0 0 1-1 1h-8a1 1 0 0 1-1-1V9zm-6 9h4v2H6zm10 0h4v2h-4z',
    desktopPrev: 'M3 4h18a1 1 0 0 1 1 1v11a1 1 0 0 1-1 1h-7v2h3v2H7v-2h3v-2H3a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1zm1 2v9h16V6zm8 1.5L8.5 10.5 12 13.5v-2h4v-2h-4v-2z',
    desktopNext: 'M3 4h18a1 1 0 0 1 1 1v11a1 1 0 0 1-1 1h-7v2h3v2H7v-2h3v-2H3a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1zm1 2v9h16V6zm8 1.5v2H8v2h4v2l3.5-3L12 7.5z',
    desktopNew: 'M3 4h18a1 1 0 0 1 1 1v11a1 1 0 0 1-1 1h-7v2h3v2H7v-2h3v-2H3a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1zm1 2v9h16V6zm7 1.5h2v2h2v2h-2v2h-2v-2H9v-2h2v-2z',
    clipboard: 'M16 4h2a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h2a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2zm-6 0v1h4V4h-4zm-2 9h8v2H8v-2zm0-4h8v2H8V9z',
    macro: 'M4 6h4V2H4v4zm6 0h4V2h-4v4zm6 0h4V2h-4v4zM4 14h4v-4H4v4zm6 0h4v-4h-4v4zm6 0h4v-4h-4v4zM8 20l4-4 4 4H8z',
    sparkle: 'M12 2l2.1 6.3L20 10.5l-5.9 2.2L12 19l-2.1-6.3L4 10.5l5.9-2.2L12 2zm7 12l.9 2.6L22.5 17.5l-2.6.9L19 21l-.9-2.6-2.6-.9 2.6-.9L19 14z',
    chart: 'M3 3h2v16h16v2H3V3zm4 11 4-5 4 3 5-7 1.6 1.2-6.2 8.8-4-3-2.8 3.5L7 14z',
    clock: 'M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm1 10.6 4.2 2.5-1 1.7L11 13.7V7h2v5.6z',
    back: 'M20 11H7.8l5.6-5.6L12 4l-8 8 8 8 1.4-1.4L7.8 13H20v-2z',
    palette: 'M12 2a10 10 0 0 0 0 20c1.1 0 2-.9 2-2 0-.5-.2-1-.5-1.3-.3-.4-.5-.8-.5-1.2 0-1.1.9-2 2-2h2.5A4.5 4.5 0 0 0 22 11a9 9 0 0 0-10-9zM7.5 12A1.5 1.5 0 1 1 9 10.5 1.5 1.5 0 0 1 7.5 12zm3-4A1.5 1.5 0 1 1 12 6.5 1.5 1.5 0 0 1 10.5 8zm4 0A1.5 1.5 0 1 1 16 6.5 1.5 1.5 0 0 1 14.5 8zm3 4A1.5 1.5 0 1 1 19 10.5 1.5 1.5 0 0 1 17.5 12z'
  };

  // Icon backgrounds: [from, to] gradient stops.
  const C = {
    green: ['#4cd964', '#1f9d3a'],
    red: ['#ff6961', '#d70015'],
    pink: ['#ff6482', '#d1144a'],
    orange: ['#ffb340', '#f06a00'],
    yellow: ['#ffe066', '#e6a700'],
    blue: ['#5ac8fa', '#0a64d6'],
    indigo: ['#7d7aff', '#3634a3'],
    purple: ['#d17bff', '#8944ab'],
    teal: ['#6ee7d8', '#0f9488'],
    gray: ['#9a9aa2', '#4b4b52'],
    slate: ['#5b6472', '#2c323b']
  };

  const BUILTIN = {
    'mic.toggle': ['mic', 'green'], 'mic.mute': ['mic', 'red'], 'mic.unmute': ['mic', 'green'],
    'media.playPause': ['play', 'pink'], 'media.next': ['next', 'pink'], 'media.prev': ['prev', 'pink'],
    'pomodoro.toggle': ['timer', 'orange'], 'pomodoro.reset': ['refresh', 'orange'], 'pomodoro.skip': ['skip', 'orange'],
    'power.lock': ['lock', 'red'], 'power.sleep': ['moon', 'indigo'], 'power.displayOff': ['display', 'blue'],
    'profile.lock': ['pin', 'purple'], 'profile.open': ['folderOpen', 'purple'], 'profile.back': ['back', 'purple'],
    'profile.select': ['folderOpen', 'purple'],
    'weather.refresh': ['cloud', 'blue'], 'debug.echo': ['apps', 'gray'],
    'window.snapLeft': ['snapLeft', 'teal'], 'window.snapRight': ['snapRight', 'teal'],
    'window.maximize': ['maximize', 'blue'], 'window.nextMonitor': ['monitor', 'indigo'],
    'desktop.prev': ['desktopPrev', 'teal'], 'desktop.next': ['desktopNext', 'teal'], 'desktop.new': ['desktopNew', 'blue'],
    'clipboard.clear': ['clipboard', 'slate'],
    'ai.status': ['sparkle', 'orange'],
    'market.refresh': ['chart', 'green'],
    'system.taskManager': ['chart', 'blue']
  };
  const KIND = {
    folder: ['folder', 'blue'], url: ['globe', 'teal'], hotkey: ['keyboard', 'slate'],
    snippet: ['text', 'yellow'], app: ['apps', 'gray'], macro: ['macro', 'purple']
  };
  const URL_COLORS = ['teal', 'blue', 'indigo', 'purple', 'pink', 'orange', 'green'];

  function glyph(name, cls) {
    const svg = document.createElementNS(NS, 'svg');
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('aria-hidden', 'true');
    svg.setAttribute('class', cls || 'glyph');
    const path = document.createElementNS(NS, 'path');
    path.setAttribute('d', G[name] || G.apps);
    svg.appendChild(path);
    return svg;
  }

  function setGlyph(svg, name) {
    const path = svg.firstChild;
    const d = G[name] || G.apps;
    if (path && path.getAttribute('d') !== d) path.setAttribute('d', d);
  }

  function hash(s) {
    let h = 0;
    for (let i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) | 0;
    return Math.abs(h);
  }

  /** [glyph, color] for an action id. */
  function styleFor(id) {
    if (BUILTIN[id]) return BUILTIN[id];
    const kind = String(id || '').split('.')[0];
    if (kind === 'url') return ['globe', URL_COLORS[hash(id) % URL_COLORS.length]];
    return KIND[kind] || ['apps', 'gray'];
  }

  function gradient(color) {
    const c = C[color] || C.gray;
    return 'linear-gradient(160deg, ' + c[0] + ', ' + c[1] + ')';
  }

  /** Weather glyph from a WMO code. */
  function weatherGlyph(code, isDay) {
    if (code === 0 || code === 1) return isDay === false ? 'moon' : 'sun';
    if (code >= 95) return 'storm';
    if ((code >= 71 && code <= 77) || code === 85 || code === 86) return 'snow';
    if ((code >= 51 && code <= 67) || (code >= 80 && code <= 82)) return 'rain';
    return 'cloud';
  }

  root.DeckIcons = {
    glyph: glyph,
    setGlyph: setGlyph,
    styleFor: styleFor,
    gradient: gradient,
    weatherGlyph: weatherGlyph,
    GLYPH_NAMES: Object.keys(G),
    COLOR_NAMES: Object.keys(C)
  };
})(this);
