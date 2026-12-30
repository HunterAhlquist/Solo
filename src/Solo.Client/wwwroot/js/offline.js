(() => {
    const ready = new Promise((resolve, reject) => {
        const request = indexedDB.open('solo-offline-host-v1', 1);
        request.onupgradeneeded = () => request.result.createObjectStore('entries', { keyPath: 'key' });
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error);
    });

    const scope = async () => {
        const resolved = String(await window.solo.desktop.instanceUrl() || location.origin).replace(/\/$/, '');
        activeBase = resolved;
        return resolved;
    };

    async function read(key) {
        const db = await ready;
        return new Promise((resolve, reject) => {
            const request = db.transaction('entries').objectStore('entries').get(key);
            request.onsuccess = () => resolve(request.result?.value ?? null);
            request.onerror = () => reject(request.error);
        });
    }

    let unreachable = !navigator.onLine;
    let generation = 0;
    let reconnecting;
    let currentAccount;
    let activeBase;

    const channel = typeof BroadcastChannel === 'function' ? new BroadcastChannel('solo-offline-auth') : null;
    if (channel) {
        channel.onmessage = event => {
            const next = event.data?.generation;
            if (typeof next !== 'number' || next <= generation) {
                return;
            }
            if (!activeBase || event.data?.base === activeBase) {
                generation = next;
                currentAccount = null;
            }
        };
    }

    const isPublicPath = path => path === 'api/config/auth' || path === 'api/themes/active';
    const generationKey = base => `${base}|generation`;
    const accountKey = base => `${base}|account`;

    async function readGeneration(base) {
        const stored = await read(generationKey(base));
        if (typeof stored === 'number' && stored > generation) {
            generation = stored;
            currentAccount = null;
        }
        return generation;
    }

    async function account(base) {
        const expected = await readGeneration(base);
        if (currentAccount !== undefined) {
            return currentAccount;
        }
        const stored = await read(accountKey(base));
        // A lock or a new sign-in may have completed during the IndexedDB read.
        if (expected !== generation) {
            return null;
        }
        if (currentAccount === undefined) {
            currentAccount = stored;
        }
        return currentAccount;
    }

    const guards = new Set();

    window.solo.offline = {
        guard: callback => {
            guards.add(callback);
            return () => guards.delete(callback);
        },

        flush: async () => {
            const results = await Promise.allSettled([...guards].map(callback => callback()));
            return results.every(r => r.status === 'fulfilled' && r.value !== false);
        },

        epoch: async () => readGeneration(await scope()),
        isOffline: () => unreachable || !navigator.onLine,
        network: value => { unreachable = !value; },

        reconnect: () => {
            if (!navigator.onLine) {
                return Promise.resolve(false);
            }

            return reconnecting ??= (async () => {
                const controller = new AbortController();
                const timer = setTimeout(() => controller.abort(), 5000);
                try {
                    const response = await fetch('/api/config/auth', {
                        cache: 'no-store',
                        signal: controller.signal,
                    });
                    unreachable = !response.ok;
                    return response.ok;
                } catch {
                    unreachable = true;
                    return false;
                } finally {
                    clearTimeout(timer);
                    reconnecting = null;
                }
            })();
        },

        profile: async () => {
            const current = await account(await scope());
            return current ? JSON.stringify(current) : null;
        },

        lock: async expected => {
            const base = await scope();
            const db = await ready;
            let updated = null;
            await new Promise((resolve, reject) => {
                const tx = db.transaction('entries', 'readwrite');
                const store = tx.objectStore('entries');
                const genKey = generationKey(base);
                const request = store.get(genKey);
                request.onsuccess = () => {
                    const stored = typeof request.result?.value === 'number' ? request.result.value : 0;
                    const current = Math.max(generation, stored);
                    if (expected !== undefined && expected !== current) {
                        if (stored > generation) {
                            generation = stored;
                            currentAccount = null;
                        }
                        return;
                    }
                    const next = current + 1;
                    generation = next;
                    currentAccount = null;
                    updated = next;
                    store.put({ key: genKey, value: next });
                    store.put({ key: accountKey(base), value: null });
                };
                request.onerror = () => reject(request.error);
                tx.oncomplete = () => resolve();
                tx.onerror = () => reject(tx.error);
            });
            if (updated !== null) {
                channel?.postMessage({ base, generation: updated });
            }
        },

        async credential(email) {
            const base = await scope();
            const expected = await readGeneration(base);
            const current = await account(base);
            if (current?.email?.toLowerCase() !== email?.toLowerCase()) {
                await window.solo.offline.lock(expected);
            }
        },

        async get(path) {
            const base = await scope();
            const expected = await readGeneration(base);
            const user = isPublicPath(path) ? 'public' : (await account(base))?.id;
            if (!user) {
                return null;
            }
            const stored = await read(`${base}|${user}|${path}`);
            return expected === generation && (await readGeneration(base)) === expected ? stored : null;
        },

        async put(path, data, expected) {
            const base = await scope();
            if (expected === undefined) {
                expected = await readGeneration(base);
            }
            if (expected !== generation) {
                return;
            }

            let profile = null;
            let user = null;
            if (path === 'api/users/me') {
                const bytes = Uint8Array.from(atob(data.data), c => c.charCodeAt(0));
                profile = JSON.parse(new TextDecoder().decode(bytes));
                user = profile?.id;
            } else {
                user = isPublicPath(path) ? 'public' : (await account(base))?.id;
            }
            if (!user || expected !== generation) {
                return;
            }

            // Re-check persisted generation inside the write transaction so another tab's sign-out wins atomically.
            const db = await ready;
            await new Promise((resolve, reject) => {
                const tx = db.transaction('entries', 'readwrite');
                const store = tx.objectStore('entries');
                const request = store.get(generationKey(base));
                request.onsuccess = () => {
                    const stored = typeof request.result?.value === 'number' ? request.result.value : 0;
                    if (stored !== expected || generation !== expected) {
                        if (stored > generation) {
                            generation = stored;
                            currentAccount = null;
                        }
                        return;
                    }
                    if (path === 'api/users/me') {
                        currentAccount = profile;
                        store.put({ key: accountKey(base), value: profile });
                    }
                    store.put({ key: `${base}|${user}|${path}`, value: data });
                };
                request.onerror = () => reject(request.error);
                tx.oncomplete = () => resolve();
                tx.onerror = () => reject(tx.error);
            });
        },

        async prepare(urls = []) {
            const dynamic = await caches.open('solo-offline-assets');
            await dynamic.addAll(urls);
            if (!('serviceWorker' in navigator)) {
                throw new Error('This browser cannot cache the app for offline use.');
            }

            const registration = await navigator.serviceWorker.register('/service-worker.js', { updateViaCache: 'none' });
            if (!registration.active) {
                await Promise.race([
                    navigator.serviceWorker.ready,
                    new Promise((_, reject) => setTimeout(
                        () => reject(new Error('The app download did not finish. Try again while connected.')),
                        120000)),
                ]);
            }

            for (const entry of performance.getEntriesByType('resource')) {
                const url = new URL(entry.name);
                if (url.origin === location.origin && /^\/api\/themes\/[^/]+\/[^/]+\//.test(url.pathname)) {
                    await dynamic.add(url.toString());
                }
            }
            return true;
        },
    };

    navigator.serviceWorker?.getRegistration().then(registration => registration?.update()).catch(() => {});
    window.addEventListener('online', () => { unreachable = false; });
    window.addEventListener('offline', () => { unreachable = true; });
})();
