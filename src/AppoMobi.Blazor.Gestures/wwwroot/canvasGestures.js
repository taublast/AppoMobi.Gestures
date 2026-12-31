function getOffset(element, event) {
    const rect = element.getBoundingClientRect();
    return {
        x: event.clientX - rect.left,
        y: event.clientY - rect.top,
        inside: event.clientX >= rect.left && event.clientX <= rect.right && event.clientY >= rect.top && event.clientY <= rect.bottom
    };
}

const POLICY_PREVENT_DEFAULT = 1;
const POLICY_CAPTURE_POINTER = 1 << 1;
const POLICY_RELEASE_POINTER = 1 << 2;

let densityWatcherState = null;

function getCurrentDensity() {
    const density = window.devicePixelRatio;
    return Number.isFinite(density) && density > 0 ? density : 1;
}

function detachDensityMediaListener() {
    const state = densityWatcherState;
    if (!state?.mediaQuery || !state.mediaListener) {
        return;
    }

    if (typeof state.mediaQuery.removeEventListener === 'function') {
        state.mediaQuery.removeEventListener('change', state.mediaListener);
    } else if (typeof state.mediaQuery.removeListener === 'function') {
        state.mediaQuery.removeListener(state.mediaListener);
    }

    state.mediaQuery = null;
    state.mediaListener = null;
}

function attachDensityMediaListener() {
    const state = densityWatcherState;
    if (!state || typeof window.matchMedia !== 'function') {
        return;
    }

    detachDensityMediaListener();

    state.mediaQuery = window.matchMedia(`(resolution: ${state.currentDensity}dppx)`);
    state.mediaListener = () => {
        queueDensityNotification();
    };

    if (typeof state.mediaQuery.addEventListener === 'function') {
        state.mediaQuery.addEventListener('change', state.mediaListener);
    } else if (typeof state.mediaQuery.addListener === 'function') {
        state.mediaQuery.addListener(state.mediaListener);
    }
}

async function notifyDensity(force = false) {
    const state = densityWatcherState;
    if (!state) {
        return;
    }

    const density = getCurrentDensity();
    if (!force && state.hasNotified && Math.abs(density - state.currentDensity) < 0.01) {
        return;
    }

    state.currentDensity = density;
    state.hasNotified = true;
    attachDensityMediaListener();

    const deadRefs = [];
    for (const dotNetRef of state.refs) {
        try {
            await dotNetRef.invokeMethodAsync('OnDensityChanged', density);
        } catch {
            deadRefs.push(dotNetRef);
        }
    }

    for (const deadRef of deadRefs) {
        state.refs.delete(deadRef);
    }
}

function queueDensityNotification(force = false) {
    const state = densityWatcherState;
    if (!state) {
        return;
    }

    if (force) {
        state.forceNotify = true;
    }

    if (state.notifyQueued) {
        return;
    }

    state.notifyQueued = true;
    Promise.resolve().then(async () => {
        const activeState = densityWatcherState;
        if (!activeState) {
            return;
        }

        activeState.notifyQueued = false;
        const shouldForce = activeState.forceNotify;
        activeState.forceNotify = false;
        await notifyDensity(shouldForce);
    });
}

function ensureDensityWatcher() {
    if (densityWatcherState) {
        return densityWatcherState;
    }

    const queue = () => {
        queueDensityNotification();
    };

    densityWatcherState = {
        refs: new Set(),
        currentDensity: getCurrentDensity(),
        hasNotified: false,
        notifyQueued: false,
        forceNotify: false,
        mediaQuery: null,
        mediaListener: null,
        resizeHandler: queue,
        orientationHandler: queue,
        viewportResizeHandler: queue
    };

    window.addEventListener('resize', densityWatcherState.resizeHandler, { passive: true });
    window.addEventListener('orientationchange', densityWatcherState.orientationHandler, { passive: true });

    if (window.visualViewport) {
        window.visualViewport.addEventListener('resize', densityWatcherState.viewportResizeHandler, { passive: true });
    }

    return densityWatcherState;
}

function cleanupDensityWatcherIfUnused() {
    const state = densityWatcherState;
    if (!state || state.refs.size > 0) {
        return;
    }

    window.removeEventListener('resize', state.resizeHandler);
    window.removeEventListener('orientationchange', state.orientationHandler);

    if (window.visualViewport) {
        window.visualViewport.removeEventListener('resize', state.viewportResizeHandler);
    }

    detachDensityMediaListener();
    densityWatcherState = null;
}

