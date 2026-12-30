// Commit the last piece only after EOF. Otherwise a longer response could be
// marked complete on resume when the advertised size is a multiple of one piece.
export async function* downloadPieces(body, { size, pieceSize, signal, progress }) {
    const reader = body.getReader();
    let chunks = [];
    let held = 0;
    let received = 0;
    try {
        while (true) {
            const { done, value } = await reader.read();
            signal?.throwIfAborted();
            if (done) break;
            received += value.length;
            if (received > size) throw new RangeError('The download exceeded the file size.');
            let at = 0;
            while (at < value.length) {
                const part = value.subarray(at, at + pieceSize - held);
                chunks.push(part);
                at += part.length;
                held += part.length;
                if (held === pieceSize && (received < size || at < value.length)) {
                    yield new Blob(chunks);
                    chunks = [];
                    held = 0;
                    signal?.throwIfAborted();
                }
            }
            progress?.(received);
        }
        if (received !== size) throw new Error('The download was cut short.');
        if (held) yield new Blob(chunks);
    } finally {
        await reader.cancel().catch(() => {});
        reader.releaseLock();
    }
}
