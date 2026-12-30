// Moves stored files between the browser and the instance (contract 1.18), for
// extensions' own scripts. The bytes never pass through .NET, and only the
// pieces on their way are in memory, however large the file is.
//
//   solo.files.upload(blob, { projectId, extensionId, name, onProgress, onStarted, resume, signal })
//       sends a File or Blob, and resolves to the stored file: { id, name, size, sha256, … }.
//       onStarted gets the upload's id; hand that back as `resume` to carry on
//       where an earlier attempt at the same file stopped, a reload later even.
//       With a different file it rejects, and the earlier upload stays as it was.
//       onProgress gets (bytesSent, bytesTotal), a piece at a time.
//   solo.files.cancel(uploadId)        drops an upload that won't be finished.
//   solo.files.open(fileId, { offset, signal })   resolves to a Response, to stream from.
//   solo.files.save(fileId, { name })  downloads it the way the browser downloads anything.
//
// They reject with an Error that has the HTTP `status` (0 when the instance
// couldn't be reached), or with the signal's own reason when aborted.
(() => {
    const PARALLEL = 3;
    const ATTEMPTS = 6;
    const TRANSIENT = new Set([408, 429, 502, 503, 504]);
    let host = null;

    async function headers(extra) {
        const token = host ? await host.invokeMethodAsync('GetToken') : null;
        return { 'X-Solo-Client': '1', ...(token ? { Authorization: `Bearer ${token}` } : {}), ...extra };
    }

    function pause(ms, signal) {
        return new Promise((resolve, reject) => {
            const stop = () => { clearTimeout(timer); reject(signal.reason); };
            const timer = setTimeout(() => { signal?.removeEventListener('abort', stop); resolve(); }, ms);
            signal?.addEventListener('abort', stop, { once: true });
        });
    }

    async function failure(response) {
        const problem = await response.json().catch(() => null);
        const error = new Error(problem?.detail ?? problem?.title ?? `The instance answered ${response.status}.`);
        error.status = response.status;
        error.explained = Boolean(problem?.title);
        return error;
    }

    // Every request here can be made twice without harm but the one that starts
    // an upload, and that one leaves at worst an empty upload for the instance's
    // sweep. So whatever looks passing is tried again: the network, a proxy
    // whose app is restarting, and the rate limit, which pieces count against.
    async function send(path, { method = 'GET', body, json, extra, signal } = {}) {
        for (let attempt = 1; attempt <= ATTEMPTS; attempt++) {
            signal?.throwIfAborted();
            let response = null, wait = Math.min(1000 * 2 ** (attempt - 1), 15000);
            try {
                response = await fetch(path, {
                    method,
                    body: json ? JSON.stringify(json) : body,
                    headers: await headers({ ...(json ? { 'Content-Type': 'application/json' } : {}), ...extra }),
                    signal,
                });
            } catch (cause) {
                signal?.throwIfAborted();
                if (attempt === ATTEMPTS) {
                    const error = new Error("Couldn't reach the instance.", { cause });
                    error.status = 0;
                    throw error;
                }
            }

            if (response?.ok) return response;
            if (response) {
                if (response.status === 401) host?.invokeMethodAsync('Refused');
                const error = await failure(response);
                // A 503 with a reason is the instance's own, saying it has no
                // file storage. One from a proxy in front of it has none.
                const passing = TRANSIENT.has(response.status) && !(response.status === 503 && error.explained);
                if (!passing || attempt === ATTEMPTS) throw error;
                const after = Number(response.headers.get('Retry-After'));
                if (after > 0) wait = Math.min(after * 1000, 60000);
            }
            await pause(wait, signal);
        }
    }

    // Whether an upload can carry on with this file. One edited since can be the
    // same size, so what has arrived is compared, not only counted. Hashing needs
    // a secure context; on a plain http address nothing can be told, and the file
    // is sent from the beginning.
    async function continues(upload, blob, signal) {
        const other = () => new Error('This is not the file that upload was started with.');
        if (upload.size !== blob.size) throw other();
        if (upload.held.length > 0 && !globalThis.crypto?.subtle) return false;
        for (const { number, sha256 } of upload.held) {
            signal?.throwIfAborted();
            const from = number * upload.pieceSize;
            const piece = await blob.slice(from, from + upload.pieceSize).arrayBuffer();
            const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', piece));
            if (Array.from(digest, byte => byte.toString(16).padStart(2, '0')).join('') !== sha256) throw other();
        }
        return true;
    }

    async function start(blob, options) {
        if (options.resume) {
            try {
                const upload = await (await send(`api/files/uploads/${options.resume}`, { signal: options.signal })).json();
                if (await continues(upload, blob, options.signal)) return upload;
            } catch (error) {
                // Gone: swept, or it finished and only the answer was lost. That
                // file may not be this one, so either way this one is sent.
                if (error.status !== 404) throw error;
            }
        }

        const { projectId, extensionId, signal } = options;
        const name = options.name ?? blob.name;
        return await (await send('api/files/uploads', {
            method: 'POST', json: { projectId, extensionId, name, size: blob.size }, signal,
        })).json();
    }

    async function upload(blob, options) {
        const upload = await start(blob, options);
        options.onStarted?.(upload.id);

        const length = piece => Math.min(upload.pieceSize, upload.size - piece * upload.pieceSize);
        const left = [...upload.missing];
        // What this file is made of, for the instance to hold the result against:
        // somebody can be carrying on the same upload with another version of it.
        const pieces = [];
        for (const { number, sha256 } of upload.held) pieces[number] = sha256;
        let sent = upload.size - left.reduce((sum, piece) => sum + length(piece), 0);
        options.onProgress?.(sent, upload.size);

        // One piece failing for good stops the others rather than let them
        // finish sending what nothing will use.
        const stop = new AbortController();
        const signal = stop.signal;
        const abandon = () => stop.abort(options.signal.reason);
        options.signal?.addEventListener('abort', abandon, { once: true });
        if (options.signal?.aborted) abandon();
        const worker = async () => {
            while (left.length > 0) {
                const piece = left.shift();
                const from = piece * upload.pieceSize;
                const arrived = await send(`api/files/uploads/${upload.id}/pieces/${piece}`, {
                    method: 'PUT',
                    body: blob.slice(from, from + length(piece)),
                    extra: { 'Content-Type': 'application/octet-stream' },
                    signal,
                });
                pieces[piece] = (await arrived.json()).sha256;
                sent += length(piece);
                options.onProgress?.(sent, upload.size);
            }
        };
        try {
            await Promise.all(Array.from({ length: PARALLEL }, worker));
        } catch (error) {
            stop.abort(error);
            throw error;
        } finally {
            options.signal?.removeEventListener('abort', abandon);
        }

        return await (await send(`api/files/uploads/${upload.id}/complete`, {
            method: 'POST', json: { pieces }, signal: options.signal,
        })).json();
    }

    window.solo.files = {
        connect: reference => { host = reference; },

        upload,

        async cancel(uploadId) {
            await send(`api/files/uploads/${uploadId}`, { method: 'DELETE' });
        },

        open: (fileId, { offset = 0, signal } = {}) => send(`api/files/${fileId}`, {
            extra: offset > 0 ? { Range: `bytes=${offset}-` } : {}, signal,
        }),

        async save(fileId, { name } = {}) {
            const ticket = await (await send(`api/files/${fileId}/ticket`, { method: 'POST', json: { name } })).json();
            const link = document.createElement('a');
            link.href = ticket.url;
            // The response names the file. The attribute is there so the
            // router leaves the click to the browser.
            link.download = '';
            document.body.append(link);
            link.click();
            link.remove();
        },
    };
})();