function registerDensityRef(dotNetRef) {
    const state = ensureDensityWatcher();
    state.refs.add(dotNetRef);
    queueDensityNotification(true);
}

function unregisterDensityRef(dotNetRef) {
    const state = densityWatcherState;
    if (!state) {
        return;
    }

    state.refs.delete(dotNetRef);
    cleanupDensityWatcherIfUnused();
}

// Gestures="Enabled" shares touch pans with the page like MAUI's Enabled inside a native scroll view: along an axis the
// page (or a scrolling ancestor) can scroll, the browser takes the pan and cancels the pointer; taps and the other axis
// stay on the canvas. A page that cannot scroll keeps every touch on the canvas. touch-action is read when a touch
// starts, so it is kept current ahead of time (attach, window / html / body resize, after every touch).
function pageScrollAxes(element) {
    const scrolls = (v) => v === 'auto' || v === 'scroll' || v === 'overlay';
    const clips = (v) => v === 'hidden' || v === 'clip';
    let x = false, y = false;
    for (let n = element.parentElement; n && n !== document.body && n !== document.documentElement; n = n.parentElement) {
        const st = getComputedStyle(n);
        if (!y && scrolls(st.overflowY) && n.scrollHeight > n.clientHeight + 1) y = true;
        if (!x && scrolls(st.overflowX) && n.scrollWidth > n.clientWidth + 1) x = true;
    }
    const root = document.scrollingElement || document.documentElement;
    const hs = getComputedStyle(document.documentElement), bs = getComputedStyle(document.body);
    if (!y && !clips(hs.overflowY) && !clips(bs.overflowY) && root.scrollHeight > root.clientHeight + 1) y = true;
    if (!x && !clips(hs.overflowX) && !clips(bs.overflowX) && root.scrollWidth > root.clientWidth + 1) x = true;
    // a canvas filling a framed document (a widget in an iframe): the page that scrolls is the parent, which a
    // cross-origin frame cannot inspect, so assume it scrolls vertically; horizontal pans and taps stay on the canvas
    if (!y && window.self !== window.top) y = true;
    return x && y ? 'pan-x pan-y' : y ? 'pan-y' : x ? 'pan-x' : 'none';
}

// The canvas markup may carry its own inline touch-action (DrawnUi.Blazor); an attribute rule with !important wins and
// survives the framework re-rendering the style attribute.
function ensureTouchActionStyle() {
    if (document.getElementById('appomobi-touch-action-style')) {
        return;
    }
    const style = document.createElement('style');
    style.id = 'appomobi-touch-action-style';
    style.textContent = ['none', 'pan-x', 'pan-y', 'pan-x pan-y']
        .map((v) => `[data-appomobi-touch="${v}"]{touch-action:${v}!important}`).join('');
    document.head.appendChild(style);
}

function suppressBrowserDefault(event) {
    if (event.cancelable) {
        event.preventDefault();
    }

    event.stopPropagation();
}

function detachInternal(element) {
    const state = element.__drawnUiGestures;
    if (!state) {
        return;
    }

    unregisterDensityRef(state.dotNetRef);

    for (const [name, handler] of Object.entries(state.handlers)) {
        element.removeEventListener(name, handler);
    }

    for (const [name, handler] of Object.entries(state.documentHandlers ?? {})) {
        document.removeEventListener(name, handler, true);
    }

    state.cleanup?.();

    delete element.__drawnUiGestures;
}

