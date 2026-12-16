# Стек, структура каталогов, маршруты и права

[Фронтенд](README.md)

## Tech Stack

| Tool | Version | Role |
|------|---------|------|
| React | 19 | UI framework |
| React Compiler | 1 | Automatic memoization (Babel pass, see below) |
| TypeScript | 7 (native Go compiler) | Type safety |
| Vite | 8 | Build tool + dev server |
| MUI (Material UI) | v9 | Component library |
| Emotion | 11 | CSS-in-JS (MUI peer) |
| React Router | v7 | Client-side routing |
| TanStack React Query | v5 | Server state management |
| MobX + mobx-react-lite | 6 | Local complex edit state (RolesSettingsPage, WarehouseEditPage) |
| @dnd-kit/core + sortable | — | Drag-and-drop (roles matrix, node tree, file lists) |
| @hey-api/openapi-ts | 0.97+ | OpenAPI → TypeScript codegen |
| notistack | 3 | Toast notifications |
| zxing-wasm | 3 | Barcode/QR decoding (WASM) |
| bwip-js | — | Barcode/DataMatrix rendering on `/print` |
| vite-plugin-pwa | 1 | PWA + service worker |
| Konva | — | Warehouse floor-plan canvas |
| sass-embedded | — | Sass support |
| use-double-tap | 1 | Double-tap gesture (camera focus on mobile) |

Build target is `chrome >= 49`. That is why a few modern CSS features (`aspect-ratio`) and browser APIs are
hand-rolled or feature-detected rather than used directly.

## React Compiler

React Compiler memoizes components automatically, in dev and in build alike. Manual `useMemo` / `useCallback`
are no longer the way to avoid re-renders — write the plain version and let the pass do it. Existing manual
memoization is kept as written (`react-hooks/preserve-manual-memoization`), so removing it is safe but not
urgent.

`eslint-plugin-react-hooks` carries the compiler's own rules, and its `recommended` set is what the project
lints against. **A lint error there means the compiler cannot safely optimize that component** — it is a
correctness signal, not style, and `eslint-disable` on those rules is the wrong fix.

The Babel peers (`@babel/core`, `@babel/plugin-transform-runtime`, `@babel/runtime`) are pinned to 7.x: npm
otherwise resolves them to 8.x and the install fails against the copy `@vitejs/plugin-legacy` already pulls in.

**MobX `observer` components opt out with a `"use no memo"` directive.** MobX relies on interior mutability:
the store reference is stable while its fields change, so the compiler does not see an observable read as a
dependency of the JSX cache. The component still subscribes and still re-renders, but returns the element
built during the first render — a permanently frozen subtree. The `react-hooks/incompatible-library` lint rule
does not detect this pattern, so the directive is the boundary, and it is required in every `observer` body:

```tsx
export default observer(function WarehouseCanvas() {
  "use no memo";
  ...
});
```

The line is drawn at reading observable fields, not at touching a store: a component that only passes a store
instance through context reads nothing observable and stays compiled.

The same interior-mutability trap applies to react-hook-form's `watch()` — use `useWatch({control, name})` in
components instead. That one the linter does catch.

## TypeScript tooling note

