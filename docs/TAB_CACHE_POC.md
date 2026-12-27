# PharmaHex tab-cache proof of concept

## Scope

This change expands the memory-only navigation cache to the authenticated pharmacy landing/list pages. It keeps the existing ASP.NET Core MVC routes and uses the current single WebView. It does not introduce WebView pooling, a new frontend framework, a database table, or persistent pharmacy-data storage.

The feature is enabled only when all of these are true:

- The request is an authenticated GET for a configured tab.
- The user has completed business setup and has the normal bottom navigation.
- The subscription filter has not marked the page as restricted.
- `Navigation:TabCache:Enabled` is true.

The allowlist covers `dashboard`, `stocks`, `expiry`, `lowstock`, `slowmoving`, `reorder`, `reports`, `customers`, `notifications`, `purchase`, `bills`, and `more`. It retains the 12 most recently used page snapshots in memory. Admin, branch switching, detail pages, and transactional/form routes continue using normal MVC navigation.

## Behavior

- First visit fetches and renders the normal MVC page.
- Returning to a visited tab reattaches its cached DOM from memory.
- Search input, filter selection, and scroll position are preserved where the page uses client-side state. Query-string/filter navigations and GET forms that perform a normal document navigation still reload normally.
- After the configured freshness interval, the active cached page is checked in the background.
- If the server-rendered content is unchanged, the live DOM is not replaced.
- If content changed and there is no active modal or unsaved form input, the page DOM is updated and the relevant UI state is restored.
- Successful same-origin Fetch API writes mark cached tabs stale. Normal form POSTs and non-cached navigation still perform a full page load, which naturally clears in-memory state.
- The cache owner is a one-way hash of the authenticated user, active profile/branch, and role. A mismatch or login redirect drops the cache and returns to a server-rendered page.
- Page-specific `window`/`document` handlers are suspended while a tab is parked, resumed when it becomes active, and removed when the page is replaced or evicted. One-time handlers are not re-registered after they have fired.

## Safety boundaries

- The cache is memory-only. It does not write pharmacy pages or data to localStorage, sessionStorage, IndexedDB, or the service-worker cache.
- The cache is disabled for expired/restricted subscriptions. Existing server-side subscription validation is not changed.
- Stock, bill, invoice, purchase, profile, branch-switch, and logout forms keep their normal MVC navigation and server validation.
- The bill-entry form, invoice-review flow, camera/scanner overlays, Add Stock modal, record detail pages, branch switching, and Admin screens are not treated as cached tabs. Navigation while a supported modal/scanner is open falls back to normal navigation.
- Non-tab URLs, query-string variants, unsupported script types, and script configurations that cannot be safely replayed fall back to normal full-page navigation.
- The existing service worker behavior is unchanged.

## Configuration

In `PharmaFlow/appsettings.json`:

```json
"Navigation": {
  "TabCache": {
    "Enabled": true,
    "Tabs": [ "dashboard", "stocks", "expiry", "lowstock", "slowmoving", "reorder", "reports", "customers", "notifications", "purchase", "bills", "more" ],
    "RefreshAfterSeconds": 30,
    "MaxAgeSeconds": 600,
    "MaxCachedPages": 12,
    "Debug": false
  }
}
```

Set `Enabled` to `false` and restart the ASP.NET application to disable the feature without removing the code. `Debug` writes cache hit/miss/refresh messages to the browser console; it does not log pharmacy records.

## Required verification before production

1. Run a .NET 10 Release build.
2. Test navigation across Dashboard, Stocks, Expiring Products, Low Stock, Slow Moving, Reorder List, Reports, Customers, Notifications, Purchase, Bills history, and More on an actual Android device inside the Median app.
3. Confirm the second visit does not show the page skeleton or issue a full document navigation.
4. Search/filter/scroll Stocks, switch away, return, and confirm state is preserved.
5. Add stock and verify Dashboard and Stocks show the new values.
6. Create a bill and verify stock quantities, today's sales, and low-stock indicators.
7. Scan/save a single-page invoice and a 2–3 page invoice; verify stock changes once and the review/camera workflow still works.
8. Test Android Back, camera open/close, offline mode, resume after backgrounding, session expiry, logout, and branch switching.
9. Switch between the two tabs at least 50 times and check responsiveness and memory stability.
10. Confirm expired users still get the original upgrade restrictions and do not receive tab-cache access.
11. Verify query-parameter filters, GET forms, branch switching, Admin and record-detail routes continue with their normal navigation.

Do not enable Purchase, More, or Bills history until the two-tab proof of concept passes these tests. Do not deploy until the full build and physical-device regression tests pass.

## Known limitations

- The first visit, app restart, app process termination, and all non-tab pages still load normally from the server.
- The 12 supported landing/list routes are cached; Admin, branch switching, record-detail and transactional/form routes intentionally remain normal navigations.
- The cache can show an already-rendered page while a background freshness check is pending. The server remains authoritative for every write.
- Browser/Chromium checks do not replace testing the actual Android WebView, Median lifecycle, Google sign-in, camera, or Supabase-backed workflows.
