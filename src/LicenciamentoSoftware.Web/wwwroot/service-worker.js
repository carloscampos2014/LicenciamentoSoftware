// Service Worker do LicenseManager PWA
// Estratégia: cache-first só para assets estáticos do Blazor WASM.
// Chamada de API nunca entra no cache: as rotas da API do portal
// (financeiro/*, licencas/* etc.) dividem caminho com as páginas
// Blazor e se distinguem pelo header Authorization. Cachear uma
// resposta dessas já serviu o HTML da página no lugar do JSON
// (menu Financeiro sumindo, 29/12/2026).
// v2: purga o cache v1, que pode conter respostas de API.

const CACHE_NAME = 'licensemanager-v2';

// Prefixos que são sempre API/BFF, mesmo sem Authorization
// (login, refresh, validação pública, health).
const PREFIXOS_API = ['/api/', '/auth/', '/bff/', '/validacao/'];

// Só estes caminhos/extensões são asset estático cacheável.
const PREFIXOS_ESTATICOS = ['/_framework/', '/css/', '/js/'];
const EXTENSOES_ESTATICAS = [
  '.css', '.js', '.json', '.webmanifest', '.html',
  '.png', '.jpg', '.jpeg', '.svg', '.ico', '.woff', '.woff2',
  '.dll', '.wasm', '.dat', '.blat',
];

function ehAssetEstatico(pathname) {
  if (PREFIXOS_ESTATICOS.some(prefixo => pathname.startsWith(prefixo))) {
    return true;
  }
  return EXTENSOES_ESTATICAS.some(extensao => pathname.endsWith(extensao));
}

// Assets que sempre ficam em cache (shell do app)
const SHELL_ASSETS = [
  '/',
  '/index.html',
  '/css/app.css',
  '/css/bootstrap.min.css',
  '/js/bootstrap.bundle.min.js',
  '/manifest.webmanifest',
  '/icon-192.png',
  '/icon-512.png',
  '/favicon.png',
];

// Instalar: pré-cachear o shell
self.addEventListener('install', event => {
  event.waitUntil(
    caches.open(CACHE_NAME).then(cache => cache.addAll(SHELL_ASSETS))
  );
  self.skipWaiting();
});

// Ativar: remover caches antigos
self.addEventListener('activate', event => {
  event.waitUntil(
    caches.keys().then(keys =>
      Promise.all(
        keys
          .filter(key => key !== CACHE_NAME)
          .map(key => caches.delete(key))
      )
    )
  );
  self.clients.claim();
});

// Fetch: estratégias por tipo de request
self.addEventListener('fetch', event => {
  const url = new URL(event.request.url);

  // Só GET da mesma origem pode ser cacheado; o resto passa direto.
  if (event.request.method !== 'GET' || url.origin !== self.location.origin) {
    return;
  }

  // Chamada de API — sempre rede, sem ler nem gravar cache.
  // Authorization distingue a chamada da navegação de mesmo caminho;
  // os prefixos cobrem as rotas públicas de API/BFF.
  if (event.request.headers.has('Authorization') ||
      url.pathname === '/health' ||
      PREFIXOS_API.some(prefixo => url.pathname.startsWith(prefixo))) {
    return; // deixa passar normalmente
  }

  // Navegação e demais rotas do portal: rede, sem cache, com o
  // index.html em cache como reserva offline para o roteamento SPA.
  if (!ehAssetEstatico(url.pathname) && url.pathname !== '/') {
    if (event.request.mode === 'navigate') {
      event.respondWith(
        fetch(event.request).catch(() => caches.match('/index.html'))
      );
    }
    return;
  }

  // Asset estático — cache-first com fallback para rede.
  event.respondWith(
    caches.match(event.request).then(cached => {
      if (cached) return cached;

      return fetch(event.request).then(response => {
        if (response.ok) {
          const clone = response.clone();
          caches.open(CACHE_NAME).then(cache => cache.put(event.request, clone));
        }
        return response;
      }).catch(() => {
        if (event.request.mode === 'navigate') {
          return caches.match('/index.html');
        }
      });
    })
  );
});
