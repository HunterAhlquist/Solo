// The local origin the desktop app lives on. Serves the published Blazor
// wwwroot and reverse-proxies API traffic to the configured Solo instance, so
// the client runs exactly as it does in the hosted build: same-origin REST,
// same-origin SignalR, no CORS anywhere. The instance URL can change at
// runtime (settings window); the proxy reads it per-request via getTarget.
const http = require('http');
const fs = require('fs');
const path = require('path');
const httpProxy = require('http-proxy');

// /healthz is included so a curious user can sanity-check connectivity from
// the app's own origin; the client itself never calls it.
const PROXY_PREFIXES = ['/api/', '/hubs/'];
const PROXY_EXACT = ['/healthz'];

// The client shipped inside the app renders the same user-written markdown the
// hosted build does, so the local origin gets the same policy the API sends
// (Solo.Api/SecurityHeaders.cs) — keep the two in step. 'wasm-unsafe-eval' is
// Blazor's WebAssembly runtime; the accounts.google.com entries cover the
// client's sign-in UI, which is loaded even though the shell completes sign-in
// in the system browser.
const CONTENT_SECURITY_POLICY = [
    "default-src 'self'",
    "script-src 'self' 'wasm-unsafe-eval' https://accounts.google.com",
    "style-src 'self' 'unsafe-inline' https://accounts.google.com",
    "img-src 'self' data: https: blob:",
    "font-src 'self' data:",
    // 'self' covers the same-origin SignalR WebSocket (CSP3 resolves it to the
    // page origin's ws/wss); no bare ws:/wss: wildcard to any host.
    "connect-src 'self' https://accounts.google.com",
    "frame-src https://accounts.google.com",
    "worker-src 'self' blob:",
    "frame-ancestors 'none'",
    "base-uri 'self'",
    "form-action 'self'",
    "object-src 'none'",
].join('; ');

const SECURITY_HEADERS = {
    'Content-Security-Policy': CONTENT_SECURITY_POLICY,
    'X-Content-Type-Options': 'nosniff',
    'Referrer-Policy': 'strict-origin-when-cross-origin',
    // Kept in step with the API (Solo.Api/SecurityHeaders.cs). Inert on the
    // localhost origin, but keeps the served shell identical to the hosted one.
    'X-Robots-Tag': 'noindex, nofollow',
    // The client needs none of these powerful features. (No HSTS here on
    // purpose: this origin is plain-HTTP localhost, and an HSTS header for
    // 'localhost' would force every other local dev server on the machine to
    // HTTPS — a footgun with no benefit where there is no TLS to enforce.)
    'Permissions-Policy':
        'accelerometer=(), autoplay=(), camera=(), display-capture=(), ' +
        'encrypted-media=(), geolocation=(), gyroscope=(), magnetometer=(), ' +
        'microphone=(), midi=(), payment=(), usb=()',
};

const MIME = {
    '.html': 'text/html; charset=utf-8',
    '.js': 'text/javascript; charset=utf-8',
    '.mjs': 'text/javascript; charset=utf-8',
    '.css': 'text/css; charset=utf-8',
    '.json': 'application/json; charset=utf-8',
    '.wasm': 'application/wasm',
    '.svg': 'image/svg+xml',
    '.png': 'image/png',
    '.jpg': 'image/jpeg',
    '.ico': 'image/x-icon',
    '.woff': 'font/woff',
    '.woff2': 'font/woff2',
    '.dat': 'application/octet-stream',
    '.pdb': 'application/octet-stream',
    '.txt': 'text/plain; charset=utf-8',
    '.map': 'application/json; charset=utf-8',
    '.webmanifest': 'application/manifest+json; charset=utf-8',
};

function shouldProxy(url) {
    const pathname = url.split('?')[0];
    return PROXY_PREFIXES.some(p => pathname.startsWith(p)) || PROXY_EXACT.includes(pathname);
}

// Only the app itself may talk to this server. A remote page can reach
// 127.0.0.1 via DNS rebinding (Host carries the attacker's domain) or via a
// cross-origin WebSocket/fetch to http://localhost:<port> (Origin carries the
// attacker's origin). Checked on both HTTP requests and WebSocket upgrades.
function isLocalOrigin(headers, port) {
    if (!Number.isInteger(port)) {
        return false;
    }
    const host = (headers.host ?? '').toLowerCase();
    if (host !== `localhost:${port}` && host !== `127.0.0.1:${port}`) {
        return false;
    }
    const origin = headers.origin;
    if (origin !== undefined) {
        const normalized = origin.toLowerCase();
        if (normalized !== `http://localhost:${port}` && normalized !== `http://127.0.0.1:${port}`) {
            return false;
        }
    }
    return true;
}

