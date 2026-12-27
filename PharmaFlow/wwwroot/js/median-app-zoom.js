(() => {
    // Only affect the Median-wrapped app. Normal browser users keep their own zoom behavior.
    if (!document.documentElement.classList.contains("median-app")) return;

    const resetDelays = [0, 120, 360, 800];
    let resetTimers = [];
    let resetRun = 0;

    const applyDefaultWebViewZoom = () => {
        const webview = window.median?.webview;
        if (!webview || typeof webview.setZoom !== "function") return false;

        try {
            // Median documents 1.0 as the normal 100% WebView scale.
            webview.setZoom(1.0);
            return true;
        } catch (error) {
            console.warn("PharmaHex could not reset the native WebView zoom.", error);
            return false;
        }
    };

    const scheduleZoomReset = () => {
        resetTimers.forEach(timer => window.clearTimeout(timer));
        resetTimers = [];

        const currentRun = ++resetRun;
        resetDelays.forEach(delay => {
            const timer = window.setTimeout(() => {
                if (currentRun !== resetRun) return;
                applyDefaultWebViewZoom();
            }, delay);
            resetTimers.push(timer);
        });
    };

    // Keep any existing Median callbacks (notifications uses median_library_ready)
    // and add the zoom reset without replacing their behavior.
    const chainMedianCallback = name => {
        const previous = window[name];
        if (typeof previous === "function" && previous.__pharmaHexZoomResetWrapped) return;

        const wrapped = function (...args) {
            try {
                if (typeof previous === "function") {
                    return previous.apply(this, args);
                }
            } finally {
                scheduleZoomReset();
            }
        };

        wrapped.__pharmaHexZoomResetWrapped = true;
        window[name] = wrapped;
    };

    chainMedianCallback("median_library_ready");
    chainMedianCallback("median_app_resumed");

    // Cover initial load, browser/WebView restoration, native app resume, and
    // returning from Android system UI such as Settings or a permission prompt.
    scheduleZoomReset();

    window.addEventListener("pageshow", scheduleZoomReset);
    window.addEventListener("focus", scheduleZoomReset);
    document.addEventListener("visibilitychange", () => {
        if (document.visibilityState === "visible") {
            scheduleZoomReset();
        }
    });

    // Cached in-app pages do not trigger a full document load when reactivated.
    window.addEventListener("pharmahex:tabactivated", scheduleZoomReset);
})();