Two TypeScript packages are installed under aliases: `typescript` → `@typescript/typescript6` (because
`typescript-eslint`'s programmatic API declares a `typescript` peer range of `<6.1.0`), and the real TS 7
native compiler → `typescript-7`, used only for type-checking.

**Always type-check with `npm run typecheck`; never trust bare `tsc` / `npx tsc`.** Both aliased packages
declare a `tsc` bin, so `node_modules/.bin/tsc` resolves to whichever npm linked last — an install-order
artifact that can silently flip versions. `npx --package typescript-7 tsc` does not work either: npx resolves
`--package` by the package's own internal name, not the local alias key.

`strict` is `true` in `tsconfig.app.json` / `tsconfig.node.json`.

## Directory layering

`src/` is layered by *who is allowed to depend on whom*, not by file type. The directory listing itself is in
the repository; the rule is not.

- **`api/`** — generated from the backend OpenAPI schema (`npm run generate-api`). Never hand-edited, always
  committed. Everything else may import it; it imports nothing of ours.
- **`utils/`** — pure helpers with no React dependency (the one exception is `appEntityUtils.tsx`, which
  carries icons). Importable from anywhere, imports nothing above itself.
- **`services/`** — module-level singletons that must work *outside* the React tree (`apiClient`,
  `modalService`). Configured once from `main.tsx`.
- **`features/<domain>/`** — domain metadata and domain-specific presentational pieces that more than one page
  or component needs. This is where a domain's single source of truth lives (e.g. `catalog/catalogItemTypes.ts`);
  adding a backend enum value should mean editing exactly one file here.
- **`components/`** — reusable UI. Flat files for app-wide primitives, one subfolder per domain
  (`catalog/`, `files/`, `orders/`, `receipts/`, …) when a cluster of components belongs together. A component
  here must not import from `pages/`.
- **`pages/`** — route targets. A page's own subroutes live in a nested `pages/` folder beside it; a page's
  private components live beside the page file, and a section module's pages live under that module
  (`StoragePage/pages/…`, `SettingsPage/pages/…`). **One module's page tree must not import from another's** —
  shared pieces move down into `components/` or `features/` instead (`CardImage` and `marketplaceUtils` live in
  `components/marketplace/` because the marketplaces, operations and analytics pages all use them).
- **`navigation/`** — the one layer that sits above `pages/`: `mainNavConfig` imports every module's
  `*Config.tsx` and turns them into the sidebar tree and the route table (`buildNavRoutes`), and `navSection.ts`
  holds the `SectionConfig` vocabulary the configs import back as types. `App.tsx` and `MainAppBarLayout` read
  it; nothing in `components/` does — the nav UI (`components/MainNav/`, `layouts/SidebarLayout/`) takes the
  resolved tree as props.
- **`layouts/`** — shells that host an `<Outlet />` or a `children` slot and own nothing domain-specific.
- **`contexts/`** — providers. The context object and its consumer hook live in a `*Context.ts` file separate
  from the `*Provider.tsx` component, so the provider file exports only components (react-refresh rule). The
  same split applies to `CatalogItemDrawerHost` / `CatalogItemDrawerContext`.
- **`hooks/`** — hooks used by more than one page. A hook used by exactly one page stays with that page.

## Routing

`BrowserRouter` in `main.tsx`. Pages are lazy-loaded via `React.lazy` + `Suspense`. Access control is handled
by `ProtectedRoute` / `ProtectedRoutes`; unauthenticated users are redirected to `/login`, which carries the
whole current URL — path, query and hash — in `location.state.from` and returns them there after the login.
Page state lives in the query string, so a deep link survives the round trip intact.

Each layout owns a `Suspense` boundary around its own `<Outlet />`, and `App.tsx` keeps an outer one for the
routes that have no layout. React picks the nearest boundary, so a suspending page chunk never reaches past
its layout: the app bar stays on screen, and — the reason the inner boundary in `MainLayout` matters —
`RealtimeProvider`'s effects are not torn down, which would drop and re-open the stream on every cold chunk.
All of them render `RouteFallback`.

The `*Config.tsx` files are the source of truth for the paths and permissions of every page the sidebar links
to — `catalogConfig`, `storageConfig`, `operationsConfig`, `marketplacesConfig`, `organizationsConfig`,
`analyticsConfig`, `settingsConfig`. `@/navigation/mainNavConfig.tsx` joins them into one tree that yields both the nav
(the fixed left sidebar of `SidebarLayout` on desktop, `MainNavDrawer` on mobile) and the routes
(`buildNavRoutes`, see [frontend-components.md → Nav routes](navigation.md#nav-routes)). `App.tsx`
declares by hand only the routes outside the nav: `/`, `/profile`, `/scanner`, `/print/*`, `/login` and the 404.

> **Convention:** subroutes carry no `requiredPermission` of their own and are not gated at the route level —
> a section's permission gates the section's own route only. Sub-pages that need a stronger right
> (`integrations.edit`, `integrations.map`, `integrations.sync`) hide their actions with `useHasPermission`, and
> the server enforces it regardless.

## Checking permissions

One predicate answers the question everywhere: `hasPermission(granted, required, mode?)` from
`@/utils/permissions`. `required` is a single `PermissionName`, a list of them, or nothing; `mode` is `"any"`
(default) or `"all"`. **An absent or empty requirement means the route or item is open** — `requiredPermission`
is a filter, and an empty filter removes nothing, which matters because the route configs are generated.

`useHasPermission(required, mode?)` is the same function reading the user out of `AuthContext`; the places that
already hold a permission list — `navSection.ts`, `mainNavConfig.tsx` — call the pure function with it.
Nothing re-implements the check inline.

`useHasWarehousePermission(all, assigned, warehouseId)` is the warehouse-scoped form, and it is what gates any
UI acting on a single warehouse-bound entity: the unscoped permission passes everywhere, the `_assigned` one
only when `warehouseId` is in the user's `assignedWarehouseIds` (from `/api/auth/me`, on `AuthContext`). It
mirrors the server's `WarehouseScopedRule` exactly, so a button it shows is a request the server accepts.
Pass the id straight off the loaded entity — `undefined` (nothing loaded yet) reads as "no access", so the
control stays hidden rather than flashing. The plain `useHasPermission(["x.edit", "x.edit_assigned"])` is for
places with no single warehouse in hand, such as a «создать» button above a list.

`useIsAssignedToWarehouse(warehouseId)` is the assignment half on its own, for operations the server binds to
the warehouse for *everyone* — assembly is the case: picking physical stock needs the assignment even from a
holder of the unscoped `orders.edit`, so `OrderPage` composes it as `hasAssemblePermission && isAssigned`.
Do not express that as an empty `all` list to `useHasWarehousePermission`: an empty requirement means "open to
all" in `hasPermission`, and the check would pass for everyone.

A component whose controls hit two endpoint families with different requirements takes **two props**, one per
family — `AssemblyTaskAccordionItem` splits `canEditTask` (reassign, delete — `orders.edit` family) from
`canTransitionStatus` (advance, roll back, undo a fulfillment — warehouse-bound for everyone). Collapsing them
into one flag with `||` shows buttons that are certain to answer 403, whichever way the caller leans.

Two layouts nest inside each other. `MainLayout` is the shell every authenticated page shares — realtime
stream, service-worker update watcher, URL-synced state. `MainAppBarLayout` sits inside it and adds the visual
chrome: app bar, the navigation sidebar (`SidebarLayout`) and the page `Container`. `/scanner` and `/print/*` are children of `MainLayout` directly, so
they keep the stream and the shared providers but render full-bleed, with no app bar and no breadcrumbs.
