function createBackdropController({
    isMac,
    env = process.env,
    getSettings,
    getWindows,
    loadModule = () => require('electron-liquid-glass'),
    logger = console,
}) {
    // undefined until a window first wants it, null once it is known not to work.
    let liquidGlass;

    function nativeEffectsEnabled() {
        return isMac && getSettings()?.nativeEffects !== false &&
            env.SOLO_DISABLE_LIQUID_GLASS !== '1';
    }

    function loadLiquidGlass() {
        if (!isMac) {
            return null;
        }

        try {
            const imported = loadModule();
            const candidate = imported.default ?? imported;
            if (typeof candidate.addView !== 'function' ||
                (typeof candidate.isGlassSupported === 'function' && !candidate.isGlassSupported())) {
                logger.warn('Solo Liquid Glass is unavailable on this version of macOS; using Electron vibrancy.');
                return null;
            }

            return candidate;
        } catch (err) {
            logger.error('Solo Liquid Glass could not be loaded; using Electron vibrancy.', err);
            return null;
        }
    }

    function glassModule() {
        if (liquidGlass === undefined) {
            liquidGlass = loadLiquidGlass();
        }
        return liquidGlass;
    }

    function createWindowBackdrop(opaqueBackgroundColor, extraGlassArgs = []) {
        const useGlassBackdrop = nativeEffectsEnabled();
        const windowGlass = useGlassBackdrop ? glassModule() : null;
        const useLiquidGlass = windowGlass !== null;
        const useVibrancyFallback = useGlassBackdrop && !useLiquidGlass;
        return {
            useGlassBackdrop,
            windowGlass,
            useLiquidGlass,
            useVibrancyFallback,
            windowOptions: {
                backgroundColor: useGlassBackdrop ? '#00000000' : opaqueBackgroundColor,
                transparent: useGlassBackdrop,
                ...(useVibrancyFallback ? { vibrancy: 'under-window', visualEffectState: 'active' } : {}),
            },
            additionalArguments: useGlassBackdrop
                ? ['--solo-glass-backdrop', ...extraGlassArgs]
                : undefined,
        };
    }

    function attachWindowBackdrop(win, backdrop, { label = '', clearLiquidGlassOnFailure = false } = {}) {
        const prefix = label ? `Solo ${label}` : 'Solo';
        if (backdrop.useGlassBackdrop) {
            win.setWindowButtonVisibility(true);
        }

        if (backdrop.useLiquidGlass) {
            // Add one native NSGlassEffectView beneath Chromium so Blazor never touches the native add-on.
            win.webContents.once('did-finish-load', () => {
                if (win.isDestroyed()) {
                    return;
                }
                try {
                    const viewId = backdrop.windowGlass.addView(win.getNativeWindowHandle());
                    if (viewId < 0) {
                        throw new Error('the native add-on returned no view');
                    }
                    win.webContents.send('window:glass-backdrop', true);
                    logger.log(`${prefix} Liquid Glass enabled (view ${viewId}).`);
                } catch (err) {
                    if (clearLiquidGlassOnFailure) {
                        liquidGlass = null;
                    }
                    logger.error(`${prefix} Liquid Glass could not be applied; using Electron vibrancy.`, err);
                    try {
                        win.setVibrancy('under-window');
                        win.webContents.send('window:glass-backdrop', true);
                        logger.log(`${prefix} glass fallback enabled (Electron vibrancy).`);
                    } catch (fallbackError) {
                        win.webContents.send('window:glass-backdrop', false);
                        logger.error(`${prefix} could not apply its glass fallback; using opaque renderer surfaces.`, fallbackError);
                    }
                }
            });
        } else if (backdrop.useVibrancyFallback) {
            logger.log(`${prefix} glass fallback enabled (Electron vibrancy).`);
        }
    }

    function sendBackgroundAlpha(alpha) {
        for (const win of getWindows()) {
            if (!win.webContents.isDestroyed()) {
                win.webContents.send('window:glass-background-alpha', alpha);
            }
        }
    }

    return {
        nativeEffectsEnabled,
        createWindowBackdrop,
        attachWindowBackdrop,
        sendBackgroundAlpha,
    };
}

module.exports = { createBackdropController };
