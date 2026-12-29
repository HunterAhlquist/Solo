// node sandbox/serve.mjs, after npm run build. Only on this machine.
import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { extname, join, normalize } from 'node:path';
const here = import.meta.dirname, types = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css' };
createServer(async (q, r) => {
    const path = normalize(new URL(q.url, 'http://x').pathname), file = path.startsWith('/content/')
        ? join(here, '../../../Solo.AI', path) : join(here, path === '/' ? 'index.html' : path);
    try { const body = await readFile(file); r.writeHead(200, { 'content-type': types[extname(file)] ?? 'application/octet-stream', 'cache-control': 'no-store' }).end(body); }
    catch { r.writeHead(404).end(); }
}).listen(4174, '127.0.0.1', () => console.log('http://localhost:4174'));
