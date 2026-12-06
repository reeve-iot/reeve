const BUILD_ID = '__BUILD_ID__'
const CACHE_NAME = `reeve-shell-${BUILD_ID}`
const SHELL_URL = '/index.html'

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches
      .open(CACHE_NAME)
      .then((cache) => cache.add(new Request(SHELL_URL, { cache: 'reload' }))),
  )
  self.skipWaiting()
})

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches
      .keys()
      .then((keys) =>
        Promise.all(
          keys.filter((k) => k !== CACHE_NAME).map((k) => caches.delete(k)),
        ),
      )
      .then(() => self.clients.claim()),
  )
})

self.addEventListener('fetch', (event) => {
  const { request } = event
  const url = new URL(request.url)

  if (request.method !== 'GET' || url.origin !== self.location.origin) return

  if (url.pathname.startsWith('/api/') || url.pathname.startsWith('/hubs/')) return

  if (url.pathname.startsWith('/.well-known/')) return

  if (request.mode === 'navigate') {
    event.respondWith(navigate(event))
    return
  }

  if (url.pathname.startsWith('/assets/')) {
    event.respondWith(cacheFirst(event))
  }
})

function storeBestEffort(cache, key, response) {
  return cache.put(key, response).catch((err) => console.warn('Shell cache write failed:', err))
}

async function navigate(event) {
  const { request } = event
  const cache = await caches.open(CACHE_NAME)
  try {
    const networkResponse = await fetch(request, { cache: 'no-cache' })
    if (networkResponse.ok && !networkResponse.redirected) event.waitUntil(storeBestEffort(cache, SHELL_URL, networkResponse.clone()))
    return networkResponse
  } catch {
    const shell = await cache.match(SHELL_URL)
    if (shell) return shell
    return new Response('Offline', { status: 503, statusText: 'Service Unavailable' })
  }
}

async function cacheFirst(event) {
  const { request } = event
  const cache = await caches.open(CACHE_NAME)
  const cached = await cache.match(request)
  if (cached) return cached

  try {
    const networkResponse = await fetch(request)
    if (networkResponse.ok) event.waitUntil(storeBestEffort(cache, request, networkResponse.clone()))
    return networkResponse
  } catch {
    return new Response('Offline', { status: 503, statusText: 'Service Unavailable' })
  }
}
