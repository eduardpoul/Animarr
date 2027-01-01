// Motion — everything that animates BETWEEN states Blazor swaps at once.
// Shared by the web client and the phone app; styles live in Styles/motion.css.
//
//   1. Page transitions. A route change runs inside a View Transition: the old
//      page cross-fades into the new one and a clicked poster grows into the
//      title page's poster (and shrinks back on Back).
//   2. In-page transitions — Services/Motion.cs wraps a state change in
//      begin() / end() (profile card → PIN screen).
//   3. Scroll memory: Back returns to where the page was left.
//   4. Exit animations: a drawer / dialog / toast Blazor has just removed is
//      put back as a dead copy that plays its own entry animation in reverse.
//   5. Artwork that arrives late fades in instead of popping.
//
// Off in TV mode (tokens.css switches every animation off there), with
// prefers-reduced-motion, behind the player, and in browsers without View
// Transitions — then the change simply happens, as it always did.
//
// Loaded BEFORE the Blazor script: Chrome calls popstate listeners on window in
// the order they were added, capture or not, and Back has to be held here
// before Blazor swaps the page.
(function () {
    'use strict';

    const root = document.documentElement;
    const reduced = window.matchMedia('(prefers-reduced-motion: reduce)');
    // The phone app talks to .NET over an async bridge: one navigation arrives
    // as several render batches. In the browser .NET runs on this very thread.
    const isWebView = /^0\.0\.0\.\d+$/.test(location.hostname);

    const motionOn = () =>
        !reduced.matches
        && !root.classList.contains('tv-mode')
        && document.visibilityState === 'visible'
        && !document.body.classList.contains('player-open');
    const transitionsOn = () => typeof document.startViewTransition === 'function' && motionOn();

    // ── 1. Transitions ──────────────────────────────────────────────────────
    let current = null;      // running ViewTransition
    let waiting = null;      // ops queued until the old state is captured
    let named = [];          // elements given a view-transition-name by us

    function name(el, value) {
        if (!el) return;
        el.style.viewTransitionName = value;
        named.push(el);
    }
    function clearNames() {
        for (const el of named) el.style.viewTransitionName = '';
        named = [];
    }

    /** Resolves once Blazor has put the new state into the DOM. */
    function domSettled(cap) {
        let finish;
        const done = new Promise(r => { finish = r; });
        let quiet = 0;
        const mo = new MutationObserver(() => {
            clearTimeout(quiet);
            quiet = setTimeout(end, isWebView ? 32 : 0);
        });
        const limit = setTimeout(end, cap);
        function end() {
            mo.disconnect();
            clearTimeout(quiet);
            clearTimeout(limit);
            finish();
        }
        mo.observe(document.getElementById('app') || document.body, { childList: true, subtree: true });
        return { done, end };
    }

    /** Run `change` (navigates, or returns false when nothing happened) inside
     *  a view transition. `kind` lands on <html data-vt> for motion.css. */
    function transition(kind, change, hooks) {
        // The old state isn't captured yet: keep the order, one transition.
        if (waiting) { waiting.push(change); return; }

        if (current) current.skipTransition();
        hooks && hooks.before && hooks.before();
        waiting = [change];
        root.dataset.vt = kind;

        const vt = document.startViewTransition(async () => {
            const ops = waiting;
            waiting = null;
            const dom = domSettled(450);
            let changed = false;
            for (const op of ops) {
                try { if (op() !== false) changed = true; } catch (e) { console.error(e); }
            }
            if (!changed) { dom.end(); vt.skipTransition(); }
            await dom.done;
            clearNames();
            hooks && hooks.after && hooks.after();
        });
        current = vt;
        // A skipped / superseded transition rejects `ready`; nothing to handle.
        vt.ready.catch(() => { });
        vt.updateCallbackDone.catch(() => { });
        vt.finished.catch(() => { }).then(() => {
            if (current !== vt) return;
            current = null;
            clearNames();
            delete root.dataset.vt;
        });
    }

    // ── Shared elements of a page change ────────────────────────────────────
    const TITLE_PATH = /\/catalog\/([0-9a-f-]{36})$/i;
    const CARD = '.d-poster, .recrail__poster, .frail__poster, .wl-card';

    const titleId = path => (TITLE_PATH.exec(path) || [])[1];

    function onScreen(el) {
        if (!el) return false;
        const r = el.getBoundingClientRect();
        return r.width > 0 && r.bottom > 0 && r.top < window.innerHeight
            && r.right > 0 && r.left < window.innerWidth;
    }
    const cardOf = link => !link ? null
        : link.matches(CARD) ? link : link.querySelector(CARD);

    function cardFor(id) {
        for (const a of document.querySelectorAll('a[href$="/catalog/' + id + '"]')) {
            const card = cardOf(a);
            if (onScreen(card)) return card;
        }
        return null;
    }
    const heroPoster = () => document.querySelector('.d-mdhero__poster');

    /** Hooks that pair the poster (and the profile picture) across two pages. */
    function pageHooks(fromPath, toPath, clicked) {
        const toId = titleId(toPath), fromId = titleId(fromPath);
        let fromProfile = false;
        return {
            before() {
                if (toId) {
                    const card = cardOf(clicked);
                    name(onScreen(card) ? card : cardFor(toId), 'vt-poster');
                } else if (fromId && onScreen(heroPoster())) {
                    name(heroPoster(), 'vt-poster');
                }
                fromProfile = !!document.querySelector('.d-pin__avatar');
            },
            after() {
                if (toId) name(heroPoster(), 'vt-poster');
                else if (fromId) name(cardFor(fromId), 'vt-poster');
                // PIN accepted: the picture lands on the profile in the nav.
                const mine = fromProfile && document.querySelector('.d-nav__ic--avatar');
                if (mine && onScreen(mine)) name(mine, 'vt-avatar');
            },
        };
    }

    // ── 3. Scroll memory ────────────────────────────────────────────────────
    const scrolls = new Map();
    const entryKey = () => ((history.state && history.state._index) || 0) + '|' + location.pathname;
    let entry = entryKey();
    let stopRestore = null;

    const remember = () => scrolls.set(entry, window.scrollY);

    /** Scroll to `y`, again and again while late content makes room for it. */
    function restore(y) {
        if (stopRestore) stopRestore();
        if (!y) { window.scrollTo(0, 0); return; }
        const go = () => window.scrollTo(0, y);
        go();
        if (Math.abs(window.scrollY - y) < 2) return;
        const ro = new ResizeObserver(() => {
            go();
            if (Math.abs(window.scrollY - y) < 2) stop();
        });
        const limit = setTimeout(stop, 2500);
        const inputs = ['wheel', 'touchstart', 'keydown', 'pointerdown'];
        function stop() {
            ro.disconnect();
            clearTimeout(limit);
            inputs.forEach(t => window.removeEventListener(t, stop, true));
            stopRestore = null;
        }
        stopRestore = stop;
        inputs.forEach(t => window.addEventListener(t, stop, { capture: true, passive: true }));
        ro.observe(document.body);
    }

    // The browser restores before the page has its content and ends at the top.
    // Given back on unload, so a reload still keeps its place.
    try {
        history.scrollRestoration = 'manual';
        window.addEventListener('pagehide', () => { history.scrollRestoration = 'auto'; });
    } catch (_) { /* not supported */ }

    // ── Navigation hooks ────────────────────────────────────────────────────
    let lastNavAt = 0;

    function otherPage(url) {
        try {
            const u = new URL(url, document.baseURI);
            return u.origin === location.origin && u.pathname !== location.pathname ? u : null;
        } catch (_) { return null; }
    }

    function forward(target, navigate, clicked) {
        const from = location.pathname;
        transition('page', () => {
            const before = history.length + location.href;
            navigate();
            if (history.length + location.href === before) return false;
        }, pageHooks(from, target.pathname, clicked));
    }

    // Every history write goes through here, ours or not (tv-nav.js wraps them
    // too): note where the page was left, and which entry we are on now.
    for (const fn of ['pushState', 'replaceState']) {
        const original = history[fn];
        history[fn] = function () {
            if (fn === 'pushState') remember();
            const r = original.apply(this, arguments);
            entry = entryKey();
            lastNavAt = performance.now();
            return r;
        };
    }

    // Links. Blazor navigates synchronously in its own click handler, before
    // the old page could be captured — so hold the click, start the
    // transition, and deliver the same click inside it.
    let replaying = false;
    document.addEventListener('click', e => {
        if (replaying || e.defaultPrevented || e.button !== 0
            || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
        const link = e.target.closest && e.target.closest('a[href]');
        if (!link || link.hasAttribute('download') || (link.target && link.target !== '_self')) return;
        // A button inside a card does its own thing.
        const control = e.target.closest('button, input, select, textarea, [role="button"]');
        if (control && link.contains(control)) return;
        const to = otherPage(link.href);
        if (!to || !transitionsOn()) return;

        e.preventDefault();
        e.stopImmediatePropagation();
        const target = e.target;
        forward(to, () => {
            replaying = true;
            try { target.dispatchEvent(new MouseEvent('click', e)); }
            finally { replaying = false; }
        }, link);
    }, true);

    // NavigationManager.NavigateTo (buttons, redirects after sign-in).
    // Blazor's script runs after this one, so it is wrapped once the page is parsed.
    document.addEventListener('DOMContentLoaded', () => {
        const nav = window.Blazor && window.Blazor._internal && window.Blazor._internal.navigationManager;
        if (!nav || typeof nav.navigateTo !== 'function') return;
        const navigateTo = nav.navigateTo;
        nav.navigateTo = function (uri, options) {
            const to = options && options.forceLoad ? null : otherPage(uri);
            if (!to || !transitionsOn()) return navigateTo.apply(this, arguments);
            const args = arguments;
            forward(to, () => navigateTo.apply(nav, args), null);
        };
    });

    // Back / forward. Registered before Blazor's own listener (see the top): hold the event,
    // deliver a copy inside the transition.
    window.addEventListener('popstate', e => {
        if (replaying) return;
        const fromPath = entry.slice(entry.indexOf('|') + 1);
        remember();
        entry = entryKey();
        lastNavAt = performance.now();
        const y = scrolls.get(entry) || 0;
        const samePage = fromPath === location.pathname;
        if (root.classList.contains('tv-mode')) return;

        // hasUAVisualTransition: the browser's own swipe-back already animated.
        if (samePage || e.hasUAVisualTransition || !transitionsOn()) {
            if (!samePage) domSettled(450).done.then(() => restore(y));
            return;
        }
        e.stopImmediatePropagation();
        // MainActivity reads this stamp to know the WebView stepped back.
        window.__animarrPoppedAt = performance.now();
        const hooks = pageHooks(fromPath, location.pathname, null);
        transition('back', () => {
            replaying = true;
            try { window.dispatchEvent(new PopStateEvent('popstate', { state: history.state })); }
            finally { replaying = false; }
        }, {
            before: hooks.before,
            // Scroll first: the poster to fly back to is measured after it.
            after() { restore(y); hooks.after(); },
        });
    }, true);

    // ── 4. Exit animations ──────────────────────────────────────────────────
    const EXITS = '.d-srv-drawer, .d-srv-drawer__backdrop, .emd, .emd-overlay, .dfp, .dfp__backdrop,'
        + ' .mpd-backdrop, .d-llm-popup, .ml-nav-scrim, .d-pin-shell, .d-login__qr-modal, .ml-toast';
    const EXIT_MS = 170;

    function playExit(node, parent, next) {
        // Dead to everyone: no clicks, no focus, not a dialog for Back handling.
        node.inert = true;
        node.dataset.exit = '';
        node.removeAttribute('role');
        node.removeAttribute('aria-modal');
        node.style.pointerEvents = 'none';
        parent.insertBefore(node, next && next.parentNode === parent ? next : null);

        let reversed = false;
        for (const el of [node, ...node.children]) {
            const cs = getComputedStyle(el);
            if (cs.animationName === 'none' || cs.animationIterationCount === 'infinite') continue;
            el.style.animationDirection = 'reverse';
            el.style.animationDuration = EXIT_MS + 'ms';
            el.style.animationFillMode = 'both';
            if (el === node) reversed = true;
        }
        if (!reversed) node.animate({ opacity: [1, 0] }, { duration: EXIT_MS, fill: 'forwards' });
        setTimeout(() => node.remove(), EXIT_MS);
    }

    new MutationObserver(records => {
        for (const m of records) {
            for (const n of m.removedNodes) {
                if (n.nodeType !== 1 || n.isConnected || !n.matches(EXITS) || 'exit' in n.dataset) continue;
                if (m.target.isConnected && motionOn()) playExit(n, m.target, m.nextSibling);
            }
        }
    }).observe(document.body, { childList: true, subtree: true });

    // ── 5. Late artwork ─────────────────────────────────────────────────────
    document.addEventListener('load', e => {
        const img = e.target;
        // Right after a page change images come from the cache: no flicker.
        if (img.tagName !== 'IMG' || performance.now() - lastNavAt < 150 || !motionOn()) return;
        // The title page's poster lies on the card's picture already.
        if (!img.closest('.animarr-main') || img.naturalWidth < 100 || img.matches('.d-mdhero__poster')) return;
        img.animate({ opacity: [0, 1] }, { duration: 220, easing: 'ease-out' });
    }, true);

    // ── 2. In-page transitions (Services/Motion.cs) ─────────────────────────
    let release = null;
    window.animarrMotion = {
        /** Resolves when the old state is captured: .NET changes the state,
         *  then calls end(). Resolves at once when transitions are off. */
        begin(kind) {
            if (!transitionsOn() || waiting) return Promise.resolve();
            if (release) release();
            if (current) current.skipTransition();
            return new Promise(captured => {
                root.dataset.vt = kind || 'state';
                const vt = document.startViewTransition(() => new Promise(r => {
                    const limit = setTimeout(r, 1000);
                    release = () => { clearTimeout(limit); release = null; r(); };
                    captured();
                }));
                current = vt;
                vt.ready.catch(() => { });
                vt.updateCallbackDone.catch(() => { });
                vt.finished.catch(() => { }).then(() => {
                    captured();
                    if (current !== vt) return;
                    current = null;
                    delete root.dataset.vt;
                });
            });
        },
        end() { if (release) release(); },
        /** True while Back is still bringing the page to its old position. */
        isRestoring: () => stopRestore !== null,
    };
})();
