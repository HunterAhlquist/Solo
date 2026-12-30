import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
import { createHash, webcrypto } from 'node:crypto';

const source = fs.readFileSync(new URL('../../src/Solo.Client/wwwroot/js/files.js', import.meta.url), 'utf8');
const PIECE = 4;
const sha256 = text => createHash('sha256').update(text).digest('hex');

// The instance's side of an upload, small enough to see through. `intercept`
// answers in its place, or not at all, for the failures.
function page({ intercept, token = 'token', crypto = webcrypto } = {}) {
    const uploads = new Map(), files = new Map(), requests = [], waits = [];
    let refused = 0, busy = 0, busiest = 0;
    const clicked = [];
    const reply = (status, body, headers = {}) => new Response(body === undefined ? null : JSON.stringify(body), { status, headers });
    const missing = upload => Array.from({ length: Math.ceil(upload.size / PIECE) }, (_, n) => n).filter(n => !upload.pieces.has(n));
    const dto = (id, upload) => ({ id, name: upload.name, size: upload.size, pieceSize: PIECE, missing: missing(upload), held: [...upload.pieces].map(([number, text]) => ({ number, sha256: sha256(text) })) });

    async function answer(path, { method = 'GET', body }) {
        const [, , kind, id, action, piece] = path.split('/');
        if (kind === 'uploads') {
            if (!id) {
                const request = JSON.parse(body), started = `u${uploads.size + files.size + 1}`;
                uploads.set(started, { ...request, pieces: new Map() });
                return reply(200, dto(started, uploads.get(started)));
            }
            const upload = uploads.get(id);
            if (action === 'complete') {
                const meant = JSON.parse(body).pieces, is = text => JSON.stringify(text.match(/.{1,4}/g).map(sha256)) === JSON.stringify(meant);
                if (upload) {
                    if (missing(upload).length) return reply(409, { title: 'Upload not finished' });
                    const text = [...upload.pieces].sort((a, b) => a[0] - b[0]).map(p => p[1]).join('');
                    if (!is(text)) return reply(409, { title: 'Different content' });
                    files.set(id, { id, name: upload.name, text });
                    uploads.delete(id);
                }
                return !files.has(id) ? reply(404) : is(files.get(id).text) ? reply(200, files.get(id)) : reply(409, { title: 'Different content' });
            }
            if (!upload) return reply(404);
            if (action === 'pieces') { const text = await body.text(); upload.pieces.set(Number(piece), text); return reply(200, { number: Number(piece), sha256: sha256(text) }); }
            if (method === 'DELETE') { uploads.delete(id); return reply(204); }
            return reply(200, dto(id, upload));
        }
        if (id === 'ticket') return reply(200, { url: `api/files/download/t-${kind}` });
        return reply(200, { opened: kind });
    }

    const window = { solo: {} };
    vm.runInNewContext(source, {
        window, crypto, Uint8Array, AbortController, Error, JSON,
        document: { createElement: () => ({ click() { clicked.push(this.href); }, remove() {} }), body: { append() {} } },
        // Waits are recorded and skipped, so a backoff costs the test nothing.
        setTimeout: (run, ms) => { waits.push(ms); return setTimeout(run, 0); }, clearTimeout,
        fetch: async (path, options) => {
            requests.push({ path, ...options });
            busiest = Math.max(busiest, ++busy);
            try {
                await new Promise(resolve => setTimeout(resolve, 1));
                options.signal?.throwIfAborted();
                return await intercept?.(path, options, requests) ?? await answer(path, options);
            } finally { busy--; }
        },
    });
    window.solo.files.connect({ invokeMethodAsync: async name => name === 'GetToken' ? token : void refused++ });
    return { files: window.solo.files, uploads, stored: files, requests, waits, clicked, refused: () => refused, busiest: () => busiest };
}

const text = 'abcdefghijklmnopqrstuvwxyz';
const blob = () => new Blob([text]);
const options = { projectId: 'p', extensionId: 'e', name: 'art.psd' };
const pieces = requests => requests.filter(r => r.path.includes('/pieces/')).map(r => Number(r.path.split('/').at(-1)));

