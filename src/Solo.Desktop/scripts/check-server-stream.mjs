import assert from 'node:assert/strict';
import http from 'node:http';
import { once } from 'node:events';
import { createRequire } from 'node:module';

// A response the instance writes for as long as someone is reading it. Two things have to
// hold through this proxy: each piece arrives when it is written, and the instance hears
// when the page stops, so that it can stop too.

const require = createRequire(import.meta.url);
const { createSoloServer } = require('../main/server');

const upstream = http.createServer((req, res) => {
    req.resume();
    if (req.url === '/api/silent') {
        // Accepted, and nothing said yet.
        res.on('close', () => upstream.emit('gone'));
        upstream.emit('waiting');
        return;
    }
    res.writeHead(200, { 'Content-Type': 'text/event-stream' });
    if (req.url === '/api/short') {
        res.end('data: all\n\n');
        return;
    }
    let count = 0;
    const timer = setInterval(() => res.write(`data: ${++count}\n\n`), 50);
    res.on('close', () => {
        clearInterval(timer);
        upstream.emit('gone');
    });
});
await listen(upstream);
const desktop = createSoloServer({
    clientDir: process.cwd(),
    getTarget: () => `http://127.0.0.1:${upstream.address().port}`,
});
await listen(desktop);

try {
    const page = ask('/api/stream');
    const [response] = await once(page, 'response');
    let pieces = 0;
    response.on('error', () => {});
    await new Promise(resolve => response.on('data', () => ++pieces === 3 && resolve()));
    page.destroy();
    await within(once(upstream, 'gone'), 'the instance kept writing after the page stopped reading');

    const waiting = ask('/api/silent');
    waiting.on('error', () => {});
    await once(upstream, 'waiting');
    waiting.destroy();
    await within(once(upstream, 'gone'), 'the instance was not told of a page that stopped before the first piece');

    // A response read to its end is not one the page gave up on.
    const [whole] = await once(ask('/api/short'), 'response');
    let text = '';
    for await (const piece of whole) text += piece;
    assert.equal(text, 'data: all\n\n');

    console.log('Desktop server passed a stream on piece by piece, and its end back to the instance.');
} finally {
    desktop.closeAllConnections();
    upstream.closeAllConnections();
    desktop.close();
    upstream.close();
}

function ask(path) {
    const { port } = desktop.address();
    const request = http.request({
        host: '127.0.0.1', port, path, method: 'POST',
        headers: { Host: `localhost:${port}`, 'Content-Type': 'application/json' },
    });
    request.end('{}');
    return request;
}

function within(promise, message) {
    return Promise.race([promise, new Promise((_, reject) => setTimeout(() => reject(new Error(message)), 2000).unref())]);
}

function listen(server) {
    return new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(0, '127.0.0.1', resolve);
    });
}