function createSoloServer({ clientDir, getTarget }) {
    const resolvedClientDir = path.resolve(clientDir);
    const proxy = httpProxy.createProxyServer({
        changeOrigin: true, // host-based routing (reverse proxies) needs the real Host
        ws: true,
        xfwd: false,
    });

    // When the page gives up on a response, so does the request behind it.
    // http-proxy listens for `aborted` on the incoming request, which Node no
    // longer emits once that request has been read to its end — so for a stream
    // the page stopped, the instance would write on to nobody, and never learn
    // that whatever it was doing for the page is no longer wanted.
    proxy.on('proxyReq', (proxyReq, _req, res) => {
        res.once('close', () => {
            if (!res.writableFinished) proxyReq.destroy();
        });
    });

    proxy.on('error', (err, req, resOrSocket) => {
        if (resOrSocket instanceof http.ServerResponse) {
            if (!resOrSocket.headersSent) {
                resOrSocket.writeHead(502, { 'Content-Type': 'application/json; charset=utf-8' });
            }
            resOrSocket.end(JSON.stringify({ error: `Solo instance unreachable: ${err.message}` }));
        } else {
            resOrSocket.destroy();
        }
    });

    const server = http.createServer((req, res) => {
        if (!isLocalOrigin(req.headers, server.address()?.port)) {
            res.writeHead(403).end();
            return;
        }

        if (shouldProxy(req.url)) {
            const target = getTarget();
            if (!target) {
                res.writeHead(503, { 'Content-Type': 'application/json; charset=utf-8' });
                res.end(JSON.stringify({ error: 'No Solo instance configured.' }));
                return;
            }
            proxy.web(req, res, { target });
            return;
        }

        serveStatic(req, res, resolvedClientDir);
    });

    // SignalR WebSocket upgrade for /hubs/board.
    server.on('upgrade', (req, socket, head) => {
        // Node hands ownership of the raw socket to this listener, while
        // http-proxy does not watch its errors until the instance accepts the
        // upgrade. Chromium can reset it in that gap after sleep or a network
        // change, so close it here instead of letting ECONNRESET escape.
        socket.once('error', () => socket.destroy());

        const target = getTarget();
        if (!target || !shouldProxy(req.url) || !isLocalOrigin(req.headers, server.address()?.port)) {
            socket.destroy();
            return;
        }
        proxy.ws(req, socket, head, { target });
    });

    return server;
}

function serveStatic(req, res, clientDir) {
    if (req.method !== 'GET' && req.method !== 'HEAD') {
        res.writeHead(405).end();
        return;
    }

    let pathname;
    try {
        pathname = decodeURIComponent(req.url.split('?')[0]);
    } catch {
        res.writeHead(400).end();
        return;
    }

    // One prefix test, against the root *with* its separator, and nothing
    // else: every filesystem call below then sits behind it. The root needs
    // no exemption of its own — '/' joins to the root plus a separator and
    // passes; only a hand-written path like /x/.. collapses to the bare root,
    // and that is refused rather than served.
    //
    // `requested` is never reassigned, and that is load-bearing for CodeQL
    // (js/path-injection): it credits the test only to reads of the binding
    // that was tested. Folding the fallback below into this variable makes
    // the later reads a merge of two values, and the check is lost on them.
    const requested = path.normalize(path.join(clientDir, pathname));
    if (!requested.startsWith(clientDir + path.sep)) {
        res.writeHead(403).end();
        return;
    }

    let filePath = requested;
    if (!isFile(filePath)) {
        // SPA fallback: any client route (/projects, /board/…) boots index.html.
        filePath = path.join(clientDir, 'index.html');
        if (!isFile(filePath)) {
            res.writeHead(404, { 'Content-Type': 'text/plain; charset=utf-8' });
            res.end('Client assets not found. Run `npm run build:client` first.');
            return;
        }
    }

    const type = MIME[path.extname(filePath).toLowerCase()] ?? 'application/octet-stream';
    // Local origin, near-zero latency: skip caching entirely so a rebuilt
    // client is always picked up on reload.
    res.writeHead(200, {
        'Content-Type': type,
        'Cache-Control': 'no-cache',
        ...SECURITY_HEADERS,
    });
    if (req.method === 'HEAD') {
        res.end();
        return;
    }
    fs.createReadStream(filePath)
        .on('error', () => res.destroy())
        .pipe(res);
}

function isFile(p) {
    try {
        return fs.statSync(p).isFile();
    } catch {
        return false;
    }
}

module.exports = { createSoloServer };
