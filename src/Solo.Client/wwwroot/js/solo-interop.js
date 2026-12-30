window.solo = {
    storage: {
        get: key => localStorage.getItem(key),
        set: (key, value) => localStorage.setItem(key, value),
        remove: key => localStorage.removeItem(key),
        getSession: key => sessionStorage.getItem(key),
        setSession: (key, value) => sessionStorage.setItem(key, value),
        removeSession: key => sessionStorage.removeItem(key),
    },

    // Persisted for js/theme-boot.js to paint the splash and tab before the API responds.
    branding: {
        key: 'solo.displayName',

        remember(name) {
            if (name) {
                localStorage.setItem(this.key, name);
            } else {
                localStorage.removeItem(this.key);
            }
        },
    },

    // Use nearest alignment instead of MudBlazor's centering, which jumps on arrow keys.
    scrollIntoView: selector => document.querySelector(selector)?.scrollIntoView({ block: 'nearest' }),

    // Read synchronously at startup so "match system" avoids a wrong-scheme flash.
    systemPrefersDark: () => window.matchMedia('(prefers-color-scheme: dark)').matches,

    theme: {
        _systemQuery: window.matchMedia('(prefers-color-scheme: dark)'),
        _systemListener: null,
        _watchId: 0,

        setSource: source => window.soloDesktop?.setThemeSource?.(source),

        setResolvedScheme: isDark => {
            const scheme = isDark ? 'dark' : 'light';
            document.documentElement.dataset.colorScheme = scheme;
            document.documentElement.style.colorScheme = scheme;
        },

        // MudBlazor misses some Electron nativeTheme updates; keep one media listener here.
        watchSystem: dotnetRef => {
            const theme = window.solo.theme;
            if (theme._systemListener) {
                theme._systemQuery.removeEventListener('change', theme._systemListener);
            }

            const watchId = ++theme._watchId;
            theme._systemListener = event =>
                dotnetRef.invokeMethodAsync('OnSystemDarkModeChanged', event.matches);
            theme._systemQuery.addEventListener('change', theme._systemListener);
            return watchId;
        },

        stopWatchingSystem: watchId => {
            const theme = window.solo.theme;
            if (watchId !== theme._watchId || !theme._systemListener) return;
            theme._systemQuery.removeEventListener('change', theme._systemListener);
            theme._systemListener = null;
        },
    },

    dayRollover: {
        _listener: null,
        _watchId: 0,

        // Skip remounting while a dialog, locked markdown draft, or focused input is active.
        _busy: () =>
            document.querySelector('.mud-dialog-container, .markdown-locked') !== null ||
            document.activeElement?.matches?.('input, textarea, select, [contenteditable]:not([contenteditable="false"])') === true,

        watch(dotnetRef) {
            const rollover = window.solo.dayRollover;
            rollover._remove();

            const watchId = ++rollover._watchId;
            rollover._listener = () => {
                if (document.visibilityState !== 'visible' || rollover._busy()) return;
                dotnetRef.invokeMethodAsync('OnPageReturned');
            };
            window.addEventListener('focus', rollover._listener);
            document.addEventListener('visibilitychange', rollover._listener);
            return watchId;
        },

        stop(watchId) {
            const rollover = window.solo.dayRollover;
            if (watchId === rollover._watchId) rollover._remove();
        },

        _remove() {
            const rollover = window.solo.dayRollover;
            if (!rollover._listener) return;
            window.removeEventListener('focus', rollover._listener);
            document.removeEventListener('visibilitychange', rollover._listener);
            rollover._listener = null;
        },
    },

    markdown: {
        selection: root => {
            const input = root?.querySelector('textarea');
            return input ? input.value.slice(input.selectionStart, input.selectionEnd) : null;
        },
        insertAtCursor: (root, text, maxLength) => {
            const input = root?.querySelector('textarea');
            if (!input) return false;
            const start = input.selectionStart, end = input.selectionEnd;
            if (input.value.length - (end - start) + text.length > maxLength) return false;
            input.setRangeText(text, start, end, 'end');
            input.dispatchEvent(new Event('input', { bubbles: true }));
            input.focus();
            return true;
        },
        _lastLinkClick: 0,

        wasLinkClick: () => Date.now() - window.solo.markdown._lastLinkClick < 400,
    },

    auth: {
        // Blazor only exposes the OAuth access token; API validates the OIDC ID token in oidc-client-ts storage.
        idToken: () => {
            for (const store of [sessionStorage, localStorage]) {
                for (let i = 0; i < store.length; i++) {
                    const key = store.key(i);
                    if (!key || !key.startsWith('oidc.user:')) {
                        continue;
                    }

                    try {
                        const token = JSON.parse(store.getItem(key)).id_token;
                        if (token) {
                            return token;
                        }
                    } catch {
                    }
                }
            }

            return null;
        },
    },

    // Electron exposes window.soloDesktop; Google blocks OAuth in Electron, so sign-in runs in the system browser.
    desktop: {
        _dotnet: null,

        available: () => Boolean(window.soloDesktop),

        init: dotnetRef => { window.solo.desktop._dotnet = dotnetRef; },

        beginSignIn: () => window.soloDesktop.beginSignIn(),

        instanceUrl: async () =>
            (window.soloDesktop?.instanceUrl ? await window.soloDesktop.instanceUrl() : null),

        deliverSession(token, user) {
            window.solo.session.store(token, user);
            if (window.solo.desktop._dotnet) {
                window.solo.desktop._dotnet.invokeMethodAsync('OnDesktopSignedIn');
                return 'notified';
            }

            return 'stored';
        },

        signInFailed(message) {
            window.solo.desktop._dotnet?.invokeMethodAsync('OnSignInFailed', message);
        },
    },

    // Native apps hosting an extension page inject window.soloHost ({ routes, post }).
    host: {
        available: () => Boolean(window.soloHost),

        post(type, detail) {
            try {
                window.soloHost?.post?.(JSON.stringify({ type, ...(detail ?? {}) }));
            } catch {
            }
        },

        claim(path) {
            const routes = Array.isArray(window.soloHost?.routes) ? window.soloHost.routes : [];
            const owned = routes.some(route => {
                try {
                    return new RegExp(route).test(path);
                } catch {
                    return false;
                }
            });
            if (owned) {
                window.solo.host.post('navigate', { path });
            }
            return owned;
        },
    },

    contextMenu: {
        // Check per call so older desktop shells without showContextMenu fall back to the web menu.
        native: async items => {
            if (!window.soloDesktop?.showContextMenu) {
                return null;
            }

            return { id: (await window.soloDesktop.showContextMenu(items)) ?? null };
        },

        place(menu, x, y) {
            const margin = 8;
            const fit = (at, size, room) => at + size + margin <= room
                ? at
                : Math.max(margin, Math.min(at - size, room - size - margin));
            menu.style.left = `${fit(x, menu.offsetWidth, window.innerWidth)}px`;
            menu.style.top = `${fit(y, menu.offsetHeight, window.innerHeight)}px`;

            if (!menu._soloKeys) {
                menu._soloKeys = true;
                menu.addEventListener('keydown', e => {
                    const step = { ArrowDown: 1, ArrowUp: -1, Home: -Infinity, End: Infinity }[e.key];
                    if (step !== undefined) {
                        e.preventDefault();
                        window.solo.contextMenu._move(menu, step);
                    }
                });
            }

            window.solo.contextMenu._move(menu, -Infinity);
        },

        _move(menu, step) {
            const items = Array.from(menu.querySelectorAll('[role="menuitem"]:not([disabled])'));
            if (items.length === 0) {
                menu.focus();
                return;
            }

            const at = items.indexOf(document.activeElement);
            let next;
            if (step === -Infinity) {
                next = 0;
            } else if (step === Infinity) {
                next = items.length - 1;
            } else if (at < 0) {
                next = 0;
            } else {
                next = (at + step + items.length) % items.length;
            }
            items[next].focus();
        },
    },

    // Web stores only the profile beside an HttpOnly session cookie (sent with X-Solo-Client); desktop holds a bearer token.
    session: {
        tokenKey: 'solo.session.token',
        userKey: 'solo.session.user',

        store(token, user) {
            const [into, outOf] = window.solo.google.remember()
                ? [localStorage, sessionStorage]
                : [sessionStorage, localStorage];
            if (token) {
                into.setItem(this.tokenKey, token);
            }
            outOf.removeItem(this.tokenKey);
            if (user) {
                into.setItem(this.userKey, JSON.stringify(user));
            }
            outOf.removeItem(this.userKey);
        },

        token: () => sessionStorage.getItem(window.solo.session.tokenKey)
            ?? localStorage.getItem(window.solo.session.tokenKey),

        user: () => sessionStorage.getItem(window.solo.session.userKey)
            ?? localStorage.getItem(window.solo.session.userKey),

        clear() {
            for (const key of [this.tokenKey, this.userKey]) {
                sessionStorage.removeItem(key);
                localStorage.removeItem(key);
            }
        },

        async begin(credential) {
            try {
                const response = await fetch(
                    `api/auth/sessions/cookie?persistent=${window.solo.google.remember()}`, {
                        method: 'POST',
                        headers: { Authorization: `Bearer ${credential}`, 'Content-Type': 'application/json' },
                        body: JSON.stringify({ description: this._browserName() }),
                    });
                return response.ok ? this._keep(await response.json()) : null;
            } catch {
                return null;
            }
        },

        async probe() {
            try {
                const response = await fetch('api/users/me', {
                    headers: { 'X-Solo-Client': '1' },
                    cache: 'no-store',
                });
                return response.ok ? this._keep(await response.json()) : null;
            } catch {
                return null;
            }
        },

        _keep(user) {
            this.store(null, user);
            return JSON.stringify(user);
        },

        _browserName() {
            const agent = navigator.userAgent;
            const match = (table, fallback = null) =>
                table.find(([pattern]) => pattern.test(agent))?.[1] ?? fallback;

            const browser = match([
                [/Edg\//, 'Edge'],
                [/Firefox\/|FxiOS/, 'Firefox'],
                [/Chrome\/|CriOS/, 'Chrome'],
                [/Safari\//, 'Safari'],
            ], 'Browser');
            const os = match([
                [/iPhone|iPad/, 'iOS'],
                [/Android/, 'Android'],
                [/Mac OS X/, 'macOS'],
                [/Windows/, 'Windows'],
                [/Linux/, 'Linux'],
            ]);
            return os ? `${browser} on ${os}` : browser;
        },

        async revoke() {
            const token = this.token();
            try {
                await fetch('api/auth/sessions/current', {
                    method: 'DELETE',
                    headers: token ? { Authorization: `Bearer ${token}` } : { 'X-Solo-Client': '1' },
                });
            } catch {
            }

            this.clear();
        },
    },

    // Web OAuth clients require a client_secret at the token endpoint even with PKCE, so GIS returns the ID token directly.
    google: {
        tokenKey: 'solo.google.idtoken',
        rememberKey: 'solo.google.remember',
        _dotnet: null,
        _loading: null,

        // Loaded on demand so Microsoft-only instances never fetch Google scripts.
        _load() {
            if (window.google?.accounts?.id) {
                return Promise.resolve();
            }

            this._loading ??= new Promise((resolve, reject) => {
                const script = document.createElement('script');
                script.src = 'https://accounts.google.com/gsi/client';
                script.async = true;
                script.onload = resolve;
                script.onerror = () => reject(new Error('Could not load Google Identity Services.'));
                document.head.appendChild(script);
            });

            return this._loading;
        },

        async init(clientId, dotnetRef) {
            await this._load();
            window.solo.google._dotnet = dotnetRef;
            window.google.accounts.id.initialize({
                client_id: clientId,
                callback: response => window.solo.google._onCredential(response.credential),
                auto_select: true,
                use_fedcm_for_prompt: true,
                cancel_on_tap_outside: false,
            });
        },

        _onCredential(credential) {
            window.solo.google._dotnet?.invokeMethodAsync('OnCredentialReceived', credential);
        },

        remember: () => localStorage.getItem(window.solo.google.rememberKey) !== '0',

        setRemember(value) {
            localStorage.setItem(this.rememberKey, value ? '1' : '0');
        },

        async renderButton(element, theme) {
            await this._load();
            element.replaceChildren();
            window.google.accounts.id.renderButton(element, {
                type: 'standard',
                theme,
                size: 'large',
                text: 'continue_with',
                shape: 'pill',
                logo_alignment: 'left',
                width: 280,
            });
        },

        token: () => sessionStorage.getItem(window.solo.google.tokenKey)
            ?? localStorage.getItem(window.solo.google.tokenKey),

        // Leave auto-select enabled when retiring a stale credential so silent sign-in still works.
        retire() {
            sessionStorage.removeItem(this.tokenKey);
            localStorage.removeItem(this.tokenKey);
        },

        signOut() {
            this.retire();
            window.google?.accounts?.id?.disableAutoSelect();
        },
    },
};

// Capture phase so this runs before Blazor's router handles the click.
document.addEventListener('click', e => {
    const anchor = e.target instanceof Element ? e.target.closest('a') : null;
    if (!anchor) {
        return;
    }

    if (anchor.closest('.markdown-locked')) {
        e.preventDefault();
        e.stopPropagation();
        return;
    }

    if (anchor.closest('.markdown-clickable')) {
        window.solo.markdown._lastLinkClick = Date.now();
    }
}, true);

(() => {
    const input = event => {
        if (!['mouse', 'touch', 'pen'].includes(event.pointerType)) return;
        if (document.documentElement.dataset.soloInput !== event.pointerType)
            document.documentElement.dataset.soloInput = event.pointerType;
    };
    for (const type of ['pointerover', 'pointermove', 'pointerdown'])
        document.addEventListener(type, input, { capture: true, passive: true });
    document.addEventListener('keydown', event => {
        if (event.key === 'Tab') document.documentElement.dataset.soloInput = 'keyboard';
    }, true);
})();

// Native host apps key layout adjustments off .solo-hosted.
if (window.soloHost) {
    document.documentElement.classList.add('solo-hosted');
}