test('a file goes up in pieces, a few at a time, and arrives whole', async () => {
    const at = page(), progress = [];
    let started;
    const file = await at.files.upload(blob(), { ...options, onStarted: id => { started = id; }, onProgress: (sent, total) => progress.push([sent, total]) });
    assert.equal(file.text, text);
    assert.equal(file.id, started);
    assert.deepEqual(pieces(at.requests).sort((a, b) => a - b), [0, 1, 2, 3, 4, 5, 6]);
    assert.equal(at.busiest(), 3);
    assert.deepEqual(progress[0], [0, 26]);
    assert.deepEqual(progress.at(-1), [26, 26]);
    assert.ok(at.requests.every(r => r.headers.Authorization === 'Bearer token' && r.headers['X-Solo-Client'] === '1'));
});

test('without a token the cookie signs the request in', async () => {
    const at = page({ token: null });
    await at.files.open('f');
    assert.equal('Authorization' in at.requests[0].headers, false);
    assert.equal(at.requests[0].headers['X-Solo-Client'], '1');
});

test('a dropped connection and a busy instance are tried again', async () => {
    let failures = 0;
    const at = page({ intercept: path => {
        if (!path.endsWith('/pieces/2')) return null;
        failures++;
        if (failures === 1) throw new TypeError('Failed to fetch');
        if (failures === 2) return new Response(null, { status: 429, headers: { 'Retry-After': '7' } });
        return null;
    } });
    assert.equal((await at.files.upload(blob(), options)).text, text);
    assert.deepEqual(at.waits, [1000, 7000]);
});

test('an interrupted upload carries on with only what is missing', async () => {
    let down = true, id;
    const at = page({ intercept: path => { if (down && path.endsWith('/pieces/5')) return new Response(null, { status: 403 }); } });
    await assert.rejects(at.files.upload(blob(), { ...options, onStarted: started => { id = started; } }), { status: 403 });
    down = false;
    const held = at.uploads.get(id).pieces.size, before = at.requests.length;
    assert.ok(held > 0);
    const file = await at.files.upload(blob(), { ...options, resume: id });
    assert.equal(file.text, text);
    assert.equal(pieces(at.requests.slice(before)).length, 7 - held);
});

test('resuming an upload that had finished does not pass its file off as this one', async () => {
    const at = page(), first = await at.files.upload(blob(), options);
    const edited = text.toUpperCase();
    const second = await at.files.upload(new Blob([edited]), { ...options, resume: first.id });
    assert.equal(second.text, edited);
    assert.notEqual(second.id, first.id);
});

test('resuming an upload that was swept starts over', async () => {
    const at = page();
    assert.equal((await at.files.upload(blob(), { ...options, resume: 'gone' })).text, text);
});

for (const [what, other] of [['of another size', 'short'], ['edited to the same size', text.toUpperCase()]])
    test(`a file ${what} cannot carry on an upload, which stays as it was`, async () => {
        let id, down = true;
        const at = page({ intercept: path => { if (down && path.endsWith('/pieces/5')) return new Response(null, { status: 403 }); } });
        await assert.rejects(at.files.upload(blob(), { ...options, onStarted: started => { id = started; } }));
        down = false;
        const before = at.requests.length;
        await assert.rejects(at.files.upload(new Blob([other]), { ...options, resume: id }), /not the file/);
        assert.equal(at.requests.length, before + 1);
        assert.equal((await at.files.upload(blob(), { ...options, resume: id })).text, text);
    });

test('two versions carrying on one upload at once never finish as a mixture', async () => {
    // The same up to where the first attempt stopped, so both may carry on.
    const other = text.slice(0, 20) + text.slice(20).toUpperCase();
    let id, down = true;
    const at = page({ intercept: path => { if (down && /pieces.(5|6)$/.test(path)) return new Response(null, { status: 403 }); } });
    await assert.rejects(at.files.upload(blob(), { ...options, onStarted: started => { id = started; } }));
    down = false;
    const versions = [text, other];
    const ends = await Promise.allSettled(versions.map(v => at.files.upload(new Blob([v]), { ...options, resume: id })));
    // Which of the two is turned away, and where, is a matter of timing: at the
    // end, for its content (409), or at a piece, once the other has finished
    // and the upload is gone (404).
    ends.forEach((end, n) => end.status === 'fulfilled' ? assert.equal(end.value.text, versions[n]) : assert.ok([404, 409].includes(end.reason.status), `${end.reason.status}`));
    assert.ok(ends.some(end => end.status === 'rejected'));
});

