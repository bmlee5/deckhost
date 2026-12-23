// DeckHost service worker (SPEC §4): ZERO asset caching. It only answers a failed page load (PC asleep,
// cable out, DeckHost not running) with an inline WAITING FOR PC page that reloads itself every 3 seconds.
'use strict';

const WAITING = '<!DOCTYPE html><html lang="en"><head><meta charset="utf-8">' +
  '<meta name="viewport" content="width=device-width, initial-scale=1">' +
  '<meta http-equiv="refresh" content="3"><title>DeckHost</title>' +
  '<style>html,body{margin:0;height:100%;background:#16181c;color:#fff;font-family:system-ui,sans-serif}' +
  'body{display:flex;flex-direction:column;align-items:center;justify-content:center;gap:14px}' +
  'h1{margin:0;font-size:44px;letter-spacing:.08em;color:#ffb300}p{margin:0;font-size:20px;color:#9a9a9a}</style>' +
  '</head><body><h1>WAITING FOR PC</h1><p>Retrying every 3 seconds...</p></body></html>';

self.addEventListener('install', function () { self.skipWaiting(); });
self.addEventListener('activate', function (e) { e.waitUntil(self.clients.claim()); });

self.addEventListener('fetch', function (e) {
  if (e.request.mode !== 'navigate') return;   // everything else goes straight to the network
  e.respondWith(fetch(e.request).catch(function () {
    return new Response(WAITING, {
      status: 503,
      headers: { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store' }
    });
  }));
});
