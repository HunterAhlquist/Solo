import test from 'node:test';
import assert from 'node:assert/strict';
import { downloadPieces } from './download.js';

const encode = text => new TextEncoder().encode(text);

test('pieces have a fixed size across stream boundaries, except for the final remainder', async () => {
    const body = new ReadableStream({
        start(controller) {
            for (const text of ['ab', 'cdefgh', 'ijk']) controller.enqueue(encode(text));
            controller.close();
        },
    });
    const pieces = [];
    for await (const piece of downloadPieces(body, { size: 11, pieceSize: 3 })) pieces.push(await piece.text());
    assert.deepEqual(pieces, ['abc', 'def', 'ghi', 'jk']);
    assert.equal(body.locked, false);
});

test('extra bytes cancel the stream before an exact-size final piece is committed', async () => {
    let canceled = false;
    const body = new ReadableStream({
        start(controller) {
            controller.enqueue(encode('abcdef'));
            controller.enqueue(encode('extra'));
        },
        cancel() { canceled = true; },
    });
    const pieces = [];
    await assert.rejects(async () => {
        for await (const piece of downloadPieces(body, { size: 6, pieceSize: 3 })) pieces.push(await piece.text());
    }, RangeError);
    assert.deepEqual(pieces, ['abc']);
    assert.equal(canceled, true);
    assert.equal(body.locked, false);
});
