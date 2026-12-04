self.addEventListener("install", e => e.waitUntil(caches.open("probe").then(c => c.put("/sw/offline-only", new Response("served from the worker's cache"))).then(() => self.skipWaiting())));
self.addEventListener("activate", e => e.waitUntil(self.clients.claim()));
self.addEventListener("fetch", e => {
  const url = new URL(e.request.url);
  if (url.pathname === "/sw/hello") e.respondWith(new Response("from the service worker"));
  else if (url.pathname === "/sw/offline-only") e.respondWith(caches.match(e.request));
});
