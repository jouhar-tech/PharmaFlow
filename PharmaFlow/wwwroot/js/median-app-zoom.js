(() => {
    // Median can retain a WebView zoom level even after page pinch zoom is
    // disabled in the viewport meta tag. Reset the native WebView to 100%
    // whenever the app page is first displayed or resumed.
    if (!document.documentElement.classList.contains("median-app")) return;

    const applyDefaultWebViewZoom = () => {
        const webview = window.median?.webview;
        if (!webview || typeof webview.setZoom !== "function") return false;

        try {
            webview.setZoom(1.0);
            return true;
        } catch (error) {
            console.warn("PharmaHex could not reset the native WebView zoom.", error);
            return false;
        }
    };

    const scheduleZoomReset = () => {
        window.requestAnimationFrame(() => {
            applyDefaultWebViewZoom();
        });
    };

    // notifications.js also uses this Median-ready callback. Preserve it so
    // notification registration continues to initialise normally.
    const previousMedianReady = window.median_library_ready;
    window.median_library_ready = function (...args) {
        try {
            if (typeof previousMedianReady === "function") {
                previousMedianReady.apply(this, args);
            }
        } finally {
            scheduleZoomReset();
        }
    };

    // The bridge may already be available by the time this script is loaded.
    scheduleZoomReset();

    // Re-apply after native app resume, when a retained WebView scale may
    // otherwise leave the page magnified and clipped.
    window.addEventListener("pageshow", scheduleZoomReset);
    document.addEventListener("visibilitychange", () => {
        if (document.visibilityState === "visible") {
            scheduleZoomReset();
        }
    });
})();
