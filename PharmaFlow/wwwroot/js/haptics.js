(() => {
    "use strict";

    const VIBRATION_DURATION_MS = 12;
    const MIN_VIBRATION_INTERVAL_MS = 55;

    // Native controls, navigation, custom ARIA controls and common clickable
    // option/card patterns used throughout PharmaHex.
    const INTERACTIVE_SELECTOR = [
        "button",
        "a[href]",
        "input[type='button']",
        "input[type='submit']",
        "input[type='reset']",
        "input[type='checkbox']",
        "input[type='radio']",
        "select",
        "summary",
        "label",
        "[role='button']",
        "[role='option']",
        "[role='menuitem']",
        "[role='tab']",
        "[role='switch']",
        "[role='radio']",
        "[role='checkbox']",
        "[onclick]",
        "[data-bs-toggle]",
        "[data-haptic]",
        ".dropdown-item",
        ".list-group-item-action",
        ".clickable",
        ".inventory-add-item-option",
        ".home-mobile-quick-action",
        ".home-desktop-action"
    ].join(",");

    let lastVibrationAt = 0;
    let enabled = true;

    const supportsVibration =
        typeof navigator !== "undefined" &&
        typeof navigator.vibrate === "function";

    function isControlAvailable(control) {
        if (!control || control.matches(":disabled, [aria-disabled='true']"))
            return false;

        if (control.closest(
            "[hidden], [inert], [aria-hidden='true'], [aria-disabled='true'], [data-haptic='off'], .no-haptic"
        )) {
            return false;
        }

        // A normal text-field label is not an action. Checkbox/radio labels are.
        if (control.tagName === "LABEL") {
            const associatedInput = control.control;
            if (!associatedInput ||
                !["checkbox", "radio"].includes(associatedInput.type)) {
                return false;
            }
        }

        return true;
    }

    function tap() {
        if (!enabled || !supportsVibration)
            return false;

        const now = typeof performance !== "undefined"
            ? performance.now()
            : Date.now();

        // Prevent double pulses from label -> input activation and nested
        // controls while still allowing quick repeated taps on quantity buttons.
        if (now - lastVibrationAt < MIN_VIBRATION_INTERVAL_MS)
            return false;

        lastVibrationAt = now;

        try {
            return navigator.vibrate(VIBRATION_DURATION_MS) === true;
        } catch {
            // Vibration is optional and must never interrupt a user action.
            return false;
        }
    }

    document.addEventListener("click", event => {
        // The Vibration API requires a real user interaction. Ignore synthetic
        // clicks triggered by scripts or automated page updates.
        if (!event.isTrusted || !supportsVibration)
            return;

        const target = event.target;
        if (!(target instanceof Element))
            return;

        const control = target.closest(INTERACTIVE_SELECTOR);
        if (!isControlAvailable(control))
            return;

        tap();
    }, { capture: true, passive: true });

    // Leave an opt-out hook for accessibility preferences or future settings.
    window.pharmaHexHaptics = Object.freeze({
        enable() { enabled = true; },
        disable() { enabled = false; },
        isEnabled() { return enabled && supportsVibration; },
        tap
    });
})();
