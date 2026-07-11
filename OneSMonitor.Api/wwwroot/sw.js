// OneSMonitor Service Worker (I-4)
// Кэширует статические ресурсы для работы офлайн и ускорения загрузки

const CACHE_NAME = 'onesmonitor-v1';
const STATIC_ASSETS = [
  '/',
  '/index.html',
  '/login.html',
  '/styles.css',
  '/js/app.js',
  '/js/login.js',
  '/fonts/material-symbols-sharp.ttf',
  '/images/logo.png',
  '/images/logo-sm.png',
  '/manifest.json'
];

// Установка: кэшируем статику
self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME).then((cache) => {
      return cache.addAll(STATIC_ASSETS);
    })
  );
  self.skipWaiting();
});

// Активация: удаляем старые кэши
self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys().then((keys) => {
      return Promise.all(
        keys.filter((key) => key !== CACHE_NAME).map((key) => caches.delete(key))
      );
    })
  );
  self.clients.claim();
});

// Перехват запросов: сначала сеть, при ошибке — кэш
self.addEventListener('fetch', (event) => {
  // Не кэшируем API-запросы и SignalR
  if (event.request.url.includes('/api/') || event.request.url.includes('/monitoringHub')) {
    return;
  }

  event.respondWith(
    fetch(event.request)
      .then((response) => {
        // Кэшируем успешные ответы на статические ресурсы
        if (response.ok && event.request.method === 'GET') {
          const clone = response.clone();
          caches.open(CACHE_NAME).then((cache) => cache.put(event.request, clone));
        }
        return response;
      })
      .catch(() => {
        return caches.match(event.request).then((cached) => {
          return cached || new Response('Offline', { status: 503 });
        });
      })
  );
});