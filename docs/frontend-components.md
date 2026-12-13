# Frontend Components

Reusable components and feature modules — the conventions, compositions and gotchas that reading the file will
not tell you. Props interfaces are deliberately not mirrored here; open the component.
Architecture overview: [frontend.md](frontend.md). A new drawer, modal or fullscreen overlay starts from the
checklist in [frontend-state.md → Overlays](frontend-state.md#overlays).

## Layout & tables

### `MainAppBar`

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

### Seasonal decorations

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

### `AppEvents` calendar highlights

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

### `GlobalSearchModal`

Text search over `/api/commoncontent/search` — up to 10 entities of every searchable type, ranked by relevance on
the server ([backend-patterns.md → Global search](backend-patterns.md#global-search--globalsearchservice)); the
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

### `MainNavDrawer`

Left-anchored mobile navigation `Drawer` rendering the same `SidebarNavTree` as the desktop sidebar. Any
navigation (link tap, logo) closes the drawer.

Back closes the drawer instead of leaving the page — see
[`useBackClosable`](frontend-state.md#usebackclosableopen-onclose). Every link inside therefore navigates with
`replace`, which is what keeps the history stack clean.

If the `/me` profile query fails, an inline red error is shown in the avatar dropdown via
`profileIsLoadError` / `profileLoadError` from `AuthContext` — a failed profile must not look like "no
permissions".

### `SidebarLayout`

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

#### `SidebarNavTree`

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

### Nav routes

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

### `AppBreadcrumbs`

The breadcrumb trail at the top of every page, built from `{name, link?}` objects; the last item is plain text.
Two slots make it the page's whole top row: `viewersOf={{entityType, entityId}}` appends `EntityViewers` right
after the trail (one line to add presence to a page), and `right` is a free slot pushed to the far end.

### `PageTitle`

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

### `DataTableContainer`

Standard list-page table shell: `Paper` → `LinearProgress` (while fetching) → `TableContainer` →
`TablePagination` with Russian labels baked in. Extends `PaperProps`. The `page` prop is **1-based**, matching
the `usePaginatedParams` convention; the component converts to MUI's 0-based value internally.

Changing the page size preserves the current page if it is in range, otherwise it selects the last page.
After fetching finishes, a page beyond the current total is also corrected through `onPageChange`.
An empty result uses page 1. While fetching, temporary totals do not change the stored page.

An `IntersectionObserver` watches the `TablePagination` wrapper. While it is off-screen and the result set spans
more than one page, a floating pill (`position: fixed`, bottom-right, `zIndex.fab`) fades in with prev/next
arrows and a `21–40 из 250` counter, so paging stays reachable from the middle of a long list. It hides again as
soon as the real pagination scrolls into view. `disableFloatingPagination` turns the pill off for a list that
does not want it.

On a first load (`isFetching` with `count === 0`) both the row and the pill swap their counters for `Skeleton`s,
instead of flashing a `0–0 из 0`. A background refetch keeps the previous totals on screen and only disables the
arrows, so an invalidation does not make the pagination blink.

### `TableColumnsButton` / `useTableColumns`

Use this pair for optional columns in any list table. `useTableColumns` accepts column descriptors with
`key`, `label` and optional `defaultHidden`, preserving additional fields such as `render` or `align` in its
result. Columns without `defaultHidden` are always visible; `false` makes a column optional and initially
visible, while `true` makes it optional and initially hidden.
`TableColumnsButton` is a controlled icon button with a «Настроить столбцы» tooltip and accessible label;
it renders nothing when its `columns` array is empty.

Recipe:

1. Declare descriptors outside the component, using unique, stable keys without commas. Mark opt-in columns
   with `defaultHidden: true`; use `false` for optional columns shown by default.
2. Call `useTableColumns(columns, {storageKey: "<list>.columns"})` in the list component. Choose a storage key
   specific to the list. For multiple tables on one page, also give each hook its own `queryParam` (default:
   `columns`). Keep the hook mounted for one list identity; remount it when changing that identity.
3. Put `TableColumnsButton` at the right edge of the summary above the table through `BulkBar.infoActions`
   (or `TableInfoBar.children` for a standalone summary), passing `optionalColumns`, `enabledColumns`
   and `setEnabledColumns` as `columns`, `value` and `onChange`.
4. Render headers and row cells from the same `visibleColumns` array, and include its length in loader,
   empty-row and footer `colSpan` calculations. With sortable optional columns, pass only visible descriptors
   to `useTableSort` so sorting falls back when a column is hidden.
5. Keep column selection outside filter reset, filter counts and pagination dependencies: it changes the
   view, not which records the API returns.

```tsx
import TableColumnsButton from "@/components/TableColumnsButton";
import {useTableColumns} from "@/hooks/useTableColumns";

const COLUMNS = [
  {key: "number", label: "Номер"},
  {key: "createdAt", label: "Создан", defaultHidden: true},
];

// Inside the list component:
const {visibleColumns, optionalColumns, enabledColumns, setEnabledColumns} = useTableColumns(
  COLUMNS,
  {storageKey: "receipts.columns"},
);

<TableColumnsButton
  columns={optionalColumns}
  value={enabledColumns}
  onChange={setEnabledColumns}
/>;
```

The URL stores enabled optional keys as a comma-separated string. Lists with initially visible optional
columns include `_configured` to distinguish an explicit selection from legacy selections that only contain
opt-in keys. Legacy selections retain initially visible columns; `_configured` alone hides every optional
column. Lists with only opt-in columns use an empty value to hide them all. Unknown keys are ignored.
`useSyncedWithQueryAndStorageState` supplies persistence:
the URL wins, while `localStorage` restores the selection on mount when the query param is absent. Browser
storage failure leaves URL state usable. Visible columns retain their descriptor order.

### `LinkTableRow`

A clickable list row that navigates to `to`. It is a `TableRow` with `hover`, `position: relative` and a
`react-router` `Link` stretched over the whole row (`position: absolute; inset: 0`), so the row behaves like a
real anchor: middle-click and Ctrl+click open a new tab, the context menu offers «Копировать ссылку», and
screen readers announce a link.

Safari does not treat a `position: relative` row as a containing block, so the row also carries
`transform: translate(0)` (makes it one) and `clip-path: inset(0)` (clips the overlay to the row). Anything inside
the row that overflows its box is therefore clipped, which is why the overlay's focus ring uses a negative
`outline-offset`.

The overlay is cloned **into the first cell**, not rendered as a direct child of the row: a bare `<a>` under
`<tr>` gets wrapped in an anonymous table cell and shifts every column one place. The first cell stays
unpositioned so the overlay resolves against the row.

`ariaLabel` is required — the overlay carries no visible text, so without it the row is an anonymous link.
Pass the row's identity (`Заказ 000123`, `Склад Основной`).

The overlay sits above the static cells, so any interactive cell content — an action button, a tooltip — must
be lifted out of its way with `position: relative; zIndex: 1` **on the element itself**, not on its `TableCell`
(a positioned cell would become the overlay's containing block and shrink it to that cell). A selection
checkbox goes through [`SelectionTableCell`](#selectiontablecell), which already does this:

```tsx
<LinkTableRow
  to={`/operations/orders/${order.id}`}
  ariaLabel={`Заказ ${formatOrderNumber(order.number)}`}
  selected={isSelected(order.id)}
>
  <SelectionTableCell
    checked={isSelected(order.id)}
    onCheck={(extendRange) => toggle(order, extendRange)}
  />
  <TableCell>{formatOrderNumber(order.number)}</TableCell>
</LinkTableRow>
```

Remaining props are forwarded to `TableRow`, and `sx` is merged with the component's own — list pages use it
for the `isFetching` dim (`opacity: isFetching && !isLoading ? 0.5 : 1`).

Used by the orders, receipts, stocktakes, writeoffs, marketplace accounts, employees and warehouses lists.

### `SelectionTableCell`

The checkbox column of a selectable table. The whole cell is the hit area, not just the checkbox glyph: its
content is a flex box stretched to the row height (`height: 1px` on the cell lets `height: 100%` resolve) and
raised above the `LinkTableRow` overlay, so a click anywhere in the column toggles the row instead of opening
it. The click is `stopPropagation`-ed too, so a row with its own `onClick` (the catalog list opens a drawer) does
not react to it. The cell itself stays unpositioned and renders its `children` ahead of the hit area, which keeps it usable
as the first cell that hosts the overlay.

`onCheck(extendRange)` receives `true` for Shift+click; pass it on to
[`useSelectedItems`](./frontend-state.md#useselecteditemsgetid-freshitems)' `toggle` to get range selection.
Shift+mousedown is `preventDefault`-ed so the range click does not also select the page text.

The header uses the same cell with `indeterminate` and the hook's `toggleAll`:

```tsx
<SelectionTableCell
  checked={allPageSelected}
  indeterminate={!allPageSelected && somePageSelected}
  onCheck={() => toggleAll()}
/>
```

Remaining props are forwarded to `TableCell`. Used by the orders, receipts, write-offs and stocktakes lists.

### `NotesTableCell`

A `TableCell` for the «Примечание» column. It renders the note as `body2` / `text.secondary`, truncated to
`maxWidth` (200px by default) with `noWrap`, and wraps it in a `Tooltip` carrying the full text. An empty or
missing note renders «—» and the tooltip stays disabled.

```tsx
<NotesTableCell notes={item.notes} />
<NotesTableCell notes={order.notes} sx={{position: "relative", zIndex: 1}} />
```

Remaining props are forwarded to `TableCell`, so a row inside `LinkTableRow` can raise the cell above the link
overlay to keep the tooltip hoverable.

Used by the orders list and the receipt, writeoff and stocktake item tables.

### `RouteFallback`

Centred `CircularProgress` shown while a whole route is unavailable — a lazy page chunk still loading
(`Suspense fallback` in `MainLayout` / `MainAppBarLayout` / `App.tsx`) or the `/me` query still deciding
whether the user is authenticated (`AuthGuard` in `ProtectedRoutes`). It renders **nothing** for the first
`delay` ms (50 by default), then fades in over a full second: a warm chunk resolves long before the spinner
is legible, so the common case shows no flash while a genuinely slow load still gets feedback.

A cold load runs two instances back to back — the auth guard's while `/me` is in flight, then the layout's
while the page chunk downloads. A module-level session ties them together: the second instance measures its
delay from when the _first_ appeared, and the fade is a CSS keyframe given a **negative** `animation-delay`
equal to the time already faded, so it resumes at the exact opacity the previous instance reached. The
handover is invisible.

The session is keyed on a live-instance count rather than a timer, because a React render can be discarded
before it commits: a seed left behind by such a render is only honoured while an instance is mounted or
within `SESSION_GAP_MS` of the last one leaving, so an orphan expires instead of disabling the delay for the
rest of the page's life. That same gap is what separates one load from the next.

Distinct from `LoadingOverlay`: this one _replaces_ the content, so it needs no positioned parent and does not
dim anything.

### `LoadingOverlay`

Dim-and-blur overlay for content that is **being refetched in the background** — an `entityChanged` SSE hint
invalidated the query, or the tab regained focus and TanStack refetched. Not for the first load: that is what
`TableRowLoader` and skeletons are for, so pages pass `open={isFetching && !isLoading}`.

```tsx
<Box sx={{ position: "relative" }}>
  <LoadingOverlay open={isFetching && !isLoading} />
  <Stack spacing={2}>{/* page content */}</Stack>
</Box>
```

Pages wired to realtime take the flag ready-made instead of assembling it: `useStaleData`/`useEditLock`
return `showLoadingOverlay` (`isFetching && !isLoading && !isSilentRefresh`), so the page only adds its own
conditions — `open={lock.showLoadingOverlay && !isEditingAnything}`. The `isSilentRefresh` part is what keeps
the overlay from flashing on mount: the confirmed subscription triggers a refetch right behind the first read,
and that one is deliberately invisible (see `useSilentRefresh` in `frontend-realtime.md`).

The parent must be `position: relative` — the overlay is `position: absolute; inset: 0` and covers it whole.
Keep it out of a spacing `Stack`: the `& > * + *` margin rule would also apply to the absolute child and push
it off by one gap. It intentionally **blocks pointer events**, so nothing can be clicked in the moment before
it is replaced by fresher data. Dialogs are portalled to `body` and stay reachable.

**For detail pages, not list pages.** A list already reports a background refetch through
`DataTableContainer`'s `LinearProgress`, and dimming its filters would be a regression. A detail page has no
such affordance, so this is where the overlay earns its place. The assembly screen is a list of cards without a
`DataTableContainer`, so it takes the overlay too — over the cards only, never over its filters.

The two layers are timed differently on purpose:

- The **backdrop follows `open` directly** — the dim and blur land on the first frame, so the freeze is
  acknowledged immediately rather than after a suspicious pause.
- `delay` (300 ms) gates only the **spinner**. A fast round-trip dims the page for a moment and never puts a
  spinner on screen, which is the difference between "that refreshed" and "that is loading".
- `minDuration` (200 ms) is the floor on the backdrop. Once shown it stays at least this long even if the data
  lands right after, so the overlay is never a one-frame flash.

The backdrop's `Fade` runs with `appear={false}`, so a page that mounts already refetching — the usual case
now that detail pages keep their cache and render from it instantly — opens with the overlay in place instead
of fading it in over data the user can see is not fresh. It only affects the first render; every later open
fades normally.

`visible` is derived (`open || holding`) rather than stored: only the post-`open` tail lives in state, which is
what keeps the backdrop free of a render's worth of lag and keeps `setState` out of the effect body.

`label`, `blur`, `size` and `sx` are optional. The spinner is centred by the overlay's own flexbox and is
additionally `position: sticky` with **both** `top` and `bottom` insets, so a page taller than the viewport
keeps it on screen. Do not express that as a `vh` offset: sticky can only shift an element inside its own
containing block, so on any overlay shorter than the offset the shift clamps and the spinner sinks to the
bottom edge. The backdrop is `alpha(theme.palette.background.default, 0.55)` — theme tokens, not a hardcoded
white.

**Every entity detail page carries it**: `ReceiptPage`, `WriteoffPage`, `StocktakePage`, `OrderPage`,
`MarketplaceAccountPage`, `UserViewPage`, `UserEditPage`, `WarehouseViewPage`, `MyProfilePage`.

Where the page has an edit mode the condition also carries `&& !<edit flag>` — blurring a form someone is
typing into is worse than showing nothing, and a concurrent write during an edit is already reported by
`useEditLock` / `StaleDataBanner`. The flag differs per page: `isEditingAnything` on the operation documents,
`isEditingMeta` on `OrderPage`, `form.formState.isDirty` on `UserEditPage` (the whole page is the form).

`WarehouseEditPage` has none: it is a canvas editor that holds the layout dirty from the moment it opens
(`useEditLock(..., {isDirty: true})`), so there is no read-only state for the overlay to belong to. It does
not take one.

`CatalogItemDrawer` takes it too, but on the **content area only**, not on the `Drawer` — an overlay over the
whole panel would swallow the close button and trap the user until the refetch ends. The wrapper also sits
_outside_ the scrolling `Box` rather than inside it: an `inset: 0` child of an `overflow: auto` parent is sized
to the visible box and scrolls away with the content, leaving everything below it uncovered. Only the
read-only view carries it; `EditMode` is a separate branch, so no edit flag is needed.

The inventory pages (`WarehouseInventoryPage`, `StoragePlaceInventoryPage`, `NodeInventoryPage`) deliberately
**do not** take it. Their own query only resolves the warehouse or place name; the content is an
`ItemsBasePage` list that reports its own fetching, so an overlay there would almost never fire and would
cover a table that is already covered.

### `FiltersBar`

Filter row rendered as an outlined card — rounded border in `divider`, a faint `primary` tint background and
`px: 2 / py: 1.5` padding — so the filters read as a block separate from the table below.

The leading label is a `FilterAltIcon` on a rounded square plus a «Фильтры» caption. Controls go in
`children`; the optional `actions` slot renders at the right edge (`ml: "auto"`) for things like a rarely used
toggle. `activeCount` is the number of filters that differ from their defaults; the page computes it, since only
the page knows what its defaults are. The desktop row does not show it as a number: the controls are visible
there, and a count next to the caption would shift them whenever it appears.

The icon reflects `activeCount`: grey on a neutral square while it is zero, `primary` on a `primary`-tinted square
once a filter is on. With `onReset` passed, the icon is a button («Сбросить фильтры»): while filters are active,
hover or keyboard focus (with a focus ripple) turns it into a cross, and a click calls `onReset`. The two icons
are stacked and cross-fade with a quarter turn, and the colours fade between the grey and `primary` states; all of
it is off under `prefers-reduced-motion`. On touch screens
(`hover: none`) the cross shows for as long as filters are active. With no filters on, the button is
`aria-disabled`, out of the tab order and without a ripple rather than `disabled` or swapped for a plain icon, so
keyboard focus stays on it after a reset. A `::before` overlay widens its hit area by 4px on each side for touch
without affecting the layout. `onReset` puts back the default of every control the bar holds —
the same set `activeCount` counts — and nothing outside it: the header search, `StatusTabs`, the sort and display
options such as a grouping stay. A value that is required rather than a filter (the item list of stock movements)
is not counted and not reset. Every page with a `FiltersBar` passes `onReset`; the setters write through
`SearchParamsProvider`, so the whole reset lands in one navigation.

Below `sm` the bar collapses into a single row — the icon, the label with the `activeCount` chip after the caption
and a chevron (one toggle button; the icon stays outside it, as a button cannot nest in another).
The `actions` stay visible beside the toggle when they fit; otherwise they wrap below it.
Actions also wrap within their group, with spacing between them and each action limited to the bar's content width.
The controls open under the header on tap, stacked, each at full width. The widths a page sets on its controls for the desktop row
(`flexBasis`, `minWidth`, `maxWidth`) are overridden there, so a page never needs its own mobile layout for the
bar. The collapsed row is why `activeCount` matters: without it a phone user cannot tell a filter is on. An
`alignItems` passed through `sx` is meant for the desktop row; the collapsed column always stretches its content.

Every `Button` and `ToggleButton` inside the bar (controls and `actions` alike) is 40px high on desktop, the height of
`size="small"` inputs — MUI's `size="small"` buttons are shorter. Below `sm` this is a minimum height,
so wrapped labels fit inside the buttons. Pages do not set button heights themselves.

The `sx` prop is **merged** with the component's own defaults via MUI's array `sx` syntax, not replaced.

### `StatusTabs`

The status filter of a document list (orders, receipts, write-offs, stocktakes) is a row of tabs above the
`FiltersBar`, not a select inside it: «Все» plus one tab per status, each with a count badge. The page passes
`statuses` (tab order), `labels` and `counts` — the endpoint's `meta.statusCounts`, which ignores the status filter
and honours every other one, so a tab shows how many documents the list would hold if picked; «Все» is their
sum, and a zero badge is greyed out. The value lives in the `status` URL param, `""` standing for «Все».
Optional `leadingTabs` adds aggregate tabs before «Все», each with its own value, label and count. Their
counts are separate from `counts`, so the «Все» sum includes each document only once.

Pass the list query's `isFetching` as `loading`: while any request is in flight — a tab switch, a filter change,
a background refetch — every badge is covered by a skeleton, even when the counts come from cache. Wire `counts`
from [`useSettledValue(data, isFetching)`](./frontend-state.md#usesettledvaluetvalue-fetching): only a settled
response reaches the badge, while the cached entry a key change serves at once stays out of it. The badge goes
through [`SkeletonFade`](#skeletonfade), which keeps the settled badge laid out under the skeleton, so the tabs
keep their width through the request. Before the first response there is nothing to retain, so each badge is a
skeleton of the badge's own size. The tabs are `scrollable`, which keeps five or six statuses usable on a phone.

### `BulkBar`

Dense toolbar shown above a table while rows are selected: a `primary.main` band with the selected count on the
left, a clear button pinned next to it, and the bulk actions at the right edge. The selection band sticks
to the top of the viewport while scrolling, above table content and below the navigation sidebar.

`count` is rendered through `pluralCount`, so `countLabel` takes the three Russian forms of the phrase
(`{one: "заказ выбран", few: "заказа выбрано", many: "заказов выбрано"}`). `hiddenCount` — the part of `count`
the current filters hide — adds «(скрыто: N)» after it, with a tooltip saying the actions reach those rows too;
zero or omitted shows nothing. `onClear` drops the whole selection —
pair it with [`useSelectedItems`](./frontend-state.md#useselecteditemsgetid-freshitems)'s `clear`.

Actions arrive as data, `actions: BulkAction[]` — `{key, label, icon?, count?, onClick, pending?, disabled?,
primary?, danger?}` — and the bar owns their markup. `onClick` receives the originating mouse event so an action
can capture its screen position before the dropdown closes. `primary` actions always become desktop toolbar buttons.
Other actions become buttons in their declared order while the row has enough room; the rest go under «Ещё».
The bar reserves the larger of the selection label width and the full compact summary width, then measures
buttons, gaps and dropdown, requiring 48 px of spare width to promote an
action and 16 px to retain it. This hysteresis absorbs small changes in counter widths near the boundary.
Below `sm` every action goes into a single «Действия» dropdown. A dropdown that would hold a
single action with no button beside it is dropped and that action becomes a button, red when it is `danger`. `count` is appended to the
label as `(N)`, `pending` swaps the icon for a spinner (the dropdown button spins while any of its items is
pending and is disabled only when all of them are), `danger` paints the menu item and toolbar button red. With nothing selected
the bar falls back to the list summary — `info: TableInfoStat[]` rendered as a [`TableInfoBar`](#tableinfobar),
`infoLoading` while the list is fetching — and renders nothing if `info` is omitted too. The fallback keys off
`count`, not `actions`: a selection that happens to offer no action keeps the selection band with its clear
button rather than silently turning into the list summary. So a caller builds the action list only while
something is selected and never needs a separate visibility flag.

Disabled toolbar buttons use an opaque theme surface with secondary text so their labels and pending spinners
remain legible against the selection band in both color schemes.

`infoActions` holds display controls such as `TableColumnsButton` at the right edge of the summary through
`TableInfoBar.children`. These controls are hidden while rows are selected. The summary appears below the
selected count, with smaller `caption` text. Summary stats wrap as whole «label value» pairs within the left
section. Action buttons align vertically with the center of this section and wrap when the controls do not
fit the available width.
Both toolbar variants share a CSS grid cell, which reserves the larger height in either
state so selecting or clearing rows does not move the table. The inactive variant stays laid out with
`visibility: hidden`, `inert` and `aria-hidden`; resizing and summary changes update the reserved height naturally.

An action that needs its own dialog stays data too: a hook returns `{getAction, dialogs}`, the page puts
`getAction(...)` into the list and renders `dialogs` next to the table (see `useDownloadLabelsAction`).

### `useDocumentBulkTransitions`

Status transitions of a document list's selection, for modules whose backend exposes
`POST /{module}/batch-transition` (receipts, write-offs, stocktakes). Returns `{actions, dialogs, alerts}`:
`actions` go into the `BulkBar` list, `dialogs` is the `ConfirmDialog` of the transition being confirmed, `alerts`
lists the documents the backend refused, one line per document with its error.

The transitions come as data — `DocumentBulkTransition<TStatus, TTransition>[]` in a
`components/{module}/{module}BulkTransitions.tsx` file: `{transition, from, label, failedVerb, icon, primary?,
danger?, confirm?}`. An action appears only while the selection holds a document in one of its `from` statuses and
sends only those; `confirm` asks first. `enabled` is the page's edit permission; `onTransitioned` gets the ids
that went through — pass `useSelectedItems`' `removeIds`. The orders list keeps its own transitions
(`orderBulkTransitions.tsx`), since its endpoint takes a target status rather than a transition name.

### `OptionCount`

The count of a filter option, pushed to the trailing edge of a `MenuItem` or an Autocomplete option by
`ml: "auto"` — both are flex rows. A zero is `text.disabled`, like a zero [`StatusTabs`](#statustabs) badge, and
`undefined` renders nothing, so a select shows bare options until the first response. The counts come from the
list's `meta`, computed the same way as `statusCounts`: each picker's counts ignore its own filter and honour
every other one. A `Select` whose items carry a count needs a `renderValue`, otherwise the closed field shows
the number too.

Wire the counts the way [`StatusTabs`](#statustabs) wires its badges: the meta through one
`useSettledValue(data, isFetching)`, and the list query's `isFetching` as `loading`. While any request is in flight
the retained number sits under a [`SkeletonFade`](#skeletonfade), so a menu opened mid-refetch neither jumps nor
passes the previous filters' numbers off as current. `WarehousesSelect` and `MarketplaceOrderFilters` take it as
`countsLoading`.

### `SkeletonFade`

Crossfades a skeleton over a value that is being refetched: `loading` fades the content out and a skeleton of the
content's exact box in, and back when the request settles. Mounted while already loading, it shows the skeleton
at once — a menu opened mid-refetch gets no blank gap. The content stays laid out the whole time, so the
surrounding row never changes width, and is `aria-hidden` while covered, so a screen reader skips the stale value. Use it for a small retained value — a count badge, an option count, a list stat — that is
replaced in place; a first load with nothing to retain renders a sized `Skeleton` of its own instead. The fade
sits on a wrapper around the `Skeleton`, because the pulse animation drives the skeleton's own `opacity`.

### `TableInfoBar`

Dense toolbar with the summary of a whole list, sitting above a table. Its default height matches the
selection toolbar in [`BulkBar`](#bulkbar). It is outlined rather than filled — a
`divider` border around `text.secondary` labels on the bare surface — so the summary stays quieter than both
the table and the `primary.main` selection band. `compact` uses `caption` text in a row at least 20 px tall with inherited
text color at 70% opacity and no border or padding. A 4 px negative top margin keeps it close to the selected
count. Stats wrap as whole pairs when needed to fit inside the selection band.

`stats: TableInfoStat[]` — `{key, label, value, color?, hidden?, onClick?, active?}` — is rendered as a row of
«label value» pairs with the value in bold; `color` tints it (`error.main` for a counter that signals trouble) and
`hidden` drops a stat that carries no meaning, such as a zero counter. On a phone the stats wrap onto new lines
as whole «label value» pairs — a label never breaks in two — and the bar grows taller instead of overflowing. A stat with `onClick` becomes a toggle
that narrows the list to what it counts: `active` outlines it in its own `color` and sets `aria-pressed`. Keep an
active stat visible even when its count drops to zero, or the user loses the way to switch it off. `loading` covers every value with a
[`SkeletonFade`](#skeletonfade), and `children` are pushed to the right edge.

The numbers describe the whole filtered set, not the current page, so they come from the endpoint's
`PaginatedWithMeta` envelope (see [backend-patterns.md](./backend-patterns.md#paginatedwithmetat-tmeta)) rather
than from `items`. A page normally passes the list through `BulkBar`'s `info` prop instead of mounting this
component itself.

Wire it the way [`StatusTabs`](#statustabs) wires its badges: build `stats` from
[`useSettledValue(data, isFetching)`](./frontend-state.md#usesettledvaluetvalue-fetching) and pass the list query's
`isFetching` as `loading` (`infoLoading` on `BulkBar`). A `hidden` condition reads the same settled data and
keeps the stat visible only while the first request is still in flight
(`hidden: (!!meta || !isFetching) && !meta?.overdueAssemblyCount && …`): on the first load every stat waits under
a skeleton and only then drops out instead of popping in, while a disabled or failed query with no data hides it.

### `SearchInput`, `SelectAllHeader`, `InfoRow`, `TableRowLoader`, `TableRowEmpty`, `PageGenericHeader`

Thin presentational wrappers; read the file. Two non-obvious details: `InfoRow`'s label column is fixed at
**160 px** from `sm` up (that is what keeps detail views aligned across pages), and `SelectAllHeader` swallows `mousedown`
and every `keydown` except `Escape`/`Tab`, so a dropdown stays open and its arrow-key navigation doesn't hijack
the «Выбрать все» / «Снять выбор» buttons.

`InfoRow`'s value slot renders as `Typography component="div"`, so a chip or any other block element can be
passed as `value` without invalid nesting.

`SearchInput` shows a clear button at the end of the field while it holds text; the button calls
`onChange("")`, so the caller's debounced URL sync handles it like any other edit.

Below `sm` `InfoRow` turns into a column: the label loses its fixed width, drops to `body2` size and sits above
the value, which then gets the full width of the container for long strings and chips.

`PageGenericHeader` has three slots besides `title`: `children` (the middle block — search, filters), `actions`
(action buttons) and `refresh`. The `refresh` slot is rendered twice with breakpoint-gated `display`: from `md`
up it is the first item of the actions group, below `md` — where the header stacks into a column — it moves into
the title row and is pushed to its right edge with `ml: "auto"`, so the reload action stays reachable without
adding a row on narrow screens.

The actions group is a wrapping row aligned to the right edge. Below `md` every direct child gets
`flex: 1 1 auto`, so buttons share the row evenly and a lone button spans the full width; `IconButton`s keep
`flex: 0 0 auto` to stay square. Pass buttons to `actions` as a fragment rather than a nested `Stack` — a
wrapper collapses into a single flex item and its buttons stop stretching.

### `HoverActionLink`

The base of every "click the text to act on it" label: pointer cursor, `fit-content` width, and an `icon` that
stays hidden until hover. On a device without hover (`@media (hover: none)`) the icon is always shown, since
nothing else there tells the text is clickable. The whole block is the click target, not just the icon. It is a `role="button"` in the tab order: Enter and Space fire `onClick` too, and
keyboard focus reveals the icon the way hover does. Click and those keys `stopPropagation()` before calling
`onClick`, which keeps it safe inside clickable table rows and accordion summaries. `ariaLabel` is only for a
wrapper whose text does not name the action — `CopyableText` passes «Скопировать …», `CatalogItemLink` leaves the
item name as the accessible name. A new action of this kind (open, copy, …) wraps it with a fixed
icon rather than growing flags on the base; `CatalogItemLink` and `CopyableText` are the two wrappers.

### `CopyableText`

A `HoverActionLink` with `ContentCopyIcon` that copies `value` through `copyToClipboard` and reports the result in
a snackbar (`successMessage`, «Скопировано» by default). `children` replaces the shown text when it must differ
from the copied string — a highlighted posting number is rendered by `formatPostingNumber`, yet the raw number is
what lands in the clipboard. `textStyle` goes onto the text span, which wraps anywhere so a long article does not
push the layout.

### `WarehouseChip`, `UserChip`

`<WarehouseChip warehouseId={…} name={…} />` and `<UserChip userId={…} name={…} />` (both in
`components/shared/`) — outlined `size="small"` chips used as the `value` of an `InfoRow` wherever a detail view
names a warehouse («Склад») or a person («Создал», «Кем подключён»).

Each checks the viewer's rights itself: `WarehouseChip` needs `warehouses.view` or `warehouses.view_assigned`
and links to `/storage/warehouses/{id}`, `UserChip` needs `users.view` and links to
`/settings/employees/{id}`. Without the permission — or without an id — the same chip renders unlinked, so the
row keeps its shape either way. `onClick` stops propagation so a chip inside a clickable row doesn't trigger it.
Both forward the remaining `Chip` props.

### `UserAvatar`

`<UserAvatar userId={…} name={…} />` — a MUI `Avatar` showing the user's uploaded photo, falling back to a
background derived from the user id, so the same person keeps the same colour in presence avatars, the app bar
and anywhere else. The letter is the first character of `name`, `?` when there is none. Accepts every `Avatar`
prop except `children`; `sx` is merged, so sizing still works (`sx={{width: 32, height: 32}}`).

The photo comes from `useUserAvatarUrl(userId, previewWidth)`, which fetches `GET /api/users/{id}/avatar` as a
blob. A user id is all it needs — that is what lets a presence tooltip or a table row show a photo without
loading the user record first. `previewWidth` (default 128) must be one of the allowed thumbnail widths; pass a
larger one where the avatar is rendered large. Users without a photo answer 404, which the hook leaves as an
error and the component renders as the coloured letter, so no caller has to branch. The blob is cached per
user id — invalidate the `"user-avatar"` key after saving a new photo. The photo fades in over 300 ms once the
`img` reports `load`, so it appears over the coloured letter instead of snapping in; the fade is keyed to the
current url, so a changed avatar fades again rather than showing the new bytes instantly.

The colour comes from `userColor(userId)` in `utils/userColor.ts`: FNV-1a over the id → hue, fixed `55% 45%`
saturation/lightness, which keeps white text readable on every hue. A missing id falls back to `grey.500`. Use
`userColor` directly when something other than an avatar needs the same per-user tint.

### `ViewableUserAvatar`

`<ViewableUserAvatar userId={…} name={…} avatar={user.avatar} />` — the large profile-header avatar. Opens the
photo in `FileViewerModal` on click, which is why it needs the `DataFileDto` itself and not just the user id:
`UserAvatar` can render a photo from an id alone, but the viewer needs the file record. Without `avatar` it
renders a plain `UserAvatar` with no click target, so a user who never uploaded a photo has nothing to press.

The clickable form is a `ButtonBase`, so it is reachable with Tab and activates on `Enter`/`Space`. `size`
(default 120) drives width, height and letter size together; `previewWidth` (default 256) is the thumbnail
width requested for a retina-sized render.

## Placeholders & errors

`AccessDenied` (403), `NotFound` (404), `QueryError` (everything else) are full-page placeholders. The branch
convention and the `suppressGlobalError` / `suppressGlobalNotFound` pairing are documented once in
[frontend.md § Inline error branches](frontend.md#inline-error-branches).

### `QueryErrorHandler`

Subscribes to the TanStack Query cache and surfaces **unhandled** query/mutation errors as modal alerts. It
skips a query when `meta.suppressGlobalError` is `true` (all errors) or `meta.suppressGlobalNotFound` is `true`
(404s only) — that is the opt-out a page uses when it renders its own inline error state, so the user never
sees the modal and the placeholder at once.

Also listens for the `auth:refreshTokenInvalid` window event and shows a session-expired warning.

### `ConfirmDialog`

Generic confirmation dialog with a spinner on the confirm button; blocks backdrop-click dismissal while
`isPending`. Used for every destructive confirm flow — do not hand-roll another one. `confirmDisabled` greys out
the confirm button for a dialog that also renders why the action cannot run.

## Catalog

### `features/catalog/catalogItemTypes.ts`

The single source of truth for catalog item type metadata:

```ts
CATALOG_ITEM_TYPE_CONFIG: Record<CatalogItemType, {label: string; color: ChipProps["color"]}>
CATALOG_ITEM_TYPES: CatalogItemType[]      // all types, derived from the config keys
PHYSICAL_CATALOG_ITEMS: CatalogItemType[]  // ["standard", "unit"] — the only types that hold stock
```

`CATALOG_ITEM_TYPES` is derived from the config keys, so the two cannot drift. `PHYSICAL_CATALOG_ITEMS` is the
type set for anything stock-related — `ItemsBasePage`'s type filter and `StockMovementsPage` (both its
`CatalogItemsSelect` and the by-tag dialog) restrict themselves to it, since groups, variations and bundles
never hold inventory of their own.

**When a new type is added to the backend OpenAPI schema, update only this file** — `CatalogItemTypeChip`,
`CatalogTypesFilter` and the creation `Select` all follow automatically.

### `CatalogItemDrawer`

Reusable right-side drawer for viewing and editing any catalog item. Mount it on a page with
`useDrawerSearchParamsState`; inside a `useBackClosable` overlay drive it with `useDrawerLocalState` and pass
`backClosable` (see `FulfillmentsDrawer`). `onOpenItem` exists for in-drawer navigation (e.g. "open parent group").

Edit is hidden for items with a `groupId` — those are managed by the parent group, shown as an info alert.

The drawer sits on the dialogs' z-index layer (`zIndex.modal`), not on MUI's drawer layer below it, so a link
inside a dialog opens it on top. Among equal layers the modal mounted last is on top, which keeps the drawer's
own dialogs above it.

**Header actions** (both modes, and also for group-managed items):

- **Скопировать GUID** — copies the raw id via `copyToClipboard` (`utils/clipboardUtils.ts`:
  `navigator.clipboard` with a hidden-textarea + `execCommand` fallback for insecure origins and the Capacitor
  shell), then reports the result via snackbar.
- **Остатки** — a link to `/storage/inventory?item=<id>`, the stock page filtered to this one item. Shown only
  for physical types (`PHYSICAL_CATALOG_ITEMS`, the only ones that hold stock) and to holders of
  `warehouses.view` / `warehouses.view_assigned`, the gate of the inventory endpoint.
- **Печать этикетки** — opens [`CatalogLabelsPrintDialog`](#cataloglabelsprintdialog) with this one item.

### `CatalogLabelsPrintDialog`

Label printing for one or many catalog items (`components/catalog/CatalogLabelsPrintDialog.tsx`), used by the
drawer's **Печать этикетки**, the catalog list's «Этикетки» bulk action and the receipt items' **Этикетки** button
through `useCatalogLabelsPrintAction` (`{getAction(items), open(items), dialogs}`, the items captured on click). It takes
`CatalogLabelItem` — `id`, `fullName`, `article`, `barcode`, optional `count` — so both `CatalogItemDto` and the
list's summary rows fit. The user picks a kind and a copy count (1–200, «копий на позицию» for several items);
`openPrintPage` gets every item repeated that many times, in selection order.

Passing `countModeLabel` (to the dialog or the hook) adds a choice between that fixed count, the default, and
`item.count` copies per item under the given label; items with a zero count are skipped, and the dialog says how
many. **Печать** is disabled while the chosen options leave no label to print.

- _Внутренний код_ — `DataMatrix` with `pw:ci:<guid>` (see
  [barcode payload format](frontend.md#barcode-payload-format)), caption `fullName · article`.
- _Название и артикул_ — the same internal `DataMatrix`, printed with the `text` layout of `PrintPage`:
  `fullName` as the title, `Арт. <article>` below it (omitted when the article is empty), both wrapping around
  the small code in the corner.
- _Штрихкод товара_ — the item's own `barcode`, caption `fullName · article`; encoded as `EAN13` for 12–13 digit
  values, otherwise `Code128`, since bwip-js rejects non-numeric EAN13 payloads. Disabled when no item has a
  barcode; items without one are skipped, and the dialog says how many.

**Convention:** wherever a catalog item name is rendered — table cell, card headline, drawer row — it should be
a `CatalogItemLink` that opens this drawer. When building a new page or drawer that shows catalog items, add the
open-drawer affordance as part of the initial implementation, not as a follow-up. Where the state lives depends
on whether the owner itself is addressable by URL:

- **Page, single link owner** → `useDrawerSearchParamsState("catalogItem")` plus a local `<CatalogItemDrawer>`.
  The opened item lands in the URL and stays deep-linkable (`ItemsBasePage`, `ReceiptItemsSection`,
  `WriteoffItemsSection`). `CatalogPage` is the one exception: it uses `"item"` for its own row drawer, a
  page-local param that must not be confused with the shared `"catalogItem"` name.
- **Page whose links live in components rendered in a loop** → wrap the page in `CatalogItemDrawerHost` and
  call `useOpenCatalogItem()` in the leaf. A per-component drawer would open N copies at once, since the state
  is shared via the URL.
- **Nested inside a drawer/dialog whose own open state is _not_ in the URL** → `useDrawerLocalState()`, with the
  nested `<CatalogItemDrawer>` rendered inside the parent. `FulfillmentsDrawer` is the reference case. A URL
  param here would survive a cold load and reopen the nested drawer on top of a closed parent. Never reuse
  `"catalogItem"` for this — that name must survive a cold load.

### `CatalogItemDrawerHost`

Renders exactly one `CatalogItemDrawer` for a whole page (param `"catalogItem"`) and publishes its open function
through context. The context and the `useOpenCatalogItem()` hook live in a separate `CatalogItemDrawerContext.ts`
so the host file only exports a component (react-refresh rule).

```tsx
// page
<CatalogItemDrawerHost>
  <Stack spacing={2}>…</Stack>
</CatalogItemDrawerHost>;

// any descendant, however deep
const openCatalogItem = useOpenCatalogItem();
<CatalogItemLink catalogItemId={c.catalogItemId} onOpen={openCatalogItem}>
  …
</CatalogItemLink>;
```

`useOpenCatalogItem()` **throws** outside the host — a missing wrapper fails loudly instead of silently doing
nothing. Used by `OrderPage` and `OrdersAssemblyPage`.

### `CatalogItemLink`

A `HoverActionLink` with `OpenInNewIcon`: click calls `onOpen(catalogItemId)`.

Content is passed as **children** because the composition differs per call site (chip before or after the name,
inventory number, archive icon, extra badges) — the wrapper stays flag-free.

```tsx
<CatalogItemLink
  catalogItemId={c.catalogItemId}
  onOpen={openCatalogItemDrawer}
  spacing={0.5}
>
  <Typography variant="body2">{c.catalogItemName}</Typography>
  <CatalogItemTypeChip type={c.catalogItemType} />
</CatalogItemLink>
```

### `CatalogItemTypeChip`

A `Chip` mapping `CatalogItemType` to a label and colour straight from `CATALOG_ITEM_TYPE_CONFIG`. Takes every
`ChipProps` except `label`/`color`.

### `CatalogTypesFilter` / `CatalogTagsFilter`

Shared filter controls used by `CatalogPage`, `ItemsBasePage` and `AddItemsByTagDialog`.

`CatalogTypesFilter` is a multiselect `Select` with a checkbox per type; `options` defaults to
`CATALOG_ITEM_TYPES`, inventory pages pass `PHYSICAL_CATALOG_ITEMS`. `renderValue` shows «Все» for the full set,
«Нет» for none, `"N типов"` for 2+, or the single label.

`CatalogTagsFilter` is `TagFilterAutocomplete` over the full catalog tag list (`GET /api/catalog/tags`, filtered
client-side); value and `onChange` are a `TagFilter`, see [Tag filters](#tag-filters-tagfilterautocomplete).

Both pin a `SelectAllHeader` above the options — injected as the `Select` menu's first child and via the
`Autocomplete` `paper` slot of `TagFilterAutocomplete`.

**URL state** — `useCatalogTypesFilter(key?, options?)` keeps the type selection in a query param. The full
`options` set is the default and is omitted from the URL; an empty selection is stored as `none`
(`NO_ITEM_TYPES`), because serializing it to `null` would drop the param and read back as "all types". The tag
condition lives in `?tags=` through `useTagFilterState`.

### `CatalogItemsSelect`

Autocomplete for catalog items, single or multi.

- **Single mode** — the value is an entity `id` (`string | null`); the optional `onDtoChange` callback fires
  with the resolved `CatalogItemSummaryDto`, so a caller needing `fullName` or `type` does not have to issue a
  second query.
- **Multi mode** — value and `onChange` work with `CatalogItemSummaryDto[]`.

Both debounce the search input (300 ms), fetch via `catalogGetForSelectOptions`, and **cache selected items so
they survive search changes** — otherwise a selected chip would vanish as soon as the user typed a query that
does not match it. `types?` is passed straight through to the endpoint as server-side filtering. Single mode
resolves its id through `useCatalogItemsByIds`, so an id nobody knows leaves the field empty instead of
raising an error.

### `SearchWithItemsInput`

One field for free-text search and a set of catalog items, used in the page header where a list is searched by
text and filtered by «содержит позицию» at the same time (the lists of orders, receipts, write-offs and
stocktakes, the assembly page, the stock pages built on `ItemsBasePage`, the «Карточки» tab of a marketplace
account, where it sits in the `FiltersBar`). It is a
`multiple` + `freeSolo` `Autocomplete` whose value is the chosen items and whose input is the search text; the
caller keeps both in the URL as usual (`search` through plain `useSyncedWithQueryState`, `item` as a
comma-separated id list) and the endpoint gets `catalogItemIds` with OR semantics.

`text` / `onTextChange` carry the committed search text, not what is being typed: the field keeps the typed text
in its own `useDebouncedLocalState` and calls `onTextChange` after the debounce. Keystrokes re-render only the
field; the page re-renders only when the committed query changes. Picking an item and the clear button commit
the emptied text at once, together with the items, so the list reloads once. The caller passes `text` to the
endpoint as is, without debouncing it again.

While the field holds text, the dropdown opens with «Искать «…»» as the first, auto-highlighted option — Enter
or a click on it just closes the dropdown and keeps the text — followed by catalog items matching the same text.
Picking an item adds it as a square chip and clears the text, so the next query starts from scratch; typing
after the chips continues the text search. Backspace on an empty input removes the last chip, the clear button
drops both the chips and the text. The chips are resolved through `useCatalogItemsByIds`, so ids restored from a
link show up as names; an item picked in the dropdown is kept locally and shown at once, without waiting for that
lookup. The dropdown stays closed while the text is empty: with nothing typed there is nothing to
search and no catalog suggestion to make.

## Forecast

### `StockForecastChip`

`components/forecast/StockForecastChip.tsx` — takes a `StockForecastDto` and renders «12 дн.» /
«< 1 дн.» / «Нет в наличии» / «∞» in the colour of its `status` (`outOfStock` → `error`, `warning` → `warning`,
`ok` → `success`, `noConsumption` → `default`). `outOfStock` with a positive `stock` means the remainder runs
out within the day, so it reads «< 1 дн.»; «Нет в наличии» is kept for a stock that is already zero.
Everything else of `ChipProps` passes through; `size` defaults to `small`.

The chip knows nothing about the forecast table and fetches nothing itself — the column «Осталось дней» is
its first consumer, stock rows and `CatalogItemDrawer` are the next ones, and each of them already holds the
DTO.

> The colour comes from `status` and is never re-derived from `daysLeft`. A null `daysLeft` means "never runs
> out", and `null <= warningDays` is `true` in JS, so a comparison would paint «∞» as a warning.

### `ForecastBasePage`

`components/forecast/ForecastBasePage.tsx` is the whole forecast table: header, filters, pagination, the
settings dialogs and the item drawer. It takes `title` and an optional `warehouseId` scope, and the
`WarehousesSelect` is shown **only** when `warehouseId` is absent — the same shape as `ItemsBasePage`, which
it deliberately does not reuse: the columns, the sort rule and the mandatory warehouse differ enough that a
shared component would degrade into a bag of flags. Shared pieces come from components: `FiltersBar`, `SearchInput`,
`DataTableContainer`, `CatalogTypesFilter` (on `PHYSICAL_CATALOG_ITEMS`), `CatalogTagsFilter`,
`TableRowLoader`, `TableRowEmpty`, `CatalogItemLink`, `CatalogItemDrawer` via
`useDrawerSearchParamsState("catalogItem")`.

Two pages are thin wrappers around it and differ only in the scope they forward and the breadcrumbs they
draw: `StockForecastPage` (`/storage/forecast`, section `forecast` of `storageConfig.tsx` with
`TrendingDownIcon` and `statistics.view` / `statistics.view_assigned`, no scope — the warehouse select is
visible) and `WarehouseForecastPage` (`/storage/warehouses/:id/forecast`, `warehouseId` from the route, no
select). `WarehouseViewPage` links to the latter with a «Прогноз остатков» button next to «Остатки».

Search, warehouse, item types, tags, archive/variation filters and calculation flags use
`useSyncedWithQueryAndStorageState` with `stockForecast.*` storage keys shared by both pages.
URL values take priority over stored preferences. Explicit empty selections and disabled flags are
serialized too, so clearing a filter survives reopening the page. Search keeps its input debounce.

**The warehouse is mandatory.** In the unscoped page `WarehousesSelect` is the first control of the filter bar
and its value lives in `?warehouse=`. Until one is picked the list query is `enabled: false` and the table
shows «Выберите склад». The select carries `canAutoSelect`, so a user with exactly one warehouse gets it
filled in and loses the clear icon without the page counting warehouses itself.

Columns: Тип · Название · Артикул · ABC / XYZ · Остаток · В пути · Расход/день · Осталось дней (`StockForecastChip`) · Без остатка · Порог.
All but «ABC / XYZ» and the last two are sortable. «ABC / XYZ» shows `AbcChip` + `XyzChip`
(`components/analytics/abc/ClassChips`) or «—» — classes by the warehouse's consumption, not by sales (see
[stock-forecast-specification.md](stock-forecast-specification.md#классы-abc--xyz)); the header tooltip names
`classWindowDays`. A row is `ForecastTableRow` (`components/forecast/ForecastTableRow.tsx`); a
variation row carries a chevron before its type chip that unfolds `row.members` right below it as tinted
rows of the same component — no extra request, the members come with the page. Which variations are
unfolded is local `useState`, not URL state, and it survives paging.
«В пути» shows `inTransit` or «—» when it is zero; the header tooltip spells out which receipts count. Below
the filter bar two checkboxes change the calculation, each kept in the URL: «Учитывать заказы на сборке»
(`?accountForAssembly=`) and «Учитывать в пути» (`?accountForInTransit=`), which adds `inTransit` to stock for
days left and status while «Остаток» keeps showing the shelf.
Once any variation is on the page, every row reserves the chevron slot so the type chips line up. Every
nested row keeps its own threshold editor. The table starts on `sortBy: "default"` — the composite rule (warnings first,
then ascending days left, «∞» last); clicking a column replaces that rule entirely, so `default` is not one
of the clickable columns and the URL carries no `sortBy` while it is in force. Getting back to it is the
third click on the active column, through `useTableSort(…, {clearable: true})`: asc → desc → default, which
drops `sortBy` and `sortOrder` from the URL. The flag is opt-in, so the two-state cycle of every other table
is unchanged.

The settings the page was computed under — `windowDays`, `useWeightedConsumption`, `timeZoneId`,
`warehouseWarningDays` — hang off an `InfoOutlinedIcon` beside the title («Расход за 30 дн., взвешенный»,
«Сутки по Europe/Moscow», «Порог склада 14 дн.»). The window, the averaging mode and the zone are warehouse
settings, not page filters, and the response is the only place the client learns which ones were applied.

> The icon is rendered **always** and merely fades to `opacity: 0` (with `pointerEvents: none`, so an
> invisible icon holds no tooltip) while there is nothing to tell, because the data behind it disappears on
> every query-key change (a filter, a page, a sort). As a line of its own that signature came and went on
> every request and shifted the page under the cursor. It sits inline in the heading — `fontSize: "0.7em"`
> and `verticalAlign: middle`, so it scales with whatever the header's font size is — and is painted
> `primary.main`. The same reasoning puts the applied zone of `StockMovementsPage` on an icon rather than a
> caption.

Filters: search (`?search=`), types (`?types=`), tags (`?tags=`), archive toggle (`?archived=`; starts on «Активные», `?archived=null` shows everything, as on `CatalogPage`),
«Товары» / «Вариации» (`?variations=`, both by default; sent as `isVariation`) and
the warning icon at the right edge with the «Только предупреждения» tooltip (`?warnings=true`, keeps `outOfStock` and `warning`).
«3D-печать» (`?printable=true`) keeps individual products eligible for print demands at the selected warehouse.
The control is available when the print module is enabled and the user can manage print demands on that warehouse.
The type filter narrows
physical rows only, so an empty type selection leaves just the variations; combined with «Товары» it disables
the query, as on the other catalog-filtered pages.

### `StockForecastSettingsDialog` / `StockWarningOverrideDialog`

Both live next to the page and are rendered **only** for `warehouses.edit` / `warehouses.edit_assigned`
(`useHasPermission`): those endpoints require the edit right for reading as well, so a viewer offered the
button would meet a 403 on opening it. With the right, «Настройки склада» is always on screen — without a
selected warehouse it is `disabled` with the tooltip «Сначала выберите склад», rather than appearing and
disappearing with the selection.

**`StockForecastSettingsDialog`** — `GET`/`PUT /api/stock-forecast/settings/{warehouseId}`. `stockWarningDays`,
`consumptionWindowDays` and `timeZoneId` are nullable, and null means "follow the system default", not zero:
an empty field submits `null` and shows `defaultWarningDays` / `defaultWindowDays` as its placeholder. The zone
is an `Autocomplete` over `Intl.supportedValuesOf("timeZone")`, `freeSolo` so the field still works where that
API is missing. `effectiveWarningDays` / `effectiveWindowDays` / `effectiveTimeZoneId` are shown as
«фактически применяется». Saving invalidates both the settings query and `stockForecastGetListQueryKey()`.

**`StockWarningOverrideDialog`** — `PUT /api/stock-forecast/overrides` with
`{warehouseId, catalogItemId, warningDays}`. The «Сбросить» button sends `warningDays: null`, which **deletes**
the override so the item inherits the warehouse again; it is not a write of the warehouse's current value,
which would freeze the item at that number. The button appears only when the row is already overridden. A row
whose `isWarningOverridden` is true marks its threshold with a pin icon.

The warehouse threshold shown under the field comes from `warehouseWarningDays` of the list response and is
`number | null`: while the list has not loaded the hint is dropped entirely rather than naming a threshold
nobody set.

## Analytics

### `AnalyticsSettingsDialog`

`components/analytics/`. One dialog for every analytics page; `group` picks the parameters that page's numbers
depend on (`channels` — `returnsMaturityDays`; `abc` — the ABC and XYZ boundaries, `xyzStep`,
`xyzMinIntervals`). A pair of boundaries is checked for order on the client against the value that will
apply, the default included, as the server does. `PUT /api/analytics/settings` is a full write, so the submit
sends `settings.saved` for every field the group does not show, plus the `version` it was opened with; a save by
someone else in between comes back as a root `analyticsSettingsModified` error. The mutation lives in the
dialog shell, so backdrop, Escape, Back and Cancel all wait for a running save; the form lives in a content
child rendered from `useRetainedValue`, so it mounts fresh on every open.

### Shared analytics pieces

`components/analytics/` also holds what every analytics page builds its filters and cards from:

| Piece | Role |
|-------|------|
| `AnalyticsPageHeader` | Page header: title with an info icon whose tooltip lists the applied settings, refresh, and the «Настройки» button with its `AnalyticsSettingsDialog` behind `analytics.settings` |
| `period/PeriodPicker`, `period/periodSelection`, `period/usePeriodParam` | Period presets, their URL form and the page / card period params |
| `ChannelsSelect`, `channelsQuery` | The shops + «Прямые» multiselect and its mapping onto `includeMarketplaces` / `marketplaceAccountIds` / `includeDirect` |
| `SummaryCard` | Card shell: title, `hint`, subtitle, actions on the right, a 2px fetch bar |
| `analyticsFormat` | `ru-RU` number, money, compact and percent formatting, channel labels |
| `charts/ChannelsLineChart`, `charts/chartSeries`, `charts/intervalLabels`, `charts/useChannelColor` | The line per channel over intervals with its dashed incomplete edges, the «Всего» sum, interval labels and the channel color |
| `charts/StepMeasureToggles`, `charts/TotalToggle` | Step (and measure) toggles and the «Всего» toggle of a line chart card |
| `charts/ChartFullscreenDialog` | A chart expanded to the whole tab with its own period, channel select and the «канал × интервал» table |
| `subjects/subjects`, `subjects/SubjectName` | What a per-item row is — position, article or card: toggle labels, tooltips and nouns, and the row's name (a catalog item link, or a card image with its offer id and shops) |

A piece used by one page only stays beside that page.

`ChannelsLineChart` takes the value format (`format`) for the tooltip, legend and table, and a separate
`axisFormat` when the full figure is too wide for the axis — money charts pass `formatCompact`. The y axis starts
at zero unless a value is negative. `ChartFullscreenDialog` knows nothing of a page's URL params: the page's own
fullscreen hook hands it `ChartFullscreenState` (period, channels, their setters and `close`), the presets its
period allows and, for a preset that sends no dates, the span the server reported.

`PeriodPicker` has two variants. `toggles` is for the filter row of a page and a fullscreen chart: preset
toggles, then the ‹ › stepper or the two date fields. `compact` is for a card header, where that row does not
fit: one text button naming the period (`III квартал 2026`, `01.09 — 28.09.2026`, or the preset name for «Как у
страницы» and the rolling presets, whose dates show on hover), flanked by ‹ › for a calendar preset. The button
opens a `Popover` with the preset list; «Произвольный» keeps it open and shows the date fields under the list.
The popover is a menu like a `select`, not an overlay: it holds no history entry, since every pick is written to
the URL with `replace`.

A `SummaryCard` header follows two rules. The subtitle carries only the card's headline figures; a note on how
to read or use the card goes to `hint`, an info icon beside the title. Actions go in a fixed order — the card's
own toggles, the channel select, the period, the expand button last — and wrap to the right edge when the card
is narrow.

## Files

### The files subsystem (`components/files/`)

Three layers, plus a viewer. `FileInput` and `FileView` are pure components that know nothing about the API;
`FileControl` is the **only** layer that calls it. Compose them by passing the other two in as props:

```tsx
<SingleFileControl
  value={value}
  onChange={onChange}
  View={ImageCardFileView}
  Input={AddFileInput}
  accept="image/*"
/>
```

A control is a controlled component over a `DataFileDto`, **not** over a `File`: picking a file uploads it
immediately (`POST /api/files`) and hands the form a ready DTO, so the form only ever stores an identifier.
That is upload-first in practice; files nothing ends up referencing are collected server-side. Wire it with
`Controller` like any other field.

> **The clock is running on an open form.** A file uploaded and left unsaved past `OrphanTtlHours` (48 h) is
> collected, and the save then fails with `dataFileNotFound`.

`SingleFileControl` keeps its own hidden `<input type="file">` for the view's replace action, so a filled
control can be re-picked without deleting first. `FileListControl` uploads a batch sequentially and keeps its
own `failures` list — the upload hook holds only the last error, and a batch needs one message per file name.

**Reordering.** `FileListControl` takes `sortable` and wraps its views in `@dnd-kit` (`rectSortingStrategy` for
a wrapping row, `verticalListSortingStrategy` for a column). Position _is_ the value: the control just calls
`onChange` with a reordered array, and the owner decides what that means — for catalog images
`mapImagesToRequest` turns the index into `order`. The whole tile is the drag handle, since a photo grid is
dragged by the photo; `PointerSensor` with `activationConstraint: {distance: 5}` keeps a tap opening the viewer
instead of starting a drag. Listeners live on a wrapper inside the control, never in `FileViewProps` — the views
stay pure. The wrapper is rendered only while `sortable` is on, so a plain list has no extra DOM layer at all.

### `FileImage`

Behaves like an `<img>` but takes a file instead of a `src` and handles authorization, preview size and object
URL lifetime itself. Used wherever an image is just an image: catalog thumbnails, previews inside the viewer's
filmstrip, marketplace card avatars.

Images cannot use a plain `<img src="/api/files/…">` — the bearer token is injected by the request interceptor
in `services/apiClient.ts`, and an `src` attribute carries no `Authorization` header. So content is fetched as a
`Blob` and turned into an object URL. The consequence is **no browser HTTP cache**; React Query replaces it,
keyed by id + width, so the same image in a list and in the modal is fetched once.

> **Object URLs are revoked on a deferred tick, not synchronously.** StrictMode runs an effect's setup, cleanup
> and setup again on mount, and the URL comes from a `useMemo` that the second setup does not re-run — revoking
> in the cleanup would kill a URL nothing recreates. The revoke is queued in a module-level map and cancelled if
> a setup follows immediately.

That machinery lives in `useBlobUrl(queryKey, fetchBlob, enabled)` (`files/hooks/useFileBlobUrl.ts`). Any
endpoint that answers with image bytes builds a hook on top of it rather than repeating the fetch-and-revoke
dance — `useFileBlobUrl` for `/api/files/…`, `useUserAvatarUrl` for `/api/users/{id}/avatar`. Pass a query key
that includes every request parameter, since the blob is cached under it forever (`staleTime: Infinity`).

- **Lazy by default** via `IntersectionObserver` — a catalog page would otherwise fire a request per row. Where
  the observer is missing (oldest targeted WebViews) it degrades to eager loading, not to a blank box.
- **`previewWidth: "auto"`** measures the container, multiplies by `devicePixelRatio` and rounds **up** to an
  allowed width; the endpoint rejects arbitrary values.
- **Space is reserved** from `imageWidth`/`imageHeight` using a padding-top percentage box — CSS `aspect-ratio`
  is unsupported at the `chrome >= 49` build target.
- **External sources** go straight to `src` with `referrerPolicy="no-referrer"`, no request and no resize. An
  `http:` URL on an `https:` page is rejected up front, since the browser would block it silently.

### `FileViewerModal`

Gallery modal opened through `useModal().showModal`. It is **not tied to the files subsystem**: a `ViewableFile`
is either one of our files (`viewable(dto)`) or an external link (`viewableUrl(url)`), and mixed lists are fine —
a product photo and a marketplace card image scroll in one gallery. `useViewableSource` collapses both kinds into
one shape so the renderers never branch on the source.

```ts
await showModal(FileViewerModal, {
  files: item.images.map((i) => viewable(i.file)),
  initialIndex: 2,
});
```

The dialog takes almost the whole viewport (`96vw × 94vh`, full screen below `sm`). Arrows, the counter and the
filmstrip appear only for more than one file. `Esc` closes, `←`/`→` navigate, and Back closes the viewer
instead of leaving the page (see [`useBackClosable`](frontend-state.md#usebackclosableopen-onclose)) — the
gallery is fullscreen on a phone, where Back is what the hand reaches for. Renderers are tried in order:
image → PDF → unsupported. An `onError` drops to the unsupported card, which is also the degradation path for an
external link that turned out not to be an image.

`ImageFileRenderer` builds on `react-zoom-pan-pinch`: mouse wheel and trackpad pinch, two-finger pinch and drag
on touch, double click/tap toggles zoom, `1×`–`8×`. A floating pill at the bottom adds zoom in/out, reset, the
current zoom level (hidden below `sm`) and rotation by 90°. The image is contain-fitted, never upscaled past its
natural size, and laid out through a wrapper sized to the post-rotation footprint, so pan bounds stay correct on
a quarter turn.

Zoom splits by `ctrlKey`, the flag the browser sets on a trackpad pinch and on ctrl+wheel — nothing tries to
tell a wheel from a trackpad by the shape of its delta, which no API exposes and no heuristic gets right on a
high-resolution wheel. A plain scroll stays with the library's own wheel zoom, one `step` per notch. A
`ctrlKey` event is driven by hand instead, by a capture-phase `wheel` listener on the container that takes it
away from the library: the library flattens every delta to a full step, and a pinch fires at frame rate, which
makes the zoom jump. The listener scales by `exp(-delta × PINCH_ZOOM_RATE)` — continuous, proportional to the
gesture, and at the rate browsers use for their own trackpad page zoom — anchors the point under the cursor,
and clamps the result with `clampAxis`, which mirrors the library's `getBounds` so the image stops where a drag
would stop it. The delta is normalized first: Firefox's line units become pixels, and `MAX_ZOOM_DELTA` caps a
coarse wheel notch to a sane step while leaving a pinch's single-digit deltas untouched.

Centering is driven off that footprint rather than the library's `centerOnInit`, which fires while the content
box is still a placeholder: a **layout** effect keyed on the footprint recenters in the same frame the new
layout reaches the DOM — on a container resize (keeping the current zoom) and on rotation (back to `1×`). Three
things together keep the image from ever being painted off-centre: the container is measured synchronously in
the ref callback rather than waiting for the first `ResizeObserver` delivery, `imageWidth`/`imageHeight` from
the DTO seed the natural size so our own files have their layout before the first paint, and the placeholder
content box (an external source, whose dimensions arrive only with the image) centres its child by flexbox.

Zoom and rotation are per-file — the modal remounts the renderer by `key` on navigation.

For external sources the metadata line is blank (we have none) but keeps its height so the toolbar does not jump,
the delete button is hidden, and «Скачать» becomes «Открыть в новой вкладке» — the browser ignores `download` on
a cross-origin link.

## Marketplace

### `marketplaceUtils`

`components/marketplace/marketplaceUtils.ts` — label and colour maps for the marketplace enums plus
date/duration/price formatters. It sits in `components/` because the marketplace pages, `MarketplaceAccountChip`
and `appEntityUtils` all read it.

Yandex Market connection loads available FBS campaigns for the entered key and requires explicit selection.
Editing the key invalidates that list. Each account keeps one immutable campaign; the overview shows its business
and campaign IDs, and credential rotation must retain access to both.

`hasCapability(capabilities, flag)` exists because `MarketplaceCapabilities` is a **`[Flags]` enum**:
`JsonStringEnumConverter` sends a combination as one comma-separated string (`"warehouses, cards, sellerInfo"`),
which the generated union of single values does not describe. **Never compare `capabilities` with `===`.**

### Chips and alerts

- **`MarketplaceStatusChip`** — colours `MarketplaceSyncStatus`, and renders «Не синхронизировался» when the
  status is `null`: a freshly created account has none, and an empty cell would read as a failure.
- **`CardMappingChip`** — `isMappedToArchivedItem` **wins over the source** and renders a warning chip
  «Привязана к архивному товару»; otherwise the mapping source is shown. Renders nothing for an unmapped card.
- **`WarehouseStatusChip`** — renders the marketplace-agnostic `MarketplaceWarehouseDto.status`
  (`active`/`inactive`/`unavailable`). The per-marketplace wording is collapsed into these three server-side
  (see [marketplaces-specification.md](marketplaces-specification.md)); `externalStatus` still travels along and
  shows up as a tooltip, so «почему недоступен» stays answerable.
- **`SyncErrorAlert`** — renders an `AppFieldError` as a localized alert. The message comes from
  `resolveErrorMessage` (`code` + `args`); the English `detail` is **never** displayed. When
  `args.marketplaceResponse` is present it is appended as a monospace block — that is the raw marketplace body,
  already truncated server-side.
- **`TestConnectionButton`** — probes credentials without saving them. `accountId="new"` works before the
  account exists, because the server ignores the route id when the body carries an `apiKey`.

### `CardImage`

`components/marketplace/CardImage.tsx` — the marketplace card thumbnail, shared by the account cards tab, the
order items section and the ABC analysis. The one place in the app where the image lives on a foreign host.
Without a `src` it is a plain letter `Avatar`; with one it wraps `FileImage` in external mode (direct `src`, `referrerPolicy="no-referrer"`, no resize) under a
tooltip and hover overlay, and opens `FileViewerModal` on click rather than a new tab. Click propagation is
stopped so it does not also trigger the surrounding row.

## Organizations

### `OrganizationsSelect`

`components/organizations/OrganizationsSelect.tsx` — single-value `Autocomplete` over `GET
/api/organizations/short`. The whole list is loaded once and filtered locally, unlike `WarehousesSelect`:
organizations are a handful of rows. Takes `value: string | null` and `onChange(id | null)`; options show the
name with the INN underneath. Needs `organizations.view`.

## Document tags (`src/components/tags/`)

Receipts, orders, write-offs and stocktakes share one set of tag components keyed by `kind: DocumentTagKind`.
The picker, the bulk dialog and the bulk hook take the wider `TagPickerKind` (`DocumentTagKind | "catalog"`), so
the catalog list reuses them for its own tag pool; the filter and `DocumentTagsRow` stay document-only.
`documentTags.ts` is the only place that knows which generated endpoint serves which kind:
`documentTagsQueryOptions(kind, search?)` and `createDocumentTag(kind, name)`. The per-kind responses are all
`{id, name}`, so the options are cast to one type there and nowhere else. A new tagged document adds one arm to
each switch and one id to `DOCUMENT_TAGS_QUERY_IDS`.

- **`DocumentTagsFilter`** — list-page and metric filter: `TagFilterAutocomplete` over the whole tag list of one
  kind, loaded once and filtered client-side. List pages keep the condition in `?tags=` via `useTagFilterState`;
  the assembly worklist also remembers it, see [`OrdersAssemblyPage` grouping](#ordersassemblypage-grouping). A
  metric stores the two halves in `{kind}TagIds` and `excluded{Kind}TagIds`.
- **`DocumentTagsAutocomplete`** — free-solo picker over tag objects that creates a typed name on selection
  (the synthetic «Создать «…»» option).
- **`DocumentTagsRow`** — the «Теги» `InfoRow` of every tagged document page. Tags are editable in any status, so
  the row edits itself instead of joining the status-gated info form and calls `save(tagIds)` on every change; the
  page passes a mutation of `PATCH /{module}/{id}/tags` that writes the returned DTO into its cache.
- **`TagChips`** — read-only chips, a dash when empty; used in table cells and in `DocumentTagsRow`.
- **`BulkTagsMenu`** — the «Метки» bulk action's anchored menu. «Добавить / Снять» opens a searchable tag list
  inside the same popover, with a back item. Selecting a tag immediately applies it to the captured selection.
  Search filters the module's full tag list locally. In add mode, a nonempty name without an exact
  case-insensitive match offers «Создать и добавить»: creation updates the tag cache before applying the batch,
  so a failed batch can be retried with the existing tag. Remove mode only offers existing tags.
  The initial menu position centers it on the pointer; its top-left anchor stays fixed as the content grows,
  subject to viewport margins. Keyboard activation
  uses the action item's bottom-left corner as the anchor point.
  Loading appears as an absolute overlay over the menu without taking up layout space.
  Pending operations disable selection and dismissal; errors stay inside the menu, and success closes it
  with a notification. The menu retains its content during exit and supports Back through `useBackClosable`.
- **`useBulkTagsAction`** — the «Метки» bulk action in the `{getAction, dialogs}` shape; `dialogs` contains the menu.
  The hook captures selected ids and the click position before the toolbar dropdown closes. The module passes its
  generated `…BatchUpdateTagsMutation()`, an `invalidate` callback, its noun and
  `notFound: {code, numbersArg?, formatNumber?}` — the 404 code and the arg that lists the blocking documents, which
  the hook turns into «Не найдены или недоступны для редактирования: …». Without `numbersArg` (catalog items have
  no numbers) the message is just the `count`: «Не найдено: N позиций». Orders wrap it in
  `useOrderTagsBulkAction`; the receipt, write-off and stocktake lists and `CatalogPage` call it directly.

### Tag filters (`TagFilterAutocomplete`)

Every tag filter edits a `TagFilter` (`features/tags`): `{include, exclude}` — any of `include` and none of
`exclude`, a tag id in one list at most. The API takes the halves as `tagIds` and `excludedTagIds`
(`DirectTagIds` / `DirectExcludedTagIds` in analytics); `isTagFilterActive` feeds `FiltersBar`'s `activeCount`.

`TagFilterAutocomplete` is the shared control under `CatalogTagsFilter` and `DocumentTagsFilter`; the wrappers
only load the tag list. Clicking an option row toggles it as included, as in any multiselect, and the ⊘ button at
the row's end excludes the tag or lifts its exclusion without closing the popup. In the field an excluded tag is an
`error` chip with the ⊘ icon; clicking a chip switches it between included and excluded. «Выбрать все» includes
every tag that is not excluded; «Снять выбор» clears both halves.

`useTagFilterState(key = "tags")` keeps the condition in one URL param: ids comma-joined, an excluded id prefixed
with `-` (`?tags=a,b,-c`); a plain id list is the include-only case.

## Orders

### `OrdersListPage` slots

The orders list is shared by every order type, so type-specific behaviour arrives as props rather than an
internal `type === "fbs"` branch: `headerActions?`, `bulkActions?: (selectedOrders: OrderSummaryDto[]) => BulkAction[]`,
`extraColumns?: {key, label, render, sortBy?, align?, noWrap?, defaultHidden?}[]` (`noWrap` keeps a column such as the posting number on one line, header included), `marketplaceFilters?`, `supplyFilter?`, `defaultIncludeExternal?`, `showExternalFilter?`,
`hiddenColumns?: OrderSortBy[]`, `alwaysShownStatusDates?: OrderStatus[]`, `statusDateLabels?` and `showNotes?`. That keeps marketplace synchronization actions —
and the `integrations.sync` permission — out of the pages that have nothing to do with marketplaces.

When a fetched page contains more than 50 orders, the table virtualizes rows against the window viewport.
It measures the table body's position and the height of each mounted row, and uses spacer rows to reserve
the remaining height in the document. Fixed column widths keep the header and cells aligned during scrolling.
Select-all, Shift+click and bulk actions use the entire fetched page, including rows outside the viewport.

`OrdersListPage` owns the sortable «Площадка» column. It renders the marketplace name as a small chip in its
brand color, or «—» for an order without a marketplace. The column is always visible for FBO postings;
other order lists offer it as an initially hidden column in the display settings.
FBO postings also show «Аккаунт продавца» by default, with sorting by account name; the display settings
allow hiding this column.

`bulkActions` receives **every** selected order, not just the subset a built-in action cares about. Built-in
status transitions come from `getOrderBulkTransitions(type)` in `orderBulkTransitions.tsx`: each entry names its
source statuses, target, label and whether it is a toolbar button (`primary`), goes into the «Ещё» menu, or asks
for confirmation first. A new bulk transition is one more entry there — the page filters the selection by `from`
and sends it through `batch-transition-status`. The page merges `bulkActions`, self-assign, the applicable
transitions and the «Теги» action (every selected order, under the same edit permission) into one `BulkAction[]`
in that order; the selection toolbar appears whenever something is selected
and that list is non-empty. The selection itself is
held by [`useSelectedItems`](./frontend-state.md#useselecteditemsgetid-freshitems) as full `OrderSummaryDto` rows, so it
survives paging and filter changes: the toolbar count, the per-action subsets and `bulkActions`
all read from the accumulated selection rather than from the visible page. The hook is handed the fetched page,
so a row selected long ago is re-checked against its current status instead of the snapshot taken when the
checkbox was ticked. The bar itself is [`BulkBar`](#bulkbar). Adding an
`extraColumns` entry also widens the loader/empty-row `colSpan`, which is computed rather than hard-coded —
as does dropping the notes column with `showNotes={false}` (the marketplace pages trade it for the posting number).

Columns with `defaultHidden` use [`TableColumnsButton` / `useTableColumns`](#tablecolumnsbutton--usetablecolumns)
in the summary bar's right-hand `infoActions` slot. The list uses the `columns` query param and
`orders.<type>.columns` storage key. Only visible
columns count towards the table's `colSpan`; display preferences are independent of filters and pagination.
An extra column's `sortBy: OrderSortBy` enables server sorting through its header. Only visible extra columns
are passed to `useTableSort`, so hiding the active sort column falls back to the default order.
The FBS list offers «Рекомендуемая отгрузка» and «Сборка начата» as initially hidden columns in the display
settings. They display the marketplace's recommended ship-by time and the WMS assembly start time in local
date and time. Sorting applies across all matching orders, with missing dates last in either direction and the
order id breaking ties.
The FBS list offers «Дата получения стикера», showing the latest label fetch across the order's parcels in
local date and time, or «—» when no fetch timestamp is available. Its header sorts by the same latest fetch
timestamp across all matching orders, with missing dates last in either direction and the order id breaking ties.
Label regeneration updates the timestamp;
label cache cleanup clears it. `DateTimeText` shares the date/time presentation with `DateTimeTableCell`.

Внешние заказы (`IsExternal`, см. [orders-specification.md](orders-specification.md#внешние-заказы)) скрыты из
списка по умолчанию; их показ включают редко, поэтому тумблер — квадратный `ToggleButton` с одной иконкой `AltRoute` (заказ шёл в обход склада) и
подсказкой в слоте `actions` у `FiltersBar`, справа от фильтров. Он шлёт `includeExternal`, подсвечивается, пока
включён, и сделан 40×40 — ровно по высоте соседних `size="small"` полей. Раздел, где
внешними являются **все** заказы, поднимает тумблер пропсом `defaultIncludeExternal` — иначе он открывался бы
пустым. Само стартовое положение в URL не пишется: параметр `external` появляется только тогда, когда
пользователь отклонил его от умолчания раздела. Там, где выбор между внешними и складскими заказами
бессмысленен, тумблер убирается совсем — `showExternalFilter={false}`.

`hiddenColumns` перечисляет колонки из базового набора (`number`, `status`, `warehouseName`,
`plannedShipmentAt`, `createdAt`), которые разделу не нужны: колонка исчезает и из шапки, и из строк, вместе с
ней уходит парный фильтр («Склад» в панели для `warehouseName`, табы статусов для `status`) и его значение
перестаёт попадать в запрос. `colSpan` пересчитывается сам.

Статусный фильтр — это [`StatusTabs`](#statustabs) над панелью фильтров. Колонка «Статус» в таблице остаётся и
при выбранном табе.
Первый таб «Активные» выбран по умолчанию и передаёт в API массив `statuses`: `draft`, `confirmed`, `assembly`,
`assembled`. Его счётчик — сумма этих статусов из `meta.statusCounts`. В URL отсутствие `status` означает
«Активные», `status=all` — «Все», отдельный статус сохраняется своим именем. При скрытой колонке `status`
оба статусных ограничения отсутствуют в запросе.

В сводке над таблицей две просрочки по `plannedShipmentAt`: «Просрочена сборка» (`error.main`) — заказ ещё не
собран (черновик, подтверждён, на сборке), и «Просрочена отгрузка» (`warning.main`) — собран, но не отгружен.
Обе кликабельны и включают фильтр `overdue=assembly|shipment` в URL, повторный клик его снимает. Числа
учитывают выбранный таб, но не сам `overdue`, поэтому вторая просрочка не обнуляется, пока включена первая.
На вкладке «Черновик» списка FBS рядом стоит «С непривязанными товарами» (`warning.main`, `meta.unmappedOrderCount`) —
сколько черновиков не перейдёт в работу, пока их товары не привяжут к каталогу; при нуле счётчик скрыт. Сервер
считает его только для `type=fbs&status=draft`, в остальных списках отдаёт 0. Клик включает фильтр `unmapped=1` в
URL, повторный клик снимает. Фильтр уходит в запрос только на этой вкладке: на другом табе он не действует, а
вернувшись на «Черновик», пользователь видит его снова включённым. В отличие от просрочек, `unmapped` сужает и
счётчики табов.

Даты в таблице (`Плановая отгрузка`, `Создан` и статусная колонка) рисует `DateTimeTableCell`: дата первой
строкой, время под ней капшеном; вертикальные отступы ячейки поджаты, чтобы строка таблицы почти не подросла.

Статусный фильтр добавляет свою колонку с отметкой времени: `Собран` (`assembledAt`) при `status=assembled` и
`Отгружен` (`shippedAt`) при `status=shipped`. Колонка встаёт после «Создан», сортируется наравне с остальными
(`OrderSortBy.AssembledAt` / `OrderSortBy.ShippedAt`) и учитывается в вычисленном `colSpan`. Список колонок,
переданный в `useTableSort`, меняется вместе с фильтром, поэтому при уходе
со статуса сортировка по исчезнувшей дате откатывается к дефолтной (`number`, `desc`). Остальные статусы
колонку не получают — в модели заказа других отметок времени нет. Раздел, которому такая дата нужна всегда,
называет статусы в `alwaysShownStatusDates`: их колонки стоят независимо от фильтра и не дублируются, когда
фильтр указывает на тот же статус. Заголовок такой колонки переопределяется через
`statusDateLabels: Partial<Record<OrderStatus, string>>` — там, где отметка означает не то же, что в складском
заказе.

`marketplaceFilters` renders `MarketplaceOrderFilters` (marketplace / account / posting status) and is the only
thing that puts `marketplaceType`, `marketplaceAccountId` and `marketplaceStatus` into the query — Direct never
sends them. The three filters live in the URL as `marketplace`, `account` and `mpStatus`; `status` stays the WMS
status. Marketplace and account share one Select: each marketplace is a bold item followed by its accounts,
indented, and a pick sets one half and clears the other (`onSourceChange(type, accountId)`, batched by
`setParam` into one navigation). An account already implies its marketplace, so the two never travel together.
The closed Select shows «Ozon · <аккаунт>» for an account. Item values are the account id or `type:<marketplace>`.

The picker never falls back to «Все маркетплейсы» while it is uncertain: on a deep link that carries `account=`
before the account list arrives, the Select renders a temporary «Загрузка…» item for that id. Collapsing to the
empty value would show a filter the URL and the request do not agree with.

### `OrderCompositionPreview`

В FBS столбец «Состав» использует вариант `composition`: название единственной уникальной позиции каталога
или «Несколько», если позиций несколько. Повторения одной позиции в разных коробках считаются одной
позицией. Название приходит в ответе списка и показывается без всплывающей подсказки. Наведение на
«Несколько» открывает тот же поповер, что и в столбце «Штук».
Новые столбцы FBS скрыты по умолчанию, а существующие доступны для отключения с сохранением выбора.
Даты сборки и отгрузки также автоматически показываются на соответствующих статусных вкладках.

Колонка «Штук» в списке заказов — это не просто чип с числом, а точка входа в состав заказа.
`OrderCompositionPreview` рисует тот же чип (`order.componentCount`, прочерк при `boxCount === 0`) и по ховеру с
задержкой 250 мс открывает `Popover` с составом: коробки, позиции с количествами, в подвале — «N коробок · M шт».
Заголовки коробок появляются только когда коробок больше одной; имя коробки берётся у
`formatBoxLabel(box, boxes)`, которому отдаётся весь список коробок превью, включая пустые — иначе нумерация
поехала бы. Хвост за лимитом показан строкой «… ещё N позиций» по `hiddenPositionCount`.

Запрос (`GET /api/orders/{id}/composition-preview`, см.
[orders-specification.md](./orders-specification.md#превью-состава)) включается только после первого наведения
(`enabled`) и живёт со `staleTime` в минуту, так что список заказов не платит за состав тех строк, к которым не
притронулись. Пока ответа нет, в поповере стоят три скелетона фиксированной высоты — паддинги не прыгают.

Две вещи, без которых это не работает внутри таблицы. Чип получает `position: relative; z-index: 1`: строка —
[`LinkTableRow`](#linktablerow), её сплошная ссылка-оверлей лежит ниже и иначе съедает ховер. А у `Popover`
корневой слот получает `pointerEvents: "none"`, бумага — `pointerEvents: "auto"`: невидимый бэкдроп модалки
перехватил бы ховер на остальной таблице. `disableScrollLock` — чтобы открытие поповера не дёргало вёрстку
страницы. Закрытие отложено на 150 мс, а бумага сама гасит таймер по `onMouseEnter`, так что курсор успевает
переехать с чипа в поповер.

### `OrderCompositionSummaryDialog`

Действие «Посчитать…» в `BulkBar` списка заказов (`useOrderCompositionSummaryAction`, всегда в «Ещё», на всех
страницах `OrdersListPage`) открывает модалку со сводкой состава выбранных заказов, включая скрытые фильтрами
(см. [orders-specification.md](./orders-specification.md#сводка-состава)). Id заказов фиксируются в момент клика.

Таблица — позиция с артикулом, «Кол-во, шт.», «Заказов», в подвале итог по позициям и штукам. Сортировка по клику
на заголовок живёт в локальном стейте, а не в URL через `useTableSort`: параметры модалки столкнулись бы с
сортировкой самого списка. По умолчанию — по количеству по убыванию, при равенстве — по названию. «Копировать»
кладёт в буфер строки `Название (артикул) — N шт.` в текущем порядке и строку «Итого».

Название позиции — `CatalogItemLink`, открывающий `CatalogItemDrawer` из локального стейта
(`useDrawerLocalState` + `backClosable`), а не через search-param: модалка держится на `useBackClosable`, и
вложенный в неё оверлей хранит открытость у себя ([Overlays](./frontend-state.md#overlays)).

### `useAssemblyCheckAction`

Действие «Получится ли собрать?» в `BulkBar` списка заказов, на всех страницах `OrdersListPage`, рядом с
«Посчитать…». По клику id выбранных заказов уходят в `POST /api/orders/assembly-check/preview` (кнопка
показывает ожидание), ответ превращается в `SelectedTaskInfo[]`, и открывается
[`BatchAssemblyDialog`](./frontend.md#ordersassemblypage--диалоги-фулфилмента) с `mode="check"` (см.
[orders-specification.md § Проверка сборки](./orders-specification.md#проверка-сборки)). Заказ с `Unit`-заданием
выпадает целиком, задания без остатка пропускаются. Выпавшее перечисляет `notice` диалога: «Не проверяются: не
черновик, не подтверждён и не на сборке — N заказов; с единичными товарами — …; уже собраны полностью — …».
Хук отдаёт `{getAction, dialogs}`, `dialogs` рендерит вызывающий.

### `src/components/orders/marketplace/`

FBS-only pieces: `SyncOrdersButton` / `SyncOrdersDialog` / `SyncOrdersAccountAccordion` / `SkippedOrdersList`
(the import dialog and its per-account results), `useDownloadLabelsAction` / `DownloadLabelsDialog` /
`DownloadOrderLabelButton` / `LabelsErrorDialog` / `useDownloadLabels`, `MarketplaceOrderStatusChip`,
`MarketplaceOrderFilters` (shared by FBS and FBO, reads `/accounts/short` so a warehouse role without
`integrations.view` still gets the account picker; its optional `counts` takes the list meta's
`marketplaceTypeCounts`, `marketplaceAccountCounts` and `marketplaceStatusCounts` and puts an
[`OptionCount`](#optioncount) on each marketplace, account and posting status — «Все» options stay without one),
and `marketplaceOrderUtils` for the label and colour maps.

`SyncOrdersButton` and `SyncOrdersDialog` share the account picker, progress and per-account results for both
FBS header actions. The default mode imports orders; `statusesOnly` labels the action «Обновить статусы» and
starts `OrdersBackground` for each selected account, preserving successful starts if another account fails.
This mode also discovers orders and imports returns, but never confirms FBS drafts. Its picker warns about
unreadable credentials and running syncs; catalog and warehouse mappings do not gate this background pass.

`PostingNumberLabel` is the compact posting label for places with room for a single number, currently the
`OrdersAssemblyPage` summary. Once the posting has a `labelBarcode` it shows the barcode — what the assembler
scans off the label — as a `CopyableText`, and puts the posting number into an interactive tooltip as a second
`CopyableText`, so both stay copyable. Before packing there is no barcode yet, and the posting number itself is
shown and copied.

Marketplace supplies (`marketplaceOrder.supply`, Wildberries only) have three pieces. `MarketplaceSupplyLabel` is
the two-line cell — creation date and time on top, the name smaller below (the supply id when the name is empty),
the supply id in a tooltip; with `onFilter` it is a [`HoverActionLink`](#hoveractionlink) with a filter icon,
raised above the `LinkTableRow` overlay. `MarketplaceSupplySelect` is the filter picker: an `Autocomplete` over
`GET /api/orders/supplies`, newest first, searched on the server only by typed text (the label a pick writes into
the input does not search), narrowed to the account picked in `MarketplaceOrderFilters`, and it resolves an id from the URL through `GET /api/orders/supplies/{id}` — a 404 there clears the filter rather than leave an empty picker over an empty list.
`useSupplyFilterState` keeps the filter in the `supply` URL param. `OrdersListPage` with `supplyFilter` renders the
picker in its `FiltersBar` and sends `supplyId`; the FBS page's «Поставка» column calls the same hook, so a click
on a supply in a row sets the filter without the cell reaching into the list's state.

`MarketplaceOrderStatusChip` shows the posting's `returnState` in place of its status: «Частичный возврат»
(`warning`) or «Полный возврат» (`error`), with the marketplace status moved into the tooltip. A `cancelled`
posting always reads «Отменён» — the cancellation outranks any return on it. The return badge itself is
`MarketplaceOrderReturnChip`, which renders nothing for `none`. The order page passes `ignoreReturn` to the status
chip and puts `MarketplaceOrderReturnChip` beside it in the «Статус на площадке» row, so both are visible there.
`MarketplaceOrderReconstructedChip` — outlined «Из отчёта», nothing when `isReconstructed` is false — marks a posting
the history backfill rebuilt from the finance report; its tooltip warns that status and price are approximate. It
sits next to the status chip on the order page and in the FBO list's «Статус на площадке» column.
The order page also shows returns per line and per record: `OrderMarketplaceItemsSection` puts a «Возвращено» chip beside the quantity of every line with
`returnedQuantity > 0`, and `OrderMarketplaceReturnsDetails` adds a «Возвраты» row to `OrderMetaSection` whose
button expands every return record of the posting. Records with `isCountedAsReturn = false` stay in that list,
dimmed and marked «Не засчитан».

`OrderFinanceDialog` opens from «Финансы и история» beside the marketplace composition title on `OrderPage`.
The button and dialog require `analytics.view`. Its open state lives in the `finance` search parameter;
Back closes it, and `useRetainedValue` preserves the body through the exit transition. The money tab shows
order prices and `FinanceAccrualsSection`: signed journal rows, totals separated by currency, and links to
orders. The WB-only `OrderExemplarHistory` tab selects an exemplar and groups its known events by Moscow day,
with the current order highlighted and a separate total for the exemplar. On phones the dialog is fullscreen
and journal rows render as cards. Accrual category labels live in `features/marketplace/accrualCategories.ts`
and are shared with payout analytics.

`SyncOrdersDialog` picks accounts with `MarketplaceAccountPicker` and puts a warning icon at the end of a row
through `renderExtra` when the run will skip something for that account.

While the start request is in flight or any picked run is still `running`, `SyncOrdersDialog` shows an
indeterminate `LinearProgress` under the title. While the start request is in flight the dialog cannot be
closed at all, so its `onSuccess` never lands on a closed dialog; while a run is going, closing (backdrop,
Escape, «Закрыть») goes through `showConfirm` — the runs keep going on the server, only the live view is lost.
A failed runs fetch does not count as running. Back is blocked for that time
(`useBackClosable` with `blockBack`), because the popped history entry could not be restored if the user
chose to stay.

Once any run reports a skipped order with non-empty `offerIds` (a card problem, not a warehouse one),
`SyncOrdersDialog` puts a `warning` `Alert` at the top of the content telling the user to contact an
administrator to map the cards.

Labels are downloaded from two places and both need the same request, so the call lives in the
`useDownloadLabels` hook: it calls `ordersGetLabels` with `parseAs: "blob"`, unwraps the error via
`parseProblemFromBlob` and returns it as `{message, postingNumbers}`. Labels open for a look before printing:
the hook reserves a tab with `reserveBlobTab()` before the request — the click is still the current gesture
there — shows the PDF in it on success and closes it on any failure. The components stay markup.

Printing fills `LabelFileId`, and button availability depends on it, so after a successful download the hook
invalidates the order list and every printed order's card — otherwise the button would stay greyed out until a
manual refresh.

- `useDownloadLabelsAction` — the bulk action in the FBS list's selection toolbar. `getAction(orderIds)` returns
  the `BulkAction`; its click captures those ids and opens `DownloadLabelsDialog`, which `OrdersFbsPage` renders
  from the hook's `dialogs`. «Количество копий» defaults to one each time the dialog opens. The PDF puts
  all copies of each label page together in the selected sort order. The dialog also offers
  a «Группировать по» choice (`Не группировать` / `По артикулам` / `По магазинам, затем по артикулам`; the choice survives a reload in
  `localStorage` under `orders-labels-grouping`) and a «Перегенерировать этикетки» checkbox that maps to
  `forceRegenerate` — unlike the grouping it is **not** remembered and resets whenever the dialog closes, since
  a stuck flag would refetch every label from the marketplace on each print. A «Печатать название аккаунта»
  checkbox maps to `printAccountName`; it is not remembered either and follows the grouping — switching to
  `По магазинам, затем по артикулам` ticks it, any other grouping clears it, and the user can override it either
  way. On close it resets to that grouping default. «Печатать артикул» maps to `printArticle`, defaults to
  enabled and resets to enabled on close. It controls the WMS article overlay independently of the account
  name and grouping. An informational alert appears when the captured selection contains multiple marketplace
  types; downloading remains available. It sends **all** selected orders:
  the action _could_ know in advance whether an order has a stored label, but filtering the user's selection for
  them is not its job — the server's refusal comes back with a clear message.
- `useRebindOrdersAction` — the bulk «Обновить привязку» action in the FBS list's selection toolbar.
  `getAction(selectedOrders)` returns `null` when no selected order passes `isRebindable` (FBS, not external,
  `confirmed`), otherwise a `BulkAction` counting only those; the click opens a confirmation and the outcome —
  rebound, unchanged and refused orders — comes up in `RebindResultDialog`. The order page uses `isRebindable`
  for its own «Обновить привязку» button, painted `warning` while a line's snapshot differs from its card's
  mapping.
- `DownloadOrderLabelButton` — the button in the FBS order page header. It opens `DownloadLabelsDialog`
  and downloads the order's labels with the selected print options. It takes `MarketplaceOrderDetailsDto`, whose `parcels`
  carry the labels: the button is always visible but greys out when some parcel has no `labelFileId` and the
  status is not `awaitingDeliver`, with a tooltip explaining why.
- `LabelsErrorDialog` — the refusal is shown as a modal rather than a snackbar: both `marketplaceLabelNotReady`
  and `marketplaceOrderNotAwaitingDeliver` carry a list of postings in `args.postingNumbers`, and a list of
  thirty numbers does not fit a snackbar and times out before it can be read. The last error is held in state
  until the closing animation finishes, otherwise the modal empties in front of the user.

### `FulfillmentsDrawer`

Read-only right-hand drawer listing what was actually picked for one order position: source cell breadcrumb,
inventory number for `Unit`, chosen variant for `Variation`, an expanded component table for `Bundle`, plus who
assembled it and when. Opened from the order page's «Коробки и состав» and «Задания на сборку» cards, and from
the eye `IconButton` on every component row of `OrdersAssemblyPage`.

Every catalog item inside the drawer is a `CatalogItemLink` opening a nested `CatalogItemDrawer`, held in local
state (the drawer's own open state is local too, so the URL stays out of it): the card
headline uses the optional `catalogItemId` prop — the position's own item, which `AssemblyFulfillmentDto` does
not carry, so callers pass it down; the «Вариант: …» row uses `resolvedCatalogItemId`; bundle rows use each
component's `catalogItemId`. Without `catalogItemId` the headline renders as plain text.

Helpers in `components/orders/orderAssemblyUtils.ts`:

- `countFulfilledQty(fulfillments)` — progress count; a `Unit`/`Bundle` fulfillment always counts as 1.
- `getFulfillmentKind(fulfillment)` — `"unit" | "bundle" | "standard"`, so the three call sites don't each
  re-derive it.
- `collectBoxComponentFulfillments(order, orderBoxId, catalogItemId)` — fulfillments hang off
  `AssemblyTaskBoxComponent`, so an order box component's ones have to be gathered across every assembly task
  that took on that box.

### `OrdersAssemblyPage` accordions

Every order in the assembly list is one `AssemblyOrderAccordion`, whatever its task count — the top level is
always the order, so rows line up.

Orders start collapsed. An order with several tasks renders one `AssemblyTaskAccordion` per task, each with its
own summary: batch checkbox, status chip, positions progress. The order summary carries the tasks counter.

An order with exactly **one** task carries that task's status chip in its own `AccordionSummary` and shows
`fulfilled/total позиций` instead of the tasks counter. The task itself is rendered as
`<AssemblyTaskAccordion inline />`: with `inline` the component returns just the body — boxes, component rows,
«Начать»/«Завершить» — without an `Accordion` of its own.

Both accordions dim themselves while their order or task is being reread, through the `RefreshingAccordionHeading`
slot — see [frontend-realtime.md → Assembly screen](frontend-realtime.md#assembly-screen).

Every order summary opens with a selection checkbox covering all tasks of that order: `checked` when they are all
selected, MUI's `indeterminate` when only some are. Toggling it calls `onTaskCheckChange` per task, so the page
keeps its flat `selectedTaskIds` set. Group headers and the «Выбрать все» row above the list do the same over
their groups' orders and over every visible order.

With nothing selected that bar shows the list summary instead: the number of orders on assembly and the
positions progress — `fulfilled из total` over `getTaskProgress` of every visible task, so the counters follow
the warehouse/search/tag filters. The assembly endpoint is not paginated, so both numbers are derived from the
loaded orders rather than from a server-side meta block.

Any task can be selected. The selection feeds a [`BulkBar`](#bulkbar) that counts selected orders and offers
«Собрать задания» and «Скачать этикетки». «Собрать задания» takes only the selected tasks for which
`getBatchDisabledReason(task, eligible)` in `batchEligibility.ts` returns an empty string, and needs
`canFulfill`. «Скачать этикетки» takes the marketplace orders among the selected ones. That reason is also the
tooltip of the per-task checkboxes. The selection outlives the filters, as on the other lists: a task hidden by
the warehouse/search/tag filter stays selected, and the selection counter and both actions include it; the bar
shows how many of the selected orders are hidden through its `hiddenCount`. They are
built from the whole loaded worklist, so a selected task that has since left the worklist drops out of them.
«Выбрать все» covers only the visible orders and leaves hidden selections untouched.

The order summary is split into two groups: a head (checkbox, order number link, progress caption pushed right
with `margin-left: auto`) and a chip row (order type, warehouse, marketplace account, the sole task's status,
posting number). From `md` up both groups are `display: contents`, so their children join the summary's own flex
row and it reads as a single line; `order: 1` on the progress and `order: 2` on the posting number keep those
two at the end of it. Below `md` the summary becomes a column of the two groups, and the chip row wraps.

### `OrdersAssemblyPage` grouping

The «Группировка» select in the filters bar splits the order accordions into groups; the value lives in the
`group` query param and is mirrored into `localStorage` under `ASSEMBLY_GROUPING_STORAGE_KEY` via
`useSyncedWithQueryAndStorageState`, so opening the page without the param restores the last chosen mode while a
shared link still wins. The tag filter is kept the same way under `ordersAssembly.tags`: the worklist is opened
many times a day with the same tag set. An empty filter is written as `tags=` instead of being dropped, so a
cleared filter stays cleared on the next visit. `groupAssemblyOrders(orders, grouping)` in `assemblyGrouping.ts` is
a pure client-side split of the already loaded list, so a new mode is one more `AssemblyGrouping` member plus a
`case` in `getGroupKey` returning `{key, label, rank}`. Groups sort by `rank`, then by label — `rank` pins fixed
orders (task status, order type, marketplace via `MARKETPLACE_TYPE_RANK`) and pushes catch-all groups («Без магазина», «Пустой состав») to the end.

- `status` uses the order's summary status: all tasks `done` → «Готово», all `pending` → «Ожидает», anything
  else → «В работе». Order status itself is always `Assembly` on this page, so it can't group anything.
- `composition` keys on the order boxes' catalog items with quantities summed across boxes, so orders group
  only when their whole content matches; the label lists `name ×qty`.

Each group is an `AssemblyOrderGroup`: a header with a chevron, label, order count and a batch checkbox over
every selectable task of the group (feeding the same `onTaskCheckChange` as the order checkboxes), and the order
accordions below it in a `Collapse` with `unmountOnExit`. Groups start collapsed; clicking anywhere on the header
except the checkbox toggles it. The expanded state is local to the group and keyed by `${grouping}:${key}`, so
switching the mode remounts every group collapsed. With `none` the orders render as a plain list with no group
wrapper.

### `components/marketplace/MarketplaceAccountChip`

The marketplace account chip: account name, colored by `MARKETPLACE_TYPE_COLORS`, linking to
`/marketplaces/{accountId}`. Takes `accountId` / `name` / `type` — the sources differ (an account
object, a flattened `MarketplaceOrderDto`) — plus an optional `search` for the link's query string
(`?tab=warehouses`, `?tab=cards&item=…`), and passes the remaining `ChipProps` through. The click
`stopPropagation()`s, so it stays safe inside accordion summaries and clickable rows.

Call sites: `OrderMetaSection` («Магазин»), the `OrdersAssemblyPage` order row, `CatalogItemDrawer`
(«Привязан к карточкам») and `WarehouseViewPage` («Привязано к складам маркетплейсов»).

### `components/marketplace/MarketplaceAccountPicker`

Checkbox list of marketplace accounts with «Все Ozon» / «Все Wildberries» / «Все Яндекс Маркет» shortcuts (shown only for types
present in the list). Generic over any `{id, name, type}` row; the selection is a controlled `Set<string>`
(`selected` / `onChange`). `renderExtra(account)` puts per-row content at the end of the row, such as a warning
icon. Used by `SyncOrdersDialog` and `AutoMapCardsDialog`.

## Warehouse & scanning

### `WarehousesSelect`

Autocomplete over warehouses, single or multi, debounced (300 ms) on `warehousesGetForSelectOptions` (`GET /api/warehouses/for-select`, fuzzy, ordered by search relevance).

- **Single mode** — the value is a warehouse `id` (`string | null`), resolved through
  `warehousesGetByIdOptions` so an id outside the current search page still renders its name; `onDtoChange`
  reports the resolved `WarehouseSummaryDto` on load and on every change.
- **Multi mode** — value and `onChange` work with `WarehouseSummaryDto[]`, and selected warehouses are merged
  into the option list so a chip survives a search that does not match it.

`canAutoSelect` (single mode only) picks the sole warehouse for the caller: it fires **once**, and only while
the value is empty and the search box is untouched. The count comes from a separate unfiltered `pageSize: 1`
query the flag enables, not from the search query — a search narrowing the list to one result must not
silently change the value. That same query also turns the select `disableClearable` while exactly one
warehouse exists, so the caller does not have to count them itself; passing `disableClearable` explicitly
still wins. Both behaviours are gated on the flag itself, not just on the query's `enabled`: a disabled
query still serves data another select put in the cache, so a select without `canAutoSelect` never
auto-selects or locks the clear button.

`counts` (single mode) puts an [`OptionCount`](#optioncount) next to every option, keyed by warehouse id; a
warehouse missing from the map shows zero. Without it a caller's own `renderOption` passes through.

### `features/warehouse/`

Read-only warehouse visualization shared between pages. `WarehouseCanvas` is a generic pan/zoom Konva canvas
managing its own refs, scale and auto-fit; its root is a `position: relative` full-size `Box`, so **the caller
must wrap it in a container with a fixed height**. The caller also decides the `fill` colour per storage place
and may override the text label — that is why the render item type is the component's own, not the DTO.

`StoragePlaceNodeTree` is a read-only `SimpleTreeView` that builds the tree internally from a flat list, and
optionally shows a coloured dot per node when `hasOrderItems` is present. The optional `renderNodeActions(node,
isLeaf)` slot places actions at the right of each row; callers stop click propagation on interactive actions.

`WarehouseEditPage` has a **separate** `WarehouseCanvas` of its own with drag/resize/add behaviour — do not
confuse the two.

### `SortableNodeTree`

Drag-and-drop tree used only in `StoragePlaceDrawer` edit mode (`@dnd-kit`). Renders a recursive tree from a flat
`StoragePlaceNodeDto[]` (sorted by `order` then `name`); each sibling group is its own `SortableContext`.
**Only same-level reordering is allowed** — dragging across parent boundaries is a no-op. Fires
`onReorder(NodeOrderItem[])` with zero-based index positions for the affected siblings. `isDisabled` blanks all
actions and the drag cursor while API mutations are in flight.

### `ScannerBlock`

Orchestrates the full camera scan loop: acquires a stream via `useCameraStream` (the preferred device id
persists in `localStorage`), renders `ScanArea` / `ScanFrameOverlay` / `ZoomControls` / `CameraSelectDialog`,
and per frame tries the native `BarcodeDetector` first, where the browser has one, on the raw video frame. When
there is no detector or it finds nothing, the frame is captured to canvas, Otsu-binarized and decoded with
zxing-wasm — on every frame without a detector, on every second frame with one. Inverted (light-on-dark) codes
are covered by zxing-wasm's own `tryInvert`, on by default in its reader options. Both read DataMatrix, EAN13,
Code128 and QR — every type `PrintPage` prints (`utils/qrTools.ts`). Decoded values arrive via `onScanned`.
A frame is taken every 100 ms.

### `StorageNodePickerContent`

Shared body of the storage-node picker dialogs (`components/shared/`). Four tabs:

| Tab    | Behaviour                                                                                      |
| ------ | ---------------------------------------------------------------------------------------------- |
| Карта  | `WarehouseCanvas`; clicking a storage place selects it and jumps to the Схема tab              |
| Схема  | Storage place `Select` + `StoragePlaceNodeTree` scoped to it (parent nodes are not selectable) |
| Камера | `ScannerBlock`                                                                                 |
| Сканер | Hint text; the hardware scanner is bound globally via `useHardwareScanner` while `open`        |

**Scanning is warehouse-wide, not limited to the storage place chosen in the Схема tab.** The picker loads
`GET /api/warehouses/{id}/print` while open, which returns every node of the warehouse as `{id, name: string[]}`
(full path, root-first). A scan is resolved with `parseEntityBarcode`; only `storagePlaceNode` payloads are
accepted, anything else fails with an inline `Alert`. On a hit the picker calls `onSelect` with the node's full
path and also switches the Схема `Select` to the owning storage place, matched by the path root (`name[0]`) —
the print DTO carries no storage place id, so places sharing a name inside one warehouse can switch the dropdown
to the wrong one (cosmetic only; the selected node is still correct).

Each failed scan bumps a `scanKey` that remounts `ScannerBlock` so the camera re-arms.

A scan that arrives before the node list has loaded does **not** report "не найдено" — it shows «Ячейки склада
ещё загружаются, повторите сканирование» instead. If the list request failed, the scan triggers a `refetch` and
asks the user to scan again.

### `useNodeItemCount(nodeId, catalogItemId)`

Сколько штук одной позиции лежит в одной ячейке: `GET /api/storagePlaces/nodes/{nodeId}/item-count`. Возвращает
`number | null` — `null`, пока неизвестно. Считает и групповой остаток, и экземпляры `Unit`.

Ячейка адресуется сама по себе, без места хранения: дефолтная ячейка склада и отсканированная этикетка дают
голый `nodeId`, а `GET /api/storagePlaces/{id}/nodes?catalogItemId=` требует места. React-query кэширует по паре
`(nodeId, catalogItemId)`, поэтому дерево комплекта, где половина слотов смотрит в одну ячейку, шлёт один запрос
на пару, а не на слот.

### `useDefaultStorageNode(warehouseId, enabled?)`

Fetches the warehouse's default storage cell via `GET /api/warehouses/{id}/default-node`. Returns
`SelectedNode | null` — `null` while loading, on error, or when the warehouse has no default assigned. `enabled`
(default `true`) gates the query, e.g. to skip it for non-`standard` catalog item types that need no cell.

Used to pre-fill node pickers instead of requiring a manual pick every time — see
[orders-specification.md § Дефолтная ячейка склада](orders-specification.md#дефолтная-ячейка-склада-в-фулфилменте)
for the override-over-default merge used in `AddFulfillmentDialog` / `BatchAssemblyDialog` (directly
`setState`-ing from inside a `useEffect` trips the `react-hooks/set-state-in-effect` lint rule).
`AddPlacementDialog` calls the same endpoint directly, since it only seeds initial state once and never merges
with a live override.

`useDefaultStorageNodeQuery(warehouseId, enabled?)` is the same query with the loading and failure states kept:
`{node, isPending, isError, error}`. Take it when the difference matters — the endpoint answers 404 for "no
default assigned", so collapsing that into the same `null` as a network failure would tell the user to go and
assign a cell they already have. `AutoAcceptDialog` uses it; `useDefaultStorageNode` is the thin wrapper that
returns just `node`.

## Forms

### `FormTextField`

Thin RHF + MUI `TextField` integration wrapping `Controller` and wiring `error`/`helperText` from `fieldState`.
**Use it in all RHF forms instead of a manual `Controller` + `TextField`.** For fields needing a custom
`InputAdornment` (a password show/hide toggle, for instance) drop to `Controller` directly.

```tsx
<FormTextField
  control={form.control}
  name="username"
  label="Логин"
  rules={{ required: "Обязательное поле" }}
  fullWidth
/>
```

### `TextFieldWithScanner`

`FormTextField` with a scan source: a camera button at the end of the field (shown only where `getUserMedia`
exists) opens a dialog with a lazily loaded `ScannerBlock`, and while the field is focused a hardware scan
(`useHardwareScanner`, Capacitor build only) goes into it as well. The listener is mounted only while focused,
so a scan lands in the field the user is on. `parseScan(raw)` turns the scanned text into the value; it defaults
to the trimmed scan. The camera dialog closes on Back (`useBackClosable`) and takes only the first code per
opening.

The catalog forms pair it with `utils/gtinUtils.ts`: the GTIN field uses `gtinFromScan` — the GTIN of a
«Честный знак» mark (AI `01`, with an AIM prefix or leading GS stripped) or a plain EAN/UPC padded to 14 digits —
and the barcode field uses `barcodeFromScan`, which turns a mark into the EAN-13 it carries and leaves any other
code as scanned.

```tsx
<TextFieldWithScanner
  control={control}
  name="gtin"
  label="GTIN"
  parseScan={gtinFromScan}
  rules={{validate: validateGtinField}}
/>
```

### `FormTimeZoneField`

RHF-поле выбора часового пояса: `Autocomplete` в режиме `freeSolo` со списком из
`Intl.supportedValuesOf("timeZone")`. Пустая строка коммитится как `null`, чтобы «не задан» и «пустая строка»
не разъезжались, а `freeSolo` оставляет поле рабочим там, где `supportedValuesOf` недоступен: список тогда
пуст, а ввод руками работает. Используется карточкой склада (`WarehouseMetaForm`) и
`StockForecastSettingsDialog` — обе формы правят одно и то же поле `Warehouse.TimeZoneId`.

```tsx
<FormTimeZoneField
  control={form.control}
  name="timeZoneId"
  helperText="Пусто — пояс вызывающего или сервера"
/>
```

### `DateField`

Native `type="date"` `TextField` for a date bound to state that lands a render later — a URL param set through
`setParam`, which commits in a transition. Takes `value: string | null` (`yyyy-MM-dd`) and calls
`onChange(value | null)` on every keystroke. While focused it shows its own draft instead of `value`: a
re-render with the stale value would reset the segment being typed, so `15` in the day would end up as `05`.
On blur it goes back to showing `value`. The label is always shrunk. Every date filter kept in the URL uses it;
a date in a form bound to local or RHF state can stay a plain `TextField`.

### `ClampedIntegerField`

Number `TextField` for editing an integer quantity. Keeps raw keystrokes uncommitted — including a temporarily
empty field — until blur, so the min/max clamp does not fight the user while they type or clear the field. Use
this instead of hand-rolling `Math.max(min, Number(e.target.value))` in an `onChange`, which snaps an emptied
field back to the min on every keystroke.

`min` defaults to **1**; pass `min={0}` wherever zero is a legitimate value (stocktake counting relies on this).

For a quantity where "not entered yet" differs from zero, pass `nullable`: `value` and `onCommit` then take
`number | null`, and an emptied field commits `null` on blur instead of snapping to `min` (receipt «Принято»
column, with `placeholder="—"`).
If `value` changes externally — after a mutation invalidates and refetches — the displayed text re-syncs,
**unless the field is currently focused**, so it never clobbers an in-progress edit.

Works with local state (`value` / `onCommit`) and inside RHF through a `Controller` — wire `onCommit` to
`field.onChange` and pass `name` / `inputRef` so error autofocus on submit still finds the input:

```tsx
<Controller
  control={form.control}
  name="count"
  rules={{
    required: "Обязательное поле",
    min: { value: 1, message: "Минимум 1" },
  }}
  render={({ field: f, fieldState }) => (
    <ClampedIntegerField
      name={f.name}
      inputRef={f.ref}
      value={f.value}
      onCommit={f.onChange}
      label="Количество"
      error={!!fieldState.error}
      helperText={fieldState.error?.message}
    />
  )}
/>
```

`field.onBlur` is not forwarded, so a form using `mode: "onBlur"` gets no blur-triggered validation for these
fields — the commit goes through `onChange` instead.

**Calculator popover.** Typing `+`, `-`, `*` or `/` in the field opens a popover under it, seeded with the
current value and that operator (`12+`). Enter evaluates, rounds with `Math.round`, clamps and commits;
Escape closes it and returns focus to the field; clicking away commits whatever the field itself held.

Once the tape holds a complete expression, a grey `={...}` adornment at the right edge of the popover input
previews the **plain arithmetic** result — unrounded and unclamped (`7/2` shows `={3.5}`), so it can differ
from the value Enter actually commits.

The popover holds **at most one pending operation** — pressing another operator folds the current one and
carries the result over, so `12` `+20` `+5` shows `32+5` and commits `37`. There is no operator precedence and
no brackets: the tape is evaluated strictly left to right, so `12+2*3` yields `42`. A non-finite result
(division by zero) marks the popover input as errored and refuses to commit.

`Popper` renders with `disablePortal` on purpose: the field is used inside dialogs and drawers, whose focus
trap would pull focus out of a body-portaled popover and make it impossible to type into.

Operators arrive via `onKeyDown`, so in practice the calculator is a desktop affordance — the mobile numeric
keypad offers no `+`/`*` keys.

Not a fit where the field must accept fractions or negatives, or where an empty value carries its own meaning
(`null` for "не указано", zero for "skip this row") — the component always commits a clamped integer.
