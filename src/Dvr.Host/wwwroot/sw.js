// The DVR used to install itself as an app. This removes that old background script and its saved
// copies from browsers that still have it, so they always get the current pages.
self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', event => {
  event.waitUntil(caches.keys().then(keys => Promise.all(keys.map(key => caches.delete(key))))
    .then(() => self.registration.unregister()));
});
