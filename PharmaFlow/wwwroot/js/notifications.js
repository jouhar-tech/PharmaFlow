(() => {
    const isSupported = () =>
        "serviceWorker" in navigator &&
        "PushManager" in window &&
        "Notification" in window;

    const antiForgeryToken = () =>
        document.querySelector('input[name="__RequestVerificationToken"]')?.value || "";
    const browserPushCard = document.getElementById("browserNotificationCard");
    const nativePushCard = document.getElementById("nativeFcmNotificationCard");
    const nativePushStatus = document.querySelector("[data-fcm-notification-status]");
    const nativeEnableButton = document.querySelector("[data-fcm-enable-button]");
    const nativeDisableButton = document.querySelector("[data-fcm-disable-button]");
    const nativeSettingsButton = document.querySelector("[data-fcm-open-settings-button]");
    let nativeFcmInitialized = false;

    const getFcmBridge = () => window.median?.firebaseMessaging || null;
    const nativePermissionPromptKey = "pharmahex-native-push-permission-requested-v1";
    const nativeOptInKey = "pharmahex-native-push-opt-in";
    const nativeOptOutKey = "pharmahex-native-push-opt-out";
    const isAuthenticatedAppSession =
        document.body?.dataset?.pharmahexAuthenticated === "true";
    let nativeRequestInProgress = false;
    let nativeRefreshInProgress = false;

    const invokeFcm = (method, options = {}) => new Promise((resolve, reject) => {
        const bridge = getFcmBridge();
        if (!bridge || typeof bridge[method] !== "function") {
            reject(new Error("Native Firebase notifications are not available in this app build."));
            return;
        }

        let completed = false;
        const timeout = window.setTimeout(() => {
            if (completed) return;
            completed = true;
            reject(new Error("The notification service did not respond. Please try again."));
        }, 15000);

        try {
            bridge[method]({
                ...options,
                callback: result => {
                    if (completed) return;
                    completed = true;
                    window.clearTimeout(timeout);
                    resolve(result || {});
                }
            });
        } catch (error) {
            if (completed) return;
            completed = true;
            window.clearTimeout(timeout);
            reject(error);
        }
    });

    const getNativePlatform = () =>
        /iPad|iPhone|iPod/i.test(navigator.userAgent) ? "ios" : "android";

    const setNativeEnabledUi = () => {
        if (nativePushStatus) {
            nativePushStatus.textContent = "Notifications are enabled on this device. PharmaHex can now deliver stock and savings alerts even when the app is closed.";
        }
        if (nativeEnableButton) nativeEnableButton.hidden = true;
        if (nativeDisableButton) {
            nativeDisableButton.hidden = false;
            nativeDisableButton.disabled = false;
        }
        if (nativeSettingsButton) nativeSettingsButton.hidden = true;
    };

    const setNativeDisabledUi = (
        message = "Notifications are off on this device. Enable them to receive PharmaHex alerts when the app is closed.",
        { showSettings = false } = {}
    ) => {
        if (nativePushStatus) nativePushStatus.textContent = message;
        if (nativeEnableButton) {
            nativeEnableButton.hidden = false;
            nativeEnableButton.disabled = false;
            nativeEnableButton.textContent = "Enable";
        }
        if (nativeDisableButton) nativeDisableButton.hidden = true;
        if (nativeSettingsButton) {
            nativeSettingsButton.hidden = !showSettings;
            nativeSettingsButton.disabled = false;
        }
    };

    const openNativeAppSettings = () => {
        const openSettings = window.median?.open?.appSettings;
        if (typeof openSettings !== "function") {
            if (nativePushStatus) {
                nativePushStatus.textContent = "Open your phone Settings → Apps → PharmaHex → Notifications, then allow notifications.";
            }
            return false;
        }

        try {
            // The user explicitly chose to enable notifications in system settings.
            // Preserve that intent so registration can complete when the app resumes.
            localStorage.setItem(nativeOptInKey, "true");
            openSettings();
            if (nativePushStatus)
                nativePushStatus.textContent = "Open PharmaHex notification settings and allow notifications. Return to the app when finished.";
            return true;
        } catch (error) {
            console.warn("Could not open PharmaHex app settings.", error);
            if (nativePushStatus) {
                nativePushStatus.textContent = "Open your phone Settings → Apps → PharmaHex → Notifications, then allow notifications.";
            }
            return false;
        }
    };

    const saveFcmDeviceToken = async token => {
        if (!token || typeof token !== "string")
            throw new Error("Firebase did not return a device token.");

        await postJson("/Notifications/RegisterFcmDevice", {
            token,
            platform: getNativePlatform(),
            permissionGranted: true
        });
    };

    const createNativeNotificationChannel = () => {
        const bridge = getFcmBridge();
        if (!bridge || typeof bridge.createChannel !== "function") return;

        invokeFcm("createChannel", {
            channelId: "pharmahex_alerts",
            channelName: "PharmaHex alerts",
            importance: "high"
        }).catch(() => {});
    };

    const registerNativeFcmDevice = async ({ sendTest = false } = {}) => {
        createNativeNotificationChannel();

        let result = await invokeFcm("getToken");
        if (!result.token)
            result = await invokeFcm("register");

        if (!result.token)
            throw new Error("Firebase did not generate a device token. Please try again.");

        await saveFcmDeviceToken(result.token);
        localStorage.setItem(nativeOptInKey, "true");
        localStorage.removeItem(nativeOptOutKey);
        setNativeEnabledUi();

        // A test push is best-effort; successful device registration is retained
        // even while the server-side Firebase credential is being configured.
        if (sendTest) {
            try {
                await postJson("/Notifications/Test", {});
            } catch (error) {
                console.info("Native device registered; test push is not available yet.", error);
            }
        }

        return true;
    };

    const requestNativeFcmPermission = async ({ automatic = false, permissionAlreadyChecked = false } = {}) => {
        if (!getFcmBridge() || nativeRequestInProgress) return false;

        nativeRequestInProgress = true;
        if (automatic) {
            // Set before invoking the OS so a page refresh or bridge callback
            // cannot trigger the native prompt repeatedly.
            localStorage.setItem(nativePermissionPromptKey, "true");
        } else {
            // Manual Enable means the user has explicitly asked for alerts.
            localStorage.setItem(nativePermissionPromptKey, "true");
            localStorage.setItem(nativeOptInKey, "true");
            localStorage.removeItem(nativeOptOutKey);
        }

        if (nativeEnableButton) nativeEnableButton.disabled = true;
        if (nativeSettingsButton) nativeSettingsButton.hidden = true;
        if (nativePushStatus) {
            nativePushStatus.textContent = automatic
                ? "Choose Allow on the system notification prompt to receive PharmaHex alerts."
                : "Checking notification permission...";
        }

        try {
            let permission = permissionAlreadyChecked ? { granted: false } : await invokeFcm("checkPermission");

            if (!permission.granted) {
                if (nativePushStatus)
                    nativePushStatus.textContent = "Waiting for your notification permission...";
                permission = await invokeFcm("requestPermission");
            }

            if (!permission.granted) {
                setNativeDisabledUi(
                    "Notifications are not allowed on this device. You can enable them later in your phone settings.",
                    { showSettings: true }
                );
                return false;
            }

            return await registerNativeFcmDevice({ sendTest: !automatic });
        } catch (error) {
            console.error("PharmaHex native notification setup failed.", error);
            setNativeDisabledUi(
                error?.message || "Notifications could not be enabled. Please try again.",
                { showSettings: localStorage.getItem(nativePermissionPromptKey) === "true" }
            );
            return false;
        } finally {
            nativeRequestInProgress = false;
            if (nativeEnableButton && !nativeEnableButton.hidden)
                nativeEnableButton.disabled = false;
        }
    };

    const refreshNativeFcmRegistration = async () => {
        const bridge = getFcmBridge();
        if (!bridge || nativeRefreshInProgress || nativeRequestInProgress) return false;

        nativeRefreshInProgress = true;

        if (nativePushCard) nativePushCard.hidden = false;
        if (browserPushCard) browserPushCard.hidden = true;

        try {
            if (localStorage.getItem(nativeOptOutKey) === "true") {
                setNativeDisabledUi("Notifications are turned off in PharmaHex on this device. Tap Enable whenever you want to receive alerts again.");
                return false;
            }

            const permission = await invokeFcm("checkPermission");

            if (!permission.granted) {
                const alreadyPrompted =
                    localStorage.getItem(nativePermissionPromptKey) === "true";

                // Android 13+ and iOS can show a native permission prompt.
                // Older Android versions may grant notification permission
                // automatically and therefore do not display a system dialog.
                if (!alreadyPrompted && isAuthenticatedAppSession) {
                    return await requestNativeFcmPermission({
                        automatic: true,
                        permissionAlreadyChecked: true
                    });
                }

                setNativeDisabledUi(
                    alreadyPrompted
                        ? "Notifications are currently blocked. Tap Open Settings to allow PharmaHex notifications on this phone."
                        : "Enable notifications to receive PharmaHex stock, expiry and customer reminder alerts.",
                    { showSettings: alreadyPrompted }
                );
                return false;
            }

            // A granted OS permission means notifications are already allowed.
            // Register/sync the FCM token automatically; do not demand a second
            // in-app Enable tap after the user enabled notifications in Android Settings.
            if (nativePushStatus)
                nativePushStatus.textContent = "Notifications are allowed. Connecting this phone to PharmaHex...";
            return await registerNativeFcmDevice();
        } catch (error) {
            console.warn("PharmaHex native notification registration could not be synced.", error);
            setNativeDisabledUi(
                error?.message || "PharmaHex could not connect this phone to notifications. Tap Enable to try again.",
                { showSettings: localStorage.getItem(nativePermissionPromptKey) === "true" }
            );
            return false;
        } finally {
            nativeRefreshInProgress = false;
        }
    };

    const enableNativeFcm = async () => {
        if (!getFcmBridge()) {
            alert("Native Firebase notifications are not available in this app build. Rebuild the Median app with Firebase Cloud Messaging enabled.");
            return false;
        }

        return requestNativeFcmPermission({ automatic: false });
    };

    const disableNativeFcm = async () => {
        if (nativeDisableButton) nativeDisableButton.disabled = true;

        try {
            const result = await invokeFcm("getToken").catch(() => ({}));
            if (result.token) {
                await postJson("/Notifications/UnregisterFcmDevice", { token: result.token });
            }

            await invokeFcm("deleteToken");
            localStorage.removeItem(nativeOptInKey);
            localStorage.setItem(nativeOptOutKey, "true");
            setNativeDisabledUi("Native notifications are turned off on this device.");
            return true;
        } catch (error) {
            console.error("PharmaHex native notification disable failed.", error);
            if (nativePushStatus)
                nativePushStatus.textContent = error?.message || "Notifications could not be turned off. Please try again.";
            return false;
        } finally {
            if (nativeDisableButton) nativeDisableButton.disabled = false;
        }
    };

    const handleNativeFcmLogout = () => {
        document.querySelectorAll('form[action*="/Account/Logout"], form[action*="Account/Logout"]').forEach(form => {
            form.addEventListener("submit", async event => {
                if (!getFcmBridge() || form.dataset.nativeFcmLogoutStarted === "true")
                    return;

                event.preventDefault();
                form.dataset.nativeFcmLogoutStarted = "true";

                try {
                    const result = await invokeFcm("getToken").catch(() => ({}));
                    if (result.token) {
                        await postJson("/Notifications/UnregisterFcmDevice", { token: result.token });
                    }
                    await invokeFcm("deleteToken").catch(() => {});
                } catch (error) {
                    console.warn("Could not unlink this native notification device before logout.", error);
                } finally {
                    form.submit();
                }
            });
        });
    };

    const activateNativeFcmUi = () => {
        if (nativeFcmInitialized || !getFcmBridge()) return;
        nativeFcmInitialized = true;

        if (nativePushCard) nativePushCard.hidden = false;
        if (browserPushCard) browserPushCard.hidden = true;

        nativeEnableButton?.addEventListener("click", enableNativeFcm);
        nativeDisableButton?.addEventListener("click", disableNativeFcm);
        nativeSettingsButton?.addEventListener("click", openNativeAppSettings);
        handleNativeFcmLogout();
        refreshNativeFcmRegistration();

        // Users may grant/revoke permission in Android Settings while PharmaHex
        // is backgrounded. Re-check it when they return to the app.
        const refreshWhenAppReturns = () => {
            if (document.visibilityState === "visible")
                refreshNativeFcmRegistration();
        };

        document.addEventListener("visibilitychange", refreshWhenAppReturns);
        window.addEventListener("focus", refreshWhenAppReturns);
        window.addEventListener("pageshow", refreshWhenAppReturns);
    };

        const base64UrlToBytes = value => {
        const normalized = value.replace(/-/g, "+").replace(/_/g, "/");
        const padded = normalized.padEnd(Math.ceil(normalized.length / 4) * 4, "=");
        const raw = window.atob(padded);
        return Uint8Array.from(raw, char => char.charCodeAt(0));
    };

    const postJson = async (url, payload) => {
        const token = antiForgeryToken();
        if (!token) throw new Error("Notification security token is missing.");

        const response = await fetch(url, {
            method: "POST",
            credentials: "same-origin",
            headers: {
                "Content-Type": "application/json",
                "RequestVerificationToken": token,
                "X-Requested-With": "XMLHttpRequest"
            },
            body: JSON.stringify(payload)
        });

        if (!response.ok)
            throw new Error("Notification request failed (" + response.status + ").");

        return response;
    };

    // Install Median's page-ready callback only after all FCM and HTTP helpers
    // have been initialized, so an early bridge callback cannot hit a TDZ.
    window.median_library_ready = activateNativeFcmUi;
    if (window.median) activateNativeFcmUi();

    const saveCurrentSubscription = async subscription => {
        const json = subscription.toJSON();

        if (!json.endpoint || !json.keys?.p256dh || !json.keys?.auth)
            throw new Error("The browser returned an incomplete notification subscription.");

        await postJson("/Notifications/Subscribe", {
            endpoint: json.endpoint,
            p256dh: json.keys.p256dh,
            auth: json.keys.auth
        });
    };

    const setEnabledUi = () => {
        document.querySelectorAll("[data-notification-button]").forEach(element => {
            element.classList.add("is-enabled");
        });

        document.querySelectorAll("[data-notification-status]").forEach(status => {
            status.textContent = "Browser notifications are enabled on this device. Scheduled stock and savings reminders can now be delivered here.";
        });

        document.querySelectorAll("[data-notification-enable-button]").forEach(button => {
            button.hidden = true;
        });
        document.querySelectorAll("[data-notification-disable-button]").forEach(button => {
            button.hidden = false;
            button.disabled = false;
        });
    };

    const setDisabledUi = () => {
        document.querySelectorAll("[data-notification-button]").forEach(element => {
            element.classList.remove("is-enabled");
        });

        document.querySelectorAll("[data-notification-status]").forEach(status => {
            status.textContent = "Browser notifications are off on this device. You can still check live alerts on this page.";
        });

        document.querySelectorAll("[data-notification-enable-button]").forEach(button => {
            button.hidden = false;
            button.disabled = false;
            button.textContent = "Enable";
            button.setAttribute("aria-label", "Enable browser notifications");
        });
        document.querySelectorAll("[data-notification-disable-button]").forEach(button => {
            button.hidden = true;
            button.disabled = false;
        });
    };

    const ensureExistingSubscriptionSynced = async () => {
        if (!isSupported() || Notification.permission !== "granted") return false;

        const syncKey = "pharmaflow-notification-sync";
        const syncIntervalMs = 24 * 60 * 60 * 1000;
        const lastSync = Number(localStorage.getItem(syncKey) || "0");

        if (Number.isFinite(lastSync) && Date.now() - lastSync < syncIntervalMs)
            return false;

        try {
            const registration = await navigator.serviceWorker.ready;
            const subscription = await registration.pushManager.getSubscription();

            if (!subscription) return false;

            await saveCurrentSubscription(subscription);
            localStorage.setItem(syncKey, String(Date.now()));
            return true;
        } catch {
            return false;
        }
    };

    const enable = async () => {
        if (!isSupported()) {
            alert("Push notifications are not supported by this browser.");
            return false;
        }

        try {
            const permission = await Notification.requestPermission();

            if (permission !== "granted") {
                alert(
                    permission === "denied"
                        ? "Notifications are blocked. Please allow notifications in your browser settings."
                        : "Notifications were not enabled."
                );
                return false;
            }

            const publicKeyResponse = await fetch("/Notifications/PublicKey", {
                credentials: "same-origin",
                cache: "no-store"
            });

            if (!publicKeyResponse.ok)
                throw new Error("Push notification configuration is not available yet.");

            const { publicKey } = await publicKeyResponse.json();
            const registration = await navigator.serviceWorker.ready;

            let subscription = await registration.pushManager.getSubscription();
            let createdNewSubscription = false;

            if (!subscription) {
                subscription = await registration.pushManager.subscribe({
                    userVisibleOnly: true,
                    applicationServerKey: base64UrlToBytes(publicKey)
                });
                createdNewSubscription = true;
            }

            await saveCurrentSubscription(subscription);
            localStorage.setItem("pharmaflow-notification-sync", String(Date.now()));

            setEnabledUi();

            if (createdNewSubscription) {
                try {
                    await postJson("/Notifications/Test", {});
                } catch {
                    // Registration succeeded even if the immediate test delivery fails.
                }
            }

            return true;
        } catch (error) {
            console.error("PharmaFlow notification setup failed.", error);
            alert(error?.message || "Notifications could not be enabled. Please try again.");
            return false;
        }
    };

    const disable = async () => {
        if (!isSupported()) {
            setDisabledUi();
            return true;
        }

        try {
            const registration = await navigator.serviceWorker.ready;
            const subscription = await registration.pushManager.getSubscription();

            if (subscription) {
                const json = subscription.toJSON();
                if (!json.endpoint)
                    throw new Error("The current browser subscription has no endpoint.");

                // Deactivate this device on the server before removing the local browser subscription.
                await postJson("/Notifications/Unsubscribe", { endpoint: json.endpoint });
                await subscription.unsubscribe();
            }

            localStorage.removeItem("pharmaflow-notification-sync");
            setDisabledUi();
            return true;
        } catch (error) {
            console.error("PharmaFlow notification disable failed.", error);
            alert(error?.message || "Notifications could not be turned off. Please try again.");
            return false;
        }
    };

    const markEnabledButtons = () => {
        if (!isSupported() || Notification.permission !== "granted") return;

        navigator.serviceWorker.ready
            .then(registration => registration.pushManager.getSubscription())
            .then(subscription => {
                if (!subscription) return;
                setEnabledUi();
            })
            .catch(() => {});
    };

    const init = () => {
        if (getFcmBridge()) activateNativeFcmUi();

        const enableButtons = document.querySelectorAll("[data-notification-enable-button]");
        const disableButtons = document.querySelectorAll("[data-notification-disable-button]");

        if (!isSupported()) {
            document.querySelectorAll("[data-notification-status]").forEach(status => {
                status.textContent = "This browser does not support web push notifications. Your live alerts are still available on this page.";
            });
            enableButtons.forEach(button => {
                button.disabled = true;
                button.textContent = "Not supported";
            });
            disableButtons.forEach(button => {
                button.hidden = true;
            });
            return;
        }

        enableButtons.forEach(button => {
            button.addEventListener("click", () => enable());
        });
        disableButtons.forEach(button => {
            button.addEventListener("click", () => disable());
        });

        ensureExistingSubscriptionSynced();
        markEnabledButtons();
    };

    window.pharmaFlowNotifications = { enable, disable, isSupported };

    document.addEventListener("DOMContentLoaded", init);
})();