export async function attachCanvasGestures(element, dotNetRef, enabled, lockTouches) {
    detachInternal(element);

    if (!enabled) {
        return;
    }

    registerDensityRef(dotNetRef);

    const activeDirectPointers = new Map(); // touch and pen pointers counted as down, each with its last event

    // Lock keeps every touch; any other mode shares the pans the page can scroll in (see pageScrollAxes)
    const updateTouchAction = () => {
        if (!element.isConnected) {
            return;
        }
        const pan = lockTouches ? 'none' : pageScrollAxes(element);
        if (element.getAttribute('data-appomobi-touch') !== pan) {
            element.setAttribute('data-appomobi-touch', pan);
        }
    };
    ensureTouchActionStyle();
    updateTouchAction();
    const pageObserver = typeof ResizeObserver === 'function' ? new ResizeObserver(updateTouchAction) : null;
    pageObserver?.observe(document.documentElement);
    pageObserver?.observe(document.body);
    window.addEventListener('resize', updateTouchAction);

    const invokePointer = (type, event) => {
        const offset = getOffset(element, event);
        const isDirectTouchPointer = event.pointerType === 'touch' || event.pointerType === 'pen';

        try {
            const policy = dotNetRef.invokeMethod('OnCanvasPointer', {
                type,
                pointerId: event.pointerId ?? 0,
                offsetX: offset.x,
                offsetY: offset.y,
                button: event.button ?? 0,
                buttons: event.buttons ?? 0,
                pointerType: event.pointerType ?? 'mouse',
                pressure: event.pressure ?? 0,
                isInsideView: offset.inside
            });

            if ((policy & POLICY_PREVENT_DEFAULT) !== 0) {
                suppressBrowserDefault(event);
            }

            if (type === 'pointerdown' && isDirectTouchPointer) {
                activeDirectPointers.set(event.pointerId, event);
            } else if (type === 'pointermove' && activeDirectPointers.has(event.pointerId)) {
                activeDirectPointers.set(event.pointerId, event);
            }

            if ((type === 'pointerup' || type === 'pointercancel') && isDirectTouchPointer) {
                updateTouchAction();
            }

            if (((policy & POLICY_CAPTURE_POINTER) !== 0 || (type === 'pointerdown' && isDirectTouchPointer)) && typeof element.setPointerCapture === 'function') {
                try {
                    element.setPointerCapture(event.pointerId);
                } catch {
                }
            }

            if (type === 'pointerup' || type === 'pointercancel' || type === 'pointerleave') {
                activeDirectPointers.delete(event.pointerId);
            }

            if (((policy & POLICY_RELEASE_POINTER) !== 0 || ((type === 'pointerup' || type === 'pointercancel' || type === 'pointerleave') && isDirectTouchPointer)) && typeof element.releasePointerCapture === 'function') {
                try {
                    if (element.hasPointerCapture?.(event.pointerId)) {
                        element.releasePointerCapture(event.pointerId);
                    }
                } catch {
                }
            }
        } catch (error) {
            console.error('[canvasGestures] pointer failed', type, error?.message ?? error);
        }
    };

    const pointerHandler = (type) => (event) => invokePointer(type, event);

    const documentPointerHandler = (type) => (event) => {
        if (!activeDirectPointers.has(event.pointerId)) {
            return;
        }

        if (event.target === element || element.contains(event.target)) {
            return;
        }

        invokePointer(type, event);
    };

    const lostPointerCaptureHandler = (event) => {
        if (!activeDirectPointers.has(event.pointerId)) {
            return;
        }

        invokePointer('pointercancel', event);
    };

    // The browser's own count of fingers decides who is down: iPhone Safari can take a running touch for its page swipe
    // and never report its end, and the next finger would count as the second one of a pinch. Whoever is still counted
    // when the first finger lands, or when no finger is left, is cancelled (a cancel is no tap).
    // One of two fingers can lose its end too while the other stays down: a counted finger whose touch is gone from the
    // list every touch event carries is cancelled; the finger a touchend is about ends with its own pointerup.
    const countedFingers = () => [...activeDirectPointers.values()].filter((e) => e.pointerType === 'touch');
    const touchOf = new Map(); // pointer id -> Touch.identifier, matched by place at its touchstart
    const dropFingers = (isLost) => {
        for (const event of countedFingers()) {
            if (isLost && !isLost(event)) continue;
            activeDirectPointers.delete(event.pointerId);
            invokePointer('pointercancel', event);
        }
    };
    const matchTouches = (event) => {
        for (const id of [...touchOf.keys()]) if (!activeDirectPointers.has(id)) touchOf.delete(id);
        for (const touch of event.changedTouches) {
            const far = (e) => Math.hypot(e.clientX - touch.clientX, e.clientY - touch.clientY);
            const near = countedFingers().filter((e) => !touchOf.has(e.pointerId)).sort((a, b) => far(a) - far(b))[0];
            if (near) touchOf.set(near.pointerId, touch.identifier);
        }
    };
    const dropLostFingers = (event) => {
        const known = new Set([...event.touches, ...(event.type === 'touchend' ? event.changedTouches : [])].map((t) => t.identifier));
        dropFingers((e) => touchOf.has(e.pointerId) && !known.has(touchOf.get(e.pointerId)));
    };
    const pageListeners = new AbortController();
    const onPage = (target, name, handler) =>
        target.addEventListener(name, handler, { capture: true, passive: true, signal: pageListeners.signal });
    onPage(window, 'pointerdown', (event) => {
        if (event.pointerType !== 'touch') return;
        touchOf.delete(event.pointerId); // a browser may give a new finger an old number
        if (event.isPrimary) dropFingers();
    });
    onPage(window, 'touchstart', (event) => {
        matchTouches(event);
        dropLostFingers(event);
        // one finger on the glass, but the browser called it the second: it starts anew as the first
        const counted = countedFingers();
        if (event.touches.length !== 1 || counted.length < 2) return;
        dropFingers();
        invokePointer('pointerdown', counted[counted.length - 1]);
    });
    onPage(window, 'touchmove', dropLostFingers);
    for (const name of ['touchend', 'touchcancel']) {
        onPage(window, name, (event) => { if (event.touches.length) dropLostFingers(event); else dropFingers(); });
    }
    onPage(window, 'pagehide', () => dropFingers());
    onPage(document, 'visibilitychange', () => { if (document.hidden) dropFingers(); });

    const wheelHandler = (event) => {
        const offset = getOffset(element, event);
        try {
            const policy = dotNetRef.invokeMethod('OnCanvasWheel', {
                offsetX: offset.x,
                offsetY: offset.y,
                deltaY: event.deltaY ?? 0,
                buttons: event.buttons ?? 0,
                zoom: !!(event.ctrlKey || event.metaKey) // Ctrl/Cmd + wheel, or a touchpad pinch
            });

            if ((policy & POLICY_PREVENT_DEFAULT) !== 0) {
                suppressBrowserDefault(event);
            }
        } catch (error) {
            console.error('[canvasGestures] wheel failed', error?.message ?? error);
        }
    };

    const suppressBrowserFallbackHandler = (event) => {
        suppressBrowserDefault(event);
    };

    // right click / long press / Menu key: .NET decides (TouchActionResult.ContextMenu, args.Handled) whether the
    // browser menu is suppressed; the sync call exists on WebAssembly only — on the server the menu stays suppressed
    const contextMenuHandler = (event) => {
        const offset = getOffset(element, event);
        const payload = {
            type: 'contextmenu',
            pointerId: event.pointerId ?? 0,
            offsetX: offset.x,
            offsetY: offset.y,
            button: 2,
            buttons: event.buttons ?? 0,
            pointerType: event.pointerType ?? 'mouse',
            pressure: 0,
            isInsideView: offset.inside
        };
        try {
            const policy = dotNetRef.invokeMethod('OnCanvasContextMenu', payload);
            if ((policy & POLICY_PREVENT_DEFAULT) !== 0) {
                suppressBrowserDefault(event);
            }
        } catch {
            suppressBrowserDefault(event);
            dotNetRef.invokeMethodAsync?.('OnCanvasContextMenu', payload).catch(() => { });
        }
    };

    const handlers = {
        pointerdown: pointerHandler('pointerdown'),
        pointermove: pointerHandler('pointermove'),
        pointerup: pointerHandler('pointerup'),
        pointercancel: pointerHandler('pointercancel'),
        pointerleave: pointerHandler('pointerleave'),
        lostpointercapture: lostPointerCaptureHandler,
        wheel: wheelHandler,
        contextmenu: contextMenuHandler,
        selectstart: suppressBrowserFallbackHandler,
        dragstart: suppressBrowserFallbackHandler
    };

    if (lockTouches) {
        // In-app browsers (iOS WKWebView in Telegram etc.) intercept swipes at the native
        // touch layer before pointer events can respond, dismissing the browser window.
        // touchmove only — touchstart.preventDefault() can kill pointer events on Windows touch.
        handlers.touchmove = (event) => { if (event.cancelable) event.preventDefault(); };
    }

    const documentHandlers = {
        pointermove: documentPointerHandler('pointermove'),
        pointerup: documentPointerHandler('pointerup'),
        pointercancel: documentPointerHandler('pointercancel')
    };

    for (const [name, handler] of Object.entries(handlers)) {
        element.addEventListener(name, handler, { passive: false });
    }

    for (const [name, handler] of Object.entries(documentHandlers)) {
        document.addEventListener(name, handler, { passive: false, capture: true });
    }

    element.__drawnUiGestures = {
        handlers,
        documentHandlers,
        dotNetRef,
        cleanup: () => {
            pageListeners.abort();
            window.removeEventListener('resize', updateTouchAction);
            pageObserver?.disconnect();
            element.removeAttribute('data-appomobi-touch');
        }
    };
}

export function detachCanvasGestures(element) {
    detachInternal(element);
}