test('a version still sending when the other finishes is turned away, and the file is the other', async () => {
    const other = text.slice(0, 20) + text.slice(20).toUpperCase();
    let id, down = true, finished;
    const finishing = new Promise(resolve => { finished = resolve; });
    const at = page({ intercept: async (path, request) => {
        if (down && /pieces.(5|6)$/.test(path)) return new Response(null, { status: 403 });
        if (path.endsWith('/complete')) finished();
        // The second version's pieces wait until the first has finished, and
        // a turn longer, for that answer to have been given.
        if (!down && path.includes('/pieces/') && /[A-Z]/.test(await request.body.text())) {
            await finishing;
            await new Promise(resolve => setTimeout(resolve, 5));
        }
    } });
    await assert.rejects(at.files.upload(blob(), { ...options, onStarted: started => { id = started; } }));
    down = false;
    const [first, second] = await Promise.allSettled([text, other].map(v => at.files.upload(new Blob([v]), { ...options, resume: id })));
    assert.equal(first.value.text, text);
    assert.equal(second.reason.status, 404);
    assert.equal(at.stored.get(id).text, text);
});

test('where nothing can be hashed, resuming sends the whole file again', async () => {
    let id, down = true;
    const at = page({ crypto: {}, intercept: path => { if (down && path.endsWith('/pieces/5')) return new Response(null, { status: 403 }); } });
    await assert.rejects(at.files.upload(blob(), { ...options, onStarted: started => { id = started; } }));
    down = false;
    const edited = text.toUpperCase(), file = await at.files.upload(new Blob([edited]), { ...options, resume: id });
    assert.equal(file.text, edited);
    assert.notEqual(file.id, id);
});

test('stopping an upload stops its pieces and keeps the reason', async () => {
    const at = page(), stop = new AbortController(), reason = new Error('Closed the page');
    const upload = at.files.upload(blob(), { ...options, signal: stop.signal, onProgress: sent => { if (sent) stop.abort(reason); } });
    await assert.rejects(upload, error => error === reason);
    const sent = at.requests.length;
    await new Promise(resolve => setTimeout(resolve, 20));
    assert.equal(at.requests.length, sent);
    assert.ok(sent < 9);
});

test("the instance's own refusals are not repeated, and say why", async () => {
    const at = page({ intercept: () => new Response(JSON.stringify({ title: 'File storage is unavailable', detail: 'None is set up.' }), { status: 503 }) });
    await assert.rejects(at.files.upload(blob(), options), { status: 503, message: 'None is set up.' });
    assert.equal(at.requests.length, 1);
});

test('a proxy whose instance is restarting is waited for, but not forever', async () => {
    const at = page({ intercept: () => new Response('<html>', { status: 503 }) });
    await assert.rejects(at.files.open('f'), { status: 503 });
    assert.deepEqual(at.waits, [1000, 2000, 4000, 8000, 15000]);
});

test('an expired sign-in is reported to the app', async () => {
    const at = page({ intercept: () => new Response(null, { status: 401 }) });
    await assert.rejects(at.files.open('f'), { status: 401 });
    assert.equal(at.refused(), 1);
});

test('reading can start part way, and saving goes through a ticket', async () => {
    const at = page();
    await at.files.open('f', { offset: 9 });
    assert.equal(at.requests[0].headers.Range, 'bytes=9-');
    await at.files.save('f', { name: 'Hero.psd' });
    assert.deepEqual(JSON.parse(at.requests[1].body), { name: 'Hero.psd' });
    assert.deepEqual(at.clicked, ['api/files/download/t-f']);
});
