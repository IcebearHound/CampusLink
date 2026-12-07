const cacheName = "__CACHE__";
const files = "__FILES__";
const urls = files.map(path => new URL(path, self.location).href);
self.addEventListener("install", event => event.waitUntil(caches.open(cacheName).then(cache => cache.addAll(urls))));
self.addEventListener("activate", event => event.waitUntil((async () => {
  for (const key of await caches.keys()) if (key.startsWith("campuslink-") && key !== cacheName) await caches.delete(key);
  await self.clients.claim();
})()));
self.addEventListener("fetch", event => {
  if (event.request.method !== "GET") return;
  const url = new URL(event.request.url);
  if (url.origin !== self.location.origin || !url.href.startsWith(self.registration.scope)) return;
  // Stay on the same app shell for a connected session. New workers activate after existing tabs close.
  if (event.request.mode === "navigate" && (url.pathname === new URL(".", self.location).pathname || url.pathname === new URL("index.html", self.location).pathname)) {
    event.respondWith(caches.open(cacheName).then(cache => cache.match(urls[0])).then(saved => saved || fetch(event.request)));
  } else if (urls.includes(url.href)) {
    event.respondWith(caches.open(cacheName).then(cache => cache.match(event.request)).then(saved => saved || fetch(event.request)));
  }
});
