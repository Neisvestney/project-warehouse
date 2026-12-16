# Сборка, кэширование, PWA и прокси

[Фронтенд](README.md)

## Build output and caching

Chunk filenames carry a content hash and the service worker precaches them, so the build config is
tuned so that an ordinary change invalidates as few chunks as possible.

**Reproducible dependency resolution.** `src/ProjectWarehouse.Server/Dockerfile` copies
`package-lock.json` alongside `package.json` and installs with `npm ci`. A lock-less `npm install`
re-resolves every `^` range at image build time; a different rolldown or Vite build changes chunk
boundaries and with them every hash, which wipes the whole service worker cache. With the lock in
place two independent installs produce byte-identical chunk names — on Linux and Windows alike.

**Vendor chunks** (`vendorGroups` in `vite.config.ts`). Packages tagged `$initial` — statically
reachable from the entry — are split per package family: react, emotion, mui, mui-x, mui-icons,
query, mobx, dnd, capacitor, plus a catch-all `vendor`. A group also claims the dependencies of the
modules it captures, so `priority` has to place each package ahead of its dependents: react and
emotion before mui, mui before the icon packages. Bumping one dependency then invalidates only its
own chunk.

The `$initial` tag is what keeps the initial payload small. Packages reached only through
`React.lazy` routes stay inside the route chunk; giving them vendor groups of their own makes them
statically reachable from the entry and adds them to the `modulepreload` set — konva, bwip-js and
`@mui/x-scheduler` alone amount to ~1.2 MB of first-load traffic.

**Shared app chunks** (`sharedGroup`). Modules under `api`, `components`, `configuration`,
`contexts`, `features`, `hooks`, `layouts`, `plugins`, `services` and `utils` that are used by two
or more chunks (`minShareCount: 2`) each get a chunk of their own, named `app-<path>`. Otherwise a
shared component is inlined into every route chunk importing it, and editing one header rewrites
every page.

**Chunk import maps** (`build.chunkImportMap`). Modern chunks import stable specifiers resolved by
the inline `importmap` in `index.html`; `importmap.json` contains the same mapping to hashed assets.
Dependency content changes leave importer filenames stable. Changes to the preload dependency set
participate in the importer hash, so a hashed URL cannot refer to different bytes across builds.
Vite must include the preload-hashing fixes from 8.3.5 and the stable module-ID fix from 8.3.6.

The legacy build uses a separate `systemjs-importmap`. Both maps resolve to emitted assets;
import-map indirection preserves the logical `modulepreload` set. Workbox precaches the modern
assets and revisions `index.html`, `importmap.json` and `importmap.legacy.json`, keeping the mappings
and their modern chunks together.

## PWA

`vite-plugin-pwa` with `registerType: "prompt"` — the user is prompted before an SW update, not auto-updated.

Workbox caching strategy:
- All static assets → precached (`globPatterns: ["**/*"]`)
- `*-legacy-*.js` → excluded from the precache via `globIgnores`, served by a `CacheFirst` runtime
  route (`legacy-assets`, 60 entries / 30 days). `@vitejs/plugin-legacy` emits a full second copy of
  every chunk, and a browser only ever executes one of the two builds; precaching both would double
  the download for every client. Legacy targets (`chrome >= 49`) still support service workers, so
  they populate that runtime cache on first load and keep working offline.
- `/api/*` → `NetworkOnly` (never cached)

Manifest: name "Project Warehouse", theme `#1976d2`, standalone display. The theme colour is
overridden per scheme by the `<meta name="theme-color">` tags described in
[Browser theme color](theme.md#browser-theme-color).

## Update checks

The browser fetches `sw.js` when the worker is registered and on navigations within scope. Client-side
routing is not a navigation, so a tab that stays open — the normal state of a warehouse terminal — would
otherwise never learn that a release shipped. Three triggers cover that, all going through
`checkForServiceWorkerUpdate()` in `services/serviceWorkerUpdate.ts`, which shares one 60 s throttle
across callers. The throttle window opens only after a check that actually reached the network, so a
failure on a flapping connection does not cost the next trigger its turn; concurrent callers join the
check already in flight rather than starting a second one:

- **A realtime reconnect after an outage.** `ServiceWorkerUpdateWatcher`, mounted inside
  `RealtimeProvider`, subscribes to `onReconnectedAfterOutage` — see
  [frontend-realtime.md](../frontend-realtime.md#outage-detection). The client is published into the server
  image, so a frontend release restarts the server and drops every stream; the reconnect is the first
  moment the new bundle is known to be served.
- **A 30-minute interval, plus becoming visible** (`usePeriodicUpdateCheck`, called in `App.tsx`) for tabs
  the reconnect trigger cannot reach — `/login`, `/scanner` and `/print` all live outside the realtime
  provider. The visibility half carries the weight: a hidden tab has its timers throttled to about one
  firing a minute, a frozen one runs none at all, and a machine returning from suspend collapses every
  missed period into one late firing, so the interval is least trustworthy exactly when a tab has been
  sitting idle the longest.
- **A React crash.** `ErrorBoundary` checks with `force: true`, bypassing the throttle, and skip-waits
  straight into the new worker if one installs.

A check that finds new bytes installs the worker and raises `needRefresh`, which is what `UpdatePrompt`
renders. Checks are cheap: an unchanged `sw.js` costs one small request and does nothing.

## `InstallPrompt` / `UpdatePrompt`

PWA lifecycle UI. `InstallPrompt` is driven by the `beforeinstallprompt` event (captured in
`utils/useInstallPrompt.ts`) and is surfaced on `HomePage` alongside the offline-ready indicator.
`UpdatePrompt` is mounted globally in `App.tsx` and calls `updateServiceWorker()` from `ServiceWorkerContext`
when a new SW version is waiting.

Every variant — both plaques and the modal dialog — is hidden under `@media print`, so an update that arrives
while the user is at `Ctrl+P` never lands on the sheet.

The plaques are positioned by `useFloatTop`, which returns a CSS `max(...)` expression built around the
`--app-bar-height` custom property. `MainAppBarLayout` sets that property on `documentElement` while it is
mounted and removes it on unmount, so a route without an app bar (`/login`, `/scanner`, `/print`) falls back
to the declared `0px` and the plaque sits at the top of the viewport. The property is the only channel
available: `UpdatePrompt` is mounted above the router in `App.tsx` and cannot see the layout tree. The height
itself comes from `MAIN_APP_BAR_HEIGHT`, exported by `MainAppBar` and also used for its own `Toolbar`. The
gap below the app bar is `useFloatTop`'s argument; the navigation sidebar passes `0` to sit flush under it.

The installing plaque floats over the page and carries nothing to click, so it fades out and lets clicks
through while the pointer is on it, via `useFadeOnHover`. The plaque shown after "Отложить" keeps its
pointer events: its button is the only way left to apply an update the user has already deferred.

The hook is JavaScript rather than a `:hover` rule because `pointer-events: none` removes the element from
hit testing, which unapplies the very rule that set it. It watches `pointermove` on the document to know when
the pointer has left the rect, restores on `pointerleave` when the pointer leaves the window entirely, and
falls back to a 2 s timer for a non-mouse pointer, which delivers an enter and nothing after it.

## Dev Proxy

Vite (`vite.config.ts`) proxies `/api/*`, `/openapi/*` and `/scalar/*` to the backend at
`https://localhost:7095`. This means frontend code can call `/api/auth/login` without CORS or hardcoded URLs.

## Path Alias

`@` → `./src`. Import as `import foo from "@/utils/qrTools"`.
