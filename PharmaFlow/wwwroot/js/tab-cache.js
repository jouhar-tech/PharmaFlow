/*
 * PharmaHex single-WebView tab cache.
 *
 * Only configured, authenticated, unrestricted GET tabs are intercepted.
 * The cache is memory-only and remains inside the existing WebView.
 * Forms and non-tab routes retain normal MVC navigation.
 */
(() => {
    "use strict";

    const config = window.pharmaHexTabCacheConfig;
    const main = document.getElementById("pageContent");
    if (!config || !main || typeof window.fetch !== "function" ||
        !window.history || typeof window.history.pushState !== "function") return;

    // Cache only repeat-use landing/list pages. Transaction forms, detail pages,
    // branch switching and admin screens keep their normal MVC navigation.
    const PATHS = Object.freeze({
        dashboard: "/Home/Index",
        stocks: "/Inventory/Index",
        expiry: "/ExpiryProducts/Index",
        lowstock: "/LowStock/Index",
        slowmoving: "/SlowMoving/Index",
        reorder: "/Reorder/Index",
        reports: "/Reports/Index",
        customers: "/Customers/Index",
        notifications: "/Notifications/Index",
        purchase: "/Purchase/Index",
        bills: "/Bills/Index",
        more: "/Profile/Index"
    });
    const BUSY_CLASSES = [
        "invoice-scanner-open",
        "pharma-camera-open",
        "invoice-capture-source-open",
        "inventory-add-item-open",
        "support-modal-open"
    ];
    const IGNORED_WRITES = ["/account/touchsession", "/notifications/"];
    const PAGE_CLASS = /-page(-body)?$/;
    const owner = document.body.dataset.pharmahexOwner || "";
    const enabled = new Set((config.tabs || []).filter(key => Object.prototype.hasOwnProperty.call(PATHS, key)));

    if (!owner || !enabled.has(main.dataset.pharmahexTab || "") || window.location.search) return;

    const nativeFetch = window.fetch.bind(window);
    const parser = document.implementation.createHTMLDocument("");
    const views = new Map();
    const maxCachedPages = Math.max(2, Math.min(12, Number(config.maxCachedPages) || 12));

    let current = main.dataset.pharmahexTab;
    let navigation = 0;
    let dataVersion = 0;
    let loading = null;
    let switchedAt = 0;

    const log = (...args) => {
        if (config.debug) console.debug("[PharmaHex tab cache]", ...args);
    };

    const scrollToY = y => {
        const root = document.documentElement;
        const previous = root.style.scrollBehavior;
        root.style.scrollBehavior = "auto";
        window.scrollTo(0, Math.max(0, Number(y) || 0));
        root.style.scrollBehavior = previous;
    };

    const contentNodes = () =>
        Array.from(main.childNodes).filter(node =>
            !(node.nodeType === Node.ELEMENT_NODE && node.id === "pageSkeleton"));

    const pageClasses = body => Array.from(body.classList).filter(name => PAGE_CLASS.test(name));
    const isBusy = () =>
        BUSY_CLASSES.some(name => document.body.classList.contains(name)) ||
        Boolean(document.querySelector('[role="dialog"][aria-modal="true"]:not([hidden]), .modal.show'));

    const keyForUrl = value => {
        let url;
        try {
            url = new URL(value, window.location.href);
        } catch {
            return "";
        }

        if (url.origin !== window.location.origin || url.search || url.hash) return "";
        const path = url.pathname.toLowerCase().replace(/\/+$/, "") || "/";
        return Array.from(enabled).find(key => PATHS[key].toLowerCase() === path) || "";
    };

    const signatureOf = nodes => {
        const holder = document.createElement("div");
        nodes.forEach(node => holder.appendChild(node.cloneNode(true)));
        holder.querySelectorAll(
            "script, input[name='__RequestVerificationToken'], .inventory-action-success"
        ).forEach(element => element.remove());
        return holder.innerHTML.replace(/\s+/g, " ").trim();
    };

    const describe = (key, doc, nodes) => {
        const topbar = doc.querySelector("[data-page-title-key]");
        return {
            key,
            fragment: null,
            listeners: [],
            listenersActive: false,
            bodyClasses: pageClasses(doc.body),
            title: doc.title,
            topbarText: topbar?.textContent || "",
            titleKey: topbar?.dataset.pageTitleKey || "",
            skeletonType: doc.getElementById("pageSkeleton")?.dataset.pageType || "generic",
            signature: signatureOf(nodes),
            fetchedAt: Date.now(),
            lastUsed: Date.now(),
            stale: false,
            refreshing: false,
            scrollY: 0,
            sources: null,
            needsLogoutBridge: false
        };
    };

    /*
     * Page scripts may register window/document handlers. Track those handlers
     * so replacing a refreshed page does not accumulate duplicate listeners.
     * Element-level listeners stay attached to their cached DOM nodes.
     */
    let restoreListenerCapture = null;
    let capturedListeners = [];

    const startCapture = () => {
        if (restoreListenerCapture) return;

        capturedListeners = [];
        const targets = [window, document];
        const descriptors = targets.map(target =>
            Object.getOwnPropertyDescriptor(target, "addEventListener"));

        targets.forEach(target => {
            target.addEventListener = function (type, handler, options) {
                const capture = typeof options === "boolean"
                    ? options
                    : Boolean(options && options.capture);
                const existing = capturedListeners.find(record =>
                    record.target === target &&
                    record.type === type &&
                    record.originalHandler === handler &&
                    record.capture === capture);

                if (existing) {
                    EventTarget.prototype.addEventListener.call(target, type, existing.handler, options);
                    return;
                }

                const once = Boolean(options && typeof options === "object" && options.once);
                const record = {
                    target,
                    type,
                    originalHandler: handler,
                    capture,
                    options,
                    once,
                    fired: false,
                    handler
                };

                if (once) {
                    record.handler = function (event) {
                        record.fired = true;
                        if (typeof handler === "function")
                            return handler.call(this, event);
                        return handler.handleEvent.call(handler, event);
                    };
                }

                capturedListeners.push(record);
                EventTarget.prototype.addEventListener.call(target, type, record.handler, options);
            };
        });

        restoreListenerCapture = () => {
            targets.forEach((target, index) => {
                const descriptor = descriptors[index];
                if (descriptor) Object.defineProperty(target, "addEventListener", descriptor);
                else delete target.addEventListener;
            });
        };
    };

    const stopCapture = () => {
        if (!restoreListenerCapture) return [];
        restoreListenerCapture();
        restoreListenerCapture = null;
        const result = capturedListeners;
        capturedListeners = [];
        return result;
    };

    const deactivateListeners = view => {
        if (!view || !view.listenersActive) return;
        view.listeners.forEach(record => {
            record.target.removeEventListener(record.type, record.handler, record.options);
        });
        view.listenersActive = false;
    };

    const activateListeners = view => {
        if (!view || view.listenersActive) return;
        view.listeners.forEach(record => {
            if (record.once && record.fired) return;
            record.target.addEventListener(record.type, record.handler, record.options);
        });
        view.listenersActive = true;
    };

    const disposeListeners = view => {
        if (!view) return;
        deactivateListeners(view);
        view.listeners = [];
    };

    const isExecutableClassicScript = script => {
        const type = (script.getAttribute("type") || "").trim().toLowerCase();
        return type === "" || type === "text/javascript" || type === "application/javascript";
    };

    const fetchView = async (key, signal) => {
        const response = await nativeFetch(PATHS[key], {
            credentials: "same-origin",
            cache: "no-store",
            headers: { "Accept": "text/html", "X-PharmaHex-Tab": "1" },
            signal
        });

        if (response.redirected)
            return { leave: response.url, leaveReason: "server-redirect" };
        if (!response.ok) throw new Error("Page request returned HTTP " + response.status);

        const html = await response.text();
        parser.documentElement.innerHTML = html;

        const doc = parser;
        const freshMain = doc.getElementById("pageContent");
        const startMarker = doc.getElementById("pharmahexPageScriptsStart");
        const endMarker = doc.getElementById("pharmahexPageScriptsEnd");

        if (!freshMain || !startMarker || !endMarker ||
            freshMain.dataset.pharmahexTab !== key) {
            return { leave: PATHS[key], leaveReason: "unexpected-page" };
        }
        if (doc.body.dataset.pharmahexOwner !== owner) {
            return { leave: PATHS[key], leaveReason: "owner-changed" };
        }

        const nodes = Array.from(freshMain.childNodes).filter(node =>
            !(node.nodeType === Node.ELEMENT_NODE && node.id === "pageSkeleton"));
        const view = describe(key, doc, nodes);
        const scripts = [];
        const scriptsToRemove = new Set();

        const collectScript = script => {
            if (!isExecutableClassicScript(script)) {
                const type = (script.getAttribute("type") || "").trim().toLowerCase();
                if (type === "module" || type === "text/ecmascript" ||
                    type === "application/ecmascript") {
                    throw new Error("This tab contains a script type that requires normal page navigation.");
                }
                return;
            }

            if (script.async || script.defer || script.noModule || script.integrity) {
                throw new Error("This tab contains a script attribute that cannot be safely replayed.");
            }

            const src = script.getAttribute("src");
            if (src) {
                const scriptUrl = new URL(src, window.location.href);
                if (scriptUrl.origin !== window.location.origin) {
                    throw new Error("Cross-origin page scripts require normal page navigation.");
                }
            }

            scripts.push(script);
            scriptsToRemove.add(script);
        };

        try {
            nodes.forEach(node => {
                if (node.nodeType !== Node.ELEMENT_NODE) return;
                if (node.matches("script")) collectScript(node);
                node.querySelectorAll("script").forEach(collectScript);
            });

            for (let node = startMarker.nextElementSibling;
                 node && node !== endMarker;
                 node = node.nextElementSibling) {
                if (node.matches("script")) collectScript(node);
            }
        } catch (error) {
            log("page uses unsupported script behavior; falling back", key, error.message);
            return { leave: PATHS[key] };
        }

        scriptsToRemove.forEach(script => script.remove());

        const fragment = parser.createDocumentFragment();
        nodes.forEach(node => {
            if (!(node.nodeType === Node.ELEMENT_NODE && scriptsToRemove.has(node)))
                fragment.appendChild(node);
        });
        parser.documentElement.innerHTML = "";

        const sources = await Promise.all(scripts.map(async script => {
            const src = script.getAttribute("src");
            if (!src) return script.textContent || "";

            const result = await nativeFetch(src, {
                credentials: "same-origin",
                cache: "no-store",
                signal
            });
            if (result.redirected || !result.ok)
                throw new Error("Page script request failed with HTTP " + result.status);
            return result.text();
        }));

        view.fragment = fragment;
        view.needsLogoutBridge = true;
        view.sources = sources;
        return { view };
    };

    const runScripts = view => {
        if (!view.sources) return;

        startCapture();
        try {
            view.sources.forEach(source => {
                const script = document.createElement("script");
                // Each page script gets its own lexical scope. This avoids global
                // const/let redeclaration errors when a refreshed page is replayed.
                script.textContent = "(function () {\n" + source + "\n}).call(window);";
                document.body.appendChild(script);
                script.remove();
            });
        } finally {
            view.listeners = stopCapture();
            view.listenersActive = true;
        }

        view.sources = null;
    };

    const bridgeLogout = view => {
        const headerForm = document.querySelector("#profileMenu form");
        if (!view.needsLogoutBridge || !headerForm) return;

        view.needsLogoutBridge = false;
        view.fragment?.querySelectorAll("form[action*='Logout']").forEach(form => {
            form.addEventListener("submit", event => {
                event.preventDefault();
                headerForm.requestSubmit();
            });
        });
    };

    const park = () => {
        const view = views.get(current);
        if (!view) return;

        // Inactive cached pages must not keep global handlers listening.
        deactivateListeners(view);
        view.fragment = document.createDocumentFragment();
        contentNodes().forEach(node => view.fragment.appendChild(node));
    };

    const markNavigation = key => {
        document.querySelectorAll(".home-mobile-nav-item, .sidebar-link").forEach(link => {
            const active = keyForUrl(link.href) === key;
            link.classList.toggle(
                link.classList.contains("sidebar-link") ? "active" : "is-active",
                active);
        });
    };

    const closeMenus = () => {
        document.getElementById("appSidebar")?.classList.remove("is-open");
        document.getElementById("sidebarOverlay")?.classList.remove("is-visible");
        document.body.classList.remove("sidebar-open");
        document.getElementById("profileMenu")?.setAttribute("hidden", "");
        document.getElementById("profileTrigger")?.setAttribute("aria-expanded", "false");
    };

    const hideSkeleton = () => {
        document.documentElement.classList.remove("page-skeleton-visible");
        document.getElementById("globalPageProgress")?.classList.remove("is-active");
        main.setAttribute("aria-busy", "false");
    };

    // Keep the memory footprint bounded. Every supported page can be cached,
    // but only the 12 most recently used page snapshots remain resident.
    const trimCache = (keepKey = current) => {
        while (views.size > maxCachedPages) {
            const candidates = Array.from(views.entries())
                .filter(([key]) => key !== keepKey)
                .sort((a, b) => (a[1].lastUsed || 0) - (b[1].lastUsed || 0));
            if (candidates.length === 0) break;

            const [oldestKey, oldestView] = candidates[0];
            disposeListeners(oldestView);
            oldestView.fragment = null;
            oldestView.sources = null;
            views.delete(oldestKey);
            log("cache evicted (least recently used)", oldestKey);
        }
    };

    const attach = view => {
        pageClasses(document.body).forEach(name => document.body.classList.remove(name));
        view.bodyClasses.forEach(name => document.body.classList.add(name));
        document.title = view.title;

        const topbar = document.querySelector("[data-page-title-key]");
        if (topbar) {
            topbar.textContent = view.topbarText;
            topbar.dataset.pageTitleKey = view.titleKey;
        }

        const skeleton = document.getElementById("pageSkeleton");
        if (skeleton) skeleton.dataset.pageType = view.skeletonType;

        bridgeLogout(view);
        main.appendChild(view.fragment);
        view.fragment = null;

        current = view.key;
        view.lastUsed = Date.now();
        hideSkeleton();
        if (view.sources) runScripts(view);
        else activateListeners(view);
        window.pharmaFlowLanguage?.apply(window.pharmaFlowLanguage.get());
        window.dispatchEvent(new CustomEvent("pharmahex:tabactivated", {
            detail: { key: view.key }
        }));
        markNavigation(view.key);
        trimCache(current);
    };

    const fullLoad = url => {
        views.clear();
        window.location.assign(url);
    };

    const hasUnsavedInput = () => {
        const active = document.activeElement;
        if (active && main.contains(active) &&
            active.matches("input, textarea, select")) return true;

        return Array.from(main.querySelectorAll("input, textarea, select")).some(field => {
            if (field.type === "file") return field.files.length > 0;
            if (field.type === "hidden" || !field.closest("form[method='post' i]")) return false;
            if (field.type === "checkbox" || field.type === "radio")
                return field.checked !== field.defaultChecked;

            if (field.tagName === "SELECT") {
                const hasDefaultSelection = Array.from(field.options).some(option => option.defaultSelected);
                return hasDefaultSelection &&
                    Array.from(field.options).some(option => option.selected !== option.defaultSelected);
            }

            return field.value !== field.defaultValue;
        });
    };

    const captureUiState = () => ({
        scrollY: window.scrollY,
        searches: Array.from(main.querySelectorAll("input[type='search'][id]"))
            .filter(input => input.value)
            .map(input => [input.id, input.value]),
        filter: main.querySelector("[data-filter].is-active")?.dataset.filter || ""
    });

    const restoreUiState = state => {
        state.searches.forEach(([id, value]) => {
            const input = document.getElementById(id);
            if (!input) return;
            input.value = value;
            input.dispatchEvent(new Event("input", { bubbles: true }));
        });

        if (state.filter && state.filter !== "all") {
            main.querySelector('[data-filter="' + CSS.escape(state.filter) + '"]')?.click();
        }
        scrollToY(state.scrollY);
    };

    const refresh = async key => {
        const view = views.get(key);
        if (!view || view.refreshing) return;

        view.refreshing = true;
        const versionAtStart = dataVersion;
        const controller = new AbortController();
        const timeout = window.setTimeout(() => controller.abort(), 15000);
        log("refresh start", key);

        try {
            const result = await fetchView(key, controller.signal);
            if (result.leave) {
                views.clear();
                const destination = result.leaveReason === "owner-changed"
                    ? (PATHS[current] || result.leave)
                    : result.leave;
                // A session/branch change invalidates every cached tab, even if
                // the user switched tabs while this validation request was pending.
                window.location.replace(destination);
                return;
            }

            if (versionAtStart !== dataVersion || current !== key ||
                views.get(key) !== view) return;

            if (result.view.signature === view.signature) {
                view.fetchedAt = Date.now();
                view.stale = false;
                log("refresh unchanged", key);
                return;
            }

            if (isBusy() || hasUnsavedInput()) {
                view.stale = true;
                return;
            }

            const state = captureUiState();
            disposeListeners(view);
            contentNodes().forEach(node => node.remove());
            views.set(key, result.view);
            attach(result.view);
            restoreUiState(state);
            log("refresh updated", key);
        } catch (error) {
            log("refresh failed", key, error?.message);
        } finally {
            window.clearTimeout(timeout);
            view.refreshing = false;
        }
    };

    const refreshIfNeeded = key => {
        const view = views.get(key);
        if (view && !view.refreshing &&
            (view.stale || Date.now() - view.fetchedAt >= config.staleAfterMs)) {
            refresh(key);
        }
    };

    const go = async (key, { push }) => {
        const ticket = ++navigation;
        loading?.abort();
        loading = null;

        const fallback = () => push
            ? fullLoad(PATHS[key])
            : window.location.reload();

        if (key === current) {
            if (document.documentElement.classList.contains("page-skeleton-visible"))
                scrollToY(views.get(current)?.scrollY || 0);
            hideSkeleton();
            markNavigation(key);
            return;
        }

        if (isBusy()) return fallback();

        closeMenus();
        let view = views.get(key);

        if (view && Date.now() - view.fetchedAt >= config.maxAgeMs) {
            disposeListeners(view);
            views.delete(key);
            view = null;
        }

        const leaving = views.get(current);
        if (leaving && !document.documentElement.classList.contains("page-skeleton-visible"))
            leaving.scrollY = window.scrollY;

        if (!view) {
            if (!navigator.onLine) {
                if (!push) return window.location.reload();
                window.pharmaFlowConnectivity?.requireOnline();
                return;
            }

            log("cache miss", key);
            const skeleton = document.getElementById("pageSkeleton");
            if (skeleton) skeleton.dataset.pageType = key === "dashboard" ? "dashboard" : "list";
            document.documentElement.classList.add("page-skeleton-visible");
            main.setAttribute("aria-busy", "true");
            markNavigation(key);
            scrollToY(0);

            const controller = new AbortController();
            loading = controller;
            const timeout = window.setTimeout(() => controller.abort(), 15000);

            try {
                const result = await fetchView(key, controller.signal);
                if (ticket !== navigation) return;
                if (result.leave) return fullLoad(result.leave);
                view = result.view;
            } catch (error) {
                if (ticket !== navigation) return;
                log("cache miss failed", key, error?.message);
                return fallback();
            } finally {
                window.clearTimeout(timeout);
                if (loading === controller) loading = null;
            }
        } else {
            view.lastUsed = Date.now();
            log("cache hit", key);
        }

        if (ticket !== navigation) return;

        park();
        views.set(key, view);
        if (push) window.history.pushState({ pharmahexTab: key }, "", PATHS[key]);

        attach(view);
        switchedAt = Date.now();
        scrollToY(view.scrollY);
        refreshIfNeeded(key);
    };

    const invalidate = () => {
        dataVersion++;
        views.forEach(view => { view.stale = true; });
        log("cache invalidated");
    };

    window.fetch = async (input, init) => {
        const response = await nativeFetch(input, init);

        try {
            const method = (init?.method || input?.method || "GET").toUpperCase();
            const url = new URL(input?.url || input, window.location.href);
            const path = url.pathname.toLowerCase();

            if (method !== "GET" && method !== "HEAD" &&
                response.ok && url.origin === window.location.origin &&
                !IGNORED_WRITES.some(prefix => path.startsWith(prefix))) {
                invalidate();
            }
        } catch {
            // Cache bookkeeping must never interfere with the actual request.
        }

        return response;
    };

    document.addEventListener("click", event => {
        if (event.defaultPrevented || event.button !== 0 ||
            event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;

        const link = event.target instanceof Element
            ? event.target.closest("a[href]")
            : null;
        if (!link || link.hasAttribute("download") ||
            (link.target && link.target.toLowerCase() !== "_self")) return;

        const key = keyForUrl(link.href);
        if (!key) return;

        // Tapping the active tab again keeps the existing manual-refresh behavior.
        if (key === current && !loading) {
            if (Date.now() - switchedAt < 800) event.preventDefault();
            return;
        }

        event.preventDefault();
        go(key, { push: true });
    }, true);

    window.addEventListener("popstate", () => {
        const key = keyForUrl(window.location.href);
        if (key) go(key, { push: false });
        else window.location.reload();
    });

    document.addEventListener("visibilitychange", () => {
        if (document.visibilityState === "visible") refreshIfNeeded(current);
    });

    window.addEventListener("pageshow", event => {
        if (!event.persisted) return;
        invalidate();
        refreshIfNeeded(current);
    });

    // Register the server-rendered initial page before its page-specific scripts run.
    views.set(current, describe(current, document, contentNodes()));
    window.history.scrollRestoration = "manual";
    window.history.replaceState(
        { ...(window.history.state || {}), pharmahexTab: current },
        "",
        window.location.href);

    window.PharmaHexTabCache = {
        invalidate,
        beginPageScripts: startCapture,
        endPageScripts: () => {
            const view = views.get(current);
            const listeners = stopCapture();
            if (view) {
                view.listeners = listeners;
                view.listenersActive = true;
            }
        }
    };
})();
