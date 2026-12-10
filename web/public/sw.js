// Minimálny service worker – umožní inštaláciu portálu ako aplikácie (PWA). Nič neukladá do cache.
self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', (e) => e.waitUntil(self.clients.claim()));
self.addEventListener('fetch', () => {});
