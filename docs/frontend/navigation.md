# Панель приложения, поиск и навигация

[Фронтенд](README.md)

## Layout & tables

[Таблицы и строки](tables.md) · [Фильтры и массовые действия](lists.md) · [Загрузка](loading.md)

## `MainAppBar`

Thin top bar: brand, global search (double Shift), user menu, and on mobile (below md) the burger that opens
`MainNavDrawer`. It carries no navigation links — those live in the sidebar. The bar spans the full width;
only the page content under it is capped, at `CONTENT_MAX_WIDTH` in `MainAppBarLayout` — `1920 - SIDEBAR_WIDTH`,
so on a 1920px screen the content takes the whole width beside the sidebar and on a wider one stops growing.

The whole navigation tree — and with it the route table of every page it links to — is declared once in
`@/navigation/mainNavConfig.tsx`. `mainNavBlocks` is a list of blocks, each one becoming a
divider-separated `SidebarNavSection`, and a block is a list of nodes. Every node carries a `NavModule`
(`basePath` + `sections: SectionConfig[]`, from the module's `*Config.tsx`):

- `rows` — the module's sections laid out as rows of the block (Каталог, Склад, Операции, Маркетплейсы), with
  an optional `showIf` over the permission list that hides the rows from the nav only;
- `group` — the module's sections folded into one collapsible group with its own `label` and `icon` (Аналитика,
  Настройки). Nested groups of the module are flattened into the group's children.

A module with `basePath: ""` mounts its sections at the root (`/catalog`, `/marketplaces`) — that is how a
standalone page is declared.

`resolveMainNav(permissions)` runs every section through `toNavItems` (permission and `showIf` filtering), drops
a group with no visible children and a block with no visible rows. `MainAppBarLayout` resolves the tree and
hands it both to `SidebarLayout` and to `MainAppBar` for the drawer. Routes come from the same blocks — see
[Nav routes](#nav-routes).

## Seasonal decorations

`SeasonalProvider` resolves recurring seasons using the device's local date. It refreshes at local
midnight, on window focus and when the tab becomes visible. `features/seasonal/seasons.ts` defines
inclusive month/day ranges, including ranges crossing January 1. There are no manual overrides.

`SeasonalDecorationSlot` maps each season to optional `background`, `appBar` and `brand` components.
To add a seasonal effect, register its dates in `seasons.ts` and its components in the slot registry;
the navigation and layout consume those generic slots. Concurrent seasons render their own components.

The New Year season runs from November 25 through January 14. `MainAppBarLayout` hosts its
pointer-transparent snowfall; `MainAppBar` carries a light garland, and `MainNavBrand` places
an SVG hat tilted over the brand mark's right ear, shifted toward the centre with its tip hanging outward,
including on the login page.
Styled roots and keyframes live in `newYearStyles.ts`; their scheme selector and `sm` breakpoint
follow the MUI theme used by the rest of the shell.
Snow occupies the shell's full document height and scrolls with it, in a local background layer behind
page content and navigation. Each snowflake travels from above the layer to below its bottom edge, so
animation loops occur outside the visible layer. A `ResizeObserver` adjusts the travel distance and particle
count to the document height; animation duration scales with travel distance to keep falling speed stable.
Snowflakes are blue in the light scheme and white in the dark scheme. Every 900 pixels of height add 44 particles;
small screens render half the particles and half the garland bulbs. `prefers-reduced-motion` hides the snowfall and
keeps the garland static; print hides the decorations. Scanner and print routes have no snowfall.

## `AppEvents` calendar highlights

`features/calendar/calendarDayHighlights.ts` defines highlighted dates, their labels and appearance.
Month and day are one-based; an omitted year repeats the rule annually, while a supplied year limits
it to that year. The first matching rule wins, so put specific exceptions before recurring rules.
Highlights are independent of the current season; December 31 has a tree background and a gold inset border.

The month grid and mobile cards share matching and appearance. Appearance accepts only background
and shadow properties, preserving cell dimensions; the mobile label shares the single-line date heading.
Print omits decorative backgrounds and shadows.

The scheduler has no day-cell slot. `components/calendar/calendarDayHighlightStyles.ts` isolates its
public-class selectors, while `calendarDayHighlightUtils.ts` calculates visible cells, including
adjacent months, the first weekday and weekend visibility. Leap dates match only when present in the grid.

## `GlobalSearchModal`

Text search over `/api/commoncontent/search` — up to 10 entities of every searchable type, ranked by relevance on
the server ([backend-patterns.md → Global search](../backend-patterns.md#global-search--globalsearchservice)); the
modal renders them in the order received. Plus a camera mode toggled by the icon at the end of the field (shown only where
`getUserMedia` exists). The camera mode renders a lazily loaded `ScannerBlock` in place of the result list. A
scan goes through `getScannedEntityLink`: an app-printed barcode (`parseEntityBarcode`) whose entity type has a
page navigates straight to it and closes the modal; any other code — a foreign barcode, or a storage place node,
which has no page — is put into the field as the query and the camera turns off. A «Честный знак» mark goes in as
the GTIN it carries (`extractMarkGtin`), since the mark itself is in no `SearchString`. `ScannerBlock` reports the
same code on every frame until it unmounts, so the content accepts only the first scan per camera session.

There is a single instance, rendered by `GlobalSearchProvider` in `MainAppBarLayout`. Anything under the layout
opens it through `useGlobalSearch()`: `openSearch(request?)`, `closeSearch()` and `isOpen`. A `request`
(`{camera?, query?}`) sets how the content starts and gets a fresh `seq` that keys the content, so every request
restarts it — even one repeating the previous query. A bare `openSearch()` (double Shift, the app bar button)
leaves an already open search and its typed text alone. In camera mode the input is not focused on open, so the
phone keyboard does not cover the viewfinder.

`HomePage` is the scan entry point: a camera FAB, shown only on narrow screens where `getUserMedia` exists, opens the search in camera mode,
and it binds `useHardwareScanner`. A hardware scan of an app barcode navigates directly — with `replace` while the
search is open, since the modal holds a history entry — and closes the search; any other code opens the search
with that code as the query (a mark — as its GTIN).

## `MainNavDrawer`

Left-anchored mobile navigation `Drawer` rendering the same `SidebarNavTree` as the desktop sidebar. Any
navigation (link tap, logo) closes the drawer.

Back closes the drawer instead of leaving the page — see
[`useBackClosable`](../frontend-state.md#usebackclosableopen-onclose). Every link inside therefore navigates with
`replace`, which is what keeps the history stack clean.

If the `/me` profile query fails, an inline red error is shown in the avatar dropdown via
`profileIsLoadError` / `profileLoadError` from `AuthContext` — a failed profile must not look like "no
permissions".

## `SidebarLayout`

The app-wide navigation shell, rendered by `MainAppBarLayout` around the page `Container`. It takes the
resolved `entries` and a `children` slot. The sidebar is a `position: fixed` panel on the left edge whose `top`
comes from `useFloatTop(0)`: under the app bar at the top of the page, flush with the viewport once the app bar
has scrolled away. An in-flow placeholder of the same width pushes the content aside. The panel is hidden for
print.

| Width               | Sidebar                                                                                               |
| ------------------- | ----------------------------------------------------------------------------------------------------- |
| 1700px and up       | Expanded, `SIDEBAR_WIDTH` (270px)                                                                     |
| `md` – 1700px       | Rail of icons, 60px; expands to `SIDEBAR_WIDTH` as an overlay over the content, without reflowing it |
| below `md`          | Hidden; the same tree opens from the burger in `MainNavDrawer`                                        |

The 1700px boundary is `RAIL_BELOW_PX`, passed to `theme.breakpoints.down` as a number rather than added to the
theme's breakpoints.

The rail expands after the pointer rests on it for `PEEK_DELAY_MS` (so passing the mouse across it does
nothing) or when keyboard focus (`:focus-visible`) enters it, and folds on pointer leave or focus leave. The
expanded state is bound to the pathname it was opened on, so any navigation folds it — a touch tap fires
`mouseenter` and would otherwise leave it hanging open.

### `SidebarNavTree`

Renders a `SidebarNavEntry[]`, shared by `SidebarLayout` and `MainNavDrawer`. The vocabulary lives in
`@/layouts/SidebarLayout/navItems.ts`:

- `SidebarNavLeafItem` — a link with an icon;
- `SidebarNavGroup` — a collapsible header with its children indented under it;
- `SidebarNavSection` — an untitled block of leaves and groups.

Groups and sections carry a stable `key` — for a group, its own path, never the path of a child, since which
children are visible depends on permissions and a changing key would reset the group's expansion.

Leaves and groups may also sit at the root. A divider separates a section from whatever precedes it and a root
item from a section above it. Sections do not collapse.

A group header only toggles the group, it never navigates, so a mistap on a touch screen cannot throw the user
onto another page. **At most one group is open across the whole tree.** Navigating to a page inside a group opens
that group; navigating to a page outside every group keeps whichever group was open, picked by hand or not. A
toggle opens another group or closes the open one. The open key is stored with the pathname it belongs to and
carried over to a new pathname during render — no effect, so there is no frame showing the stale group. A
collapsed group holding the active page highlights its header instead. The state lives in the tree, and
`MainNavDrawer` unmounts its content when closed, so on mobile every opening starts from the group holding the
current page, or none.

The rail and the expanded panel render the same rows in the same order, with the same group expansion — the
tree stays mounted across the switch, so group state carries over. Only the labels are clipped, the group chevron
is dropped, and group children lose their indent to keep their icons inside 60px — `padding-left` transitions
with the panel's `width` (both `duration.shorter`), so the icons slide rather than jump. That is what lets the rail
expand under the pointer without moving it onto another row, so do not make the two modes differ in which rows
they show. Every leaf and every group carries an icon, since the rail shows nothing else.

Active item detection goes through `matchPath({end: false})`, so sub-routes highlight the parent item. The
active item carries the accent, not just the `Mui-selected` plate: `navItemSx` paints its icon and label
`primary.main` and bumps the label to weight 600, so one row stands out among a dozen otherwise identical
ones. Row paddings are sized so a top-level icon sits at the same x in the rail and in the expanded panel.

## Nav routes

`buildNavRoutes()` (`@/navigation/buildNavRoutes.tsx`) walks `mainNavBlocks` and returns
`ProtectedRoute` markers with absolute paths; `App.tsx` spreads them inside `MainAppBarLayout`, and
`ProtectedRoutes` turns them into routes like any hand-written marker. `App.tsx` itself declares only the
routes the sidebar does not link to (`/`, `/profile`, print and scanner pages, 404). For every module:

- a leaf becomes a route gated by its `requiredPermission` — `AccessDenied` on a typed URL the nav would have
  hidden;
- a section with `children` and no `component`, and the module root itself (unless `basePath` is `""`), become
  a `NavRedirect` to the first page the user may open, or `AccessDenied` when there is none;
- every leaf and subroute is wrapped in `<PageTitle title={label}>`, so a subroute shows its parent section's
  `label` until the page sets its own title.

Page components in a config are `React.lazy` (`PageComponent`), written inline in the `component:` field:
`mainNavConfig` imports every config, so an eager page import would land in the entry chunk. A top-level
`const X = React.lazy(…)` in a config file trips `react-refresh/only-export-components`; the inline call does
not. `MainAppBarLayout`'s `Suspense` covers the chunk load.

**To add a page to a module**, add a `SectionConfig` to its `*Config.tsx`. **To add a module or a standalone
page**, create a `*Config.tsx` exporting its `SectionConfig[]` and place it in `mainNavBlocks` as a `rows` or
`group` node. A module the user can see nothing of disappears from the nav on its own. See
`settingsConfig.tsx` for a module and `catalogConfig.tsx` for a standalone page.

A module with `requiredFeature` reads that key from `/api/auth/me` in the nav and in the route guard.
The guard applies to the module root, sections and subroutes. The 3D-printing module uses `printPlanning`.

**`SectionConfig` fields** (`@/navigation/navSection.ts`):

| Field                | Type                                  | Description                                                    |
| -------------------- | ------------------------------------- | -------------------------------------------------------------- |
| `label`              | `string`                              | Nav item label and default page title                          |
| `path`               | `string`                              | Path segment under the module's `basePath` (e.g. `"roles"`)    |
| `component`          | `PageComponent?`                      | Lazy page component; absent → redirect to first visible child  |
| `requiredPermission` | `PermissionName \| PermissionName[]?` | Hides the item unless the user has it (any of, for an array)   |
| `showIf`             | `() => boolean?`                      | Additional visibility predicate (feature flags etc.)           |
| `subroutes`          | `SectionSubroute[]?`                  | Sub-paths (e.g. `":id"`) that highlight the parent nav item    |
| `children`           | `SectionConfig[]?`                    | Nested nav sections (max depth 1); the section becomes a group |
| `icon`               | `React.ReactElement?`                 | Nav icon; give one to every leaf and group, the rail needs it  |

## `AppBreadcrumbs`

The breadcrumb trail at the top of every page, built from `{name, link?}` objects; the last item is plain text.
Two slots make it the page's whole top row: `viewersOf={{entityType, entityId}}` appends `EntityViewers` right
after the trail (one line to add presence to a page), and `right` is a free slot pushed to the far end.

## `PageTitle`

Sets the browser tab title as `{title} · Project Warehouse` (`PW DEV` in dev builds); with no title registered
the tab shows the app name alone. `PageTitleProvider` (`@/contexts/PageTitle/`, mounted in `main.tsx`) keeps
every mounted `PageTitle` and writes `document.title` from the one with the greatest depth; at equal depth the
last registered wins.

- `<PageTitle title="…" />` registers at the current depth and renders nothing.
- `<PageTitle title="…">{children}</PageTitle>` also opens the next depth for `children`, so any `PageTitle`
  inside overrides it. Route boundaries use this form: `App.tsx` wraps the pages it declares by hand
  (`Мой профиль`, print pages…), `buildNavRoutes` wraps each section with its `label`.
- An empty or `undefined` `title` registers nothing, so the outer title stays while data loads.

Detail pages render the leaf form next to `AppBreadcrumbs` in the loaded branch with a dynamic string,
e.g. `<PageTitle title={formatOrderNumber(order.number)} />`. The `title` must be a plain string.
