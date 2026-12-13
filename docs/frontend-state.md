# Frontend State

How state gets into and out of components: URL search params, form ↔ API error wiring, and the MobX bridge.
Architecture overview: [frontend.md](frontend.md).

## URL State Hooks

Page state — search text, filters, pagination, open drawers, active tab — lives in the URL, so every screen is
bookmarkable, shareable and back-button friendly. Transient UI state (spinners, hover, a dialog that must not
survive a reload) stays in `useState`.

### `SearchParamsProvider`

Wraps every authenticated page (mounted in `MainLayout`). Batches all `setParam` calls made in the same
synchronous tick into a **single** `setSearchParams` navigation via `queueMicrotask`. Without this, two hooks
updating in one render would each read the pre-update URL and the second would overwrite the first.

Pushed updates are also kept in an *unconfirmed* map and re-applied on every following navigation until the
router's params actually contain them. React Router commits navigations inside a transition, so a batch fired
before the previous one committed would otherwise build on a `prev` that still misses the earlier update.

The map is cleared once the URL matches the search string the last push was building — captured inside the
updater, where the result is exactly known. From that point the URL wins again, so an external back/forward
navigation can never be overwritten by a stale re-application.

### `useDebounce<T>(value, delay?)`

Generic debounce hook. Returns the debounced copy of `value`; updates only after `delay` ms of inactivity
(default 300 ms).

### `useRetainedValue<T>(value)`

Returns `[shownValue, release]`. While `value` is non-nullish the hook mirrors it; once it turns `null` the
last non-nullish value is kept until `release()` is called.

Use it for anything whose content is derived from the same id that also drives its `open` flag. Clearing the
id closes the overlay and empties its body in the same commit, so the exit animation plays over a blank
panel. Render the body from `shownValue` and wire `release` to the transition's `onExited`:

```tsx
const [shownItemId, releaseShownItem] = useRetainedValue(itemId);

<Drawer open={!!itemId} slotProps={{transition: {onExited: releaseShownItem}}}>
  {shownItemId && <ViewMode itemId={shownItemId} />}
</Drawer>;
```

The query behind the body stays enabled for `shownValue` too, so the cached data is still there while the
panel slides out. Anything that must react to the close immediately — releasing an edit lock, dismissing a
nested dialog — keeps reading the raw `value` instead. Local state that resets per item is keyed off
`shownValue`, which makes the reset happen on `release` rather than mid-animation.

That split leaves the retained body outliving whatever the raw `value` guarded, so the panel is muted with
`pointerEvents: "none"` while it slides out: an edit form still on screen after its lock was released must
not accept input, let alone a save.

### `useSettledValue<T>(value, fetching)`

Returns `value` while `fetching` is false and the last such value while a request is in flight; `undefined` until
the first request settles. Outside a request the raw `value` wins even when it is empty, so a disabled or failed
query shows no numbers rather than the previous ones. Use it for numbers that sit under a [`SkeletonFade`](./frontend-components.md#skeletonfade)
during a refetch — status-tab badges, option counts, `TableInfoBar` stats. A query key change serves the cached
entry of the new key at once, with `isFetching` still true; reading `data` directly would swap those stale numbers
in while the skeleton is fading over them. The table rows keep reading `data`.

```tsx
const settled = useSettledValue(data, isFetching);

<StatusTabs counts={settled?.meta.statusCounts} loading={isFetching} />;
```

A page whose refetches are silent (`useSilentRefresh`) passes the flag that drives its skeleton as `fetching` —
`isLoading || showLoadingOverlay` — rather than `isFetching`, so a silent refetch or a single order patched into
the cache reaches the numbers at once, without a skeleton.

### `useBackClosable(open, onClose)`

Makes a fullscreen overlay dismissable with Back. While `open`, the hook holds one history entry of its own
(`history.pushState` with the router's own state carried over plus an `__overlay` marker), so a Back press —
including the hardware button in the Capacitor build — pops that entry and the `popstate` listener calls
`onClose` instead of the user leaving the page. Closing the overlay any other way drops the entry again in
the effect cleanup.

The third argument is an options object. `{blockBack: true}` inverts the hook's job: the entry is still held,
but a Back landing below it is pushed straight back instead of closing the overlay, so Back becomes a no-op
while the overlay lives and only the overlay's own controls can close it. It is for a dialog holding work that
a stray Back would destroy — `BatchAssemblyDialog`, whose group composition exists nowhere but in its own
state — and it pairs with narrowing `onClose` on the MUI `Dialog` so the backdrop click is ignored (that
dialog lets `Esc` through, behind a confirm).

The marker is an **array of the `useId`s of every overlay open under that entry**, outermost first, not a
plain flag, which is what keeps stacked overlays independent. Each push appends its own id to the chain the
current entry carries. `popstate` is a window event and reaches every open overlay's listener, so each one
asks whether the marker now current still names it: an overlay whose id is gone from the chain closes, one
still named by it ignores the event — including when the entry that popped belonged to an overlay stacked on
top of it. A single id per entry would not carry that: the entry underneath a nested overlay names only the
outer overlay, so every parent would read a child's pop as its own and the whole stack would collapse at
once. The cleanup uses the same membership test before giving up its entry — without it an overlay would drop
a neighbour's entry and a single Back press would walk back several steps.

Entries are given up through a **shared unwinder** rather than a `history.back()` per cleanup. A closing
overlay only adds its id to a module-level `closing` set and schedules the unwinder on a timer; the unwinder
then walks off entries from the top while the topmost one belongs to a closed overlay, continuing from the
`popstate` each `back()` lands. Two reasons for the indirection. Overlays that close in the same commit — a
picker confirming into the modal that opened it — are all marked before the first `back()` goes out, so the
walk removes both entries instead of leaving the lower one stranded on the stack. And a history traversal is
queued: the browser resolves its delta against the entry current when `back()` was *called*, not when the
queued task runs, so a cleanup followed by a synchronous re-push would walk one entry too far and land below
the overlay, where the chain no longer names it and the listener closes the overlay it just opened. The next
effect run therefore takes its id back out of `closing` and reuses the entry instead of pushing a new one.
That is exactly the setup → cleanup → setup StrictMode runs in dev, and it only shows on an overlay mounted
already open (`FileViewerModal`); one mounted with `open === false` never reaches the push on that first pass.

An unrelated overlay opening inside that same deferred window pushes over the entry still waiting to be
walked off, and the walk stops as soon as the top entry is one it does not own. The stranded entry surfaces
again once the overlays above it are gone, so a module-level `popstate` listener reschedules the walk on every
landing while `closing` is not empty — without it the entry would sit in the stack and eat one Back press.

`idx` is copied unchanged, so the held entry is invisible to react-router's own index tracking. That is safe
while nothing in the app uses `useBlocker` / `usePrompt`, which are the only consumers of that delta.

Used by `MainNavDrawer`, `GlobalSearchModal` and `FileViewerModal` — overlays whose open state is local. A
drawer driven by [`useDrawerSearchParamsState`](#usedrawersearchparamsstatename) answers to Back through the
navigation itself and must not use this hook as well.

`dropOverlayHistoryEntries()`, exported from the same module, is called in `main.tsx` before `mountApp()`. A reload with an overlay open restores the held entry while the overlay itself
is gone, and that orphan entry then eats one Back press before the user actually leaves the page — two
presses to go back, one per overlay that was open. The function walks off them: while the current entry
carries the marker it strips it via `history.replaceState` — so a Forward press cannot land on an entry still
claiming to be held — and calls `history.back()`, continuing from the `popstate` that lands, which unwinds a
stack of several overlays as well. The URL of the held entry is the page's own, so the walk is a
same-document traversal: no reload, and the router sees the location it already had. `idx` is left intact,
the same way the push carries it over.

**Links inside such an overlay must navigate with `replace`** (`<Link replace>` / `navigate(to, {replace: true})`).
The held entry carries the current URL, so replacing it puts the destination exactly where the overlay stood
and Back from there returns to the page the user came from; a plain push would leave a duplicate entry that
swallows one Back press.

That navigation also has to be **synchronous**, which is what the declarative router in `main.tsx` gives.
Under a data router with async loaders `onClose` would run before the entry is actually replaced, and the
cleanup would call `history.back()` over a navigation still in flight.

### `useSyncedWithQueryState(key, fromQuery, toQuery)`

Binds a typed state value to a single URL query param. Returns `[value, setValue]`; `setValue` writes through
`SearchParamsProvider`.

```typescript
const [search, setSearch] = useSyncedWithQueryState(
  "search",
  (q) => (typeof q === "string" ? q : ""),
  (v) => v || null,
);
```

`toQuery` returning `null` **removes** the param. Use that for the default value so the canonical URL stays
clean — but be careful when the default is not the "empty" value: `useCatalogTypesFilter` stores an empty
selection as the literal `none`, because dropping the param would read back as "all types".

#### Tabbed detail pages

Tabs inside a detail page are **not** separate routes — they are a `<Tabs>` plus one `useSyncedWithQueryState`
entry, so the page loads its entity once and every tab's own filter/sort/page params share the same URL. Reuse
this rather than adding `:id/<tab>` subroutes.

```typescript
const TAB_KEYS = ["overview", "warehouses", "cards", "runs"] as const;
type TabKey = (typeof TAB_KEYS)[number];

const [tab, setTab] = useSyncedWithQueryState<TabKey>(
  "tab",
  (q) => (TAB_KEYS.includes(q as TabKey) ? (q as TabKey) : "overview"),
  (v) => (v === "overview" ? null : v),
);
```

Render tabs conditionally (`{tab === "cards" && <CardsTab />}`) so inactive tabs hold no queries, and validate
the value against what is actually available — a deep link can name a tab the current entity does not have.

Because the tabs share one URL they also share param names, so switching tabs must clear every tab-scoped param
(`search`, `page`, `pageSize`, `sortBy`, `sortOrder`, `archived`, and page-specific ones) — otherwise `page=2`
from one tab lands the next on an empty page. `setParam` from `useSearchParamsContext` batches all same-tick
calls into one `replace` navigation, so clearing the list and setting `tab` costs a single history entry:

```typescript
const changeTab = (next: TabKey) => {
  for (const key of TAB_SCOPED_PARAMS) setParam(key, null);
  setTab(next);
};
```

### `useSyncedWithQueryAndStorageState(key, storageKey, fromQuery, toQuery)`

Same contract as `useSyncedWithQueryState`, plus a `localStorage` fallback for a view preference that should
survive a reload but still be overridable by a link. The param stays the source of truth: `setValue` writes the
URL and `localStorage[storageKey]` together, and on mount — only when the URL carries no `key` — the stored
string is parsed through `fromQuery` and pushed into the param. A shared link therefore always wins, and the
restore is skipped when it would change nothing.

```typescript
const [grouping, setGrouping] = useSyncedWithQueryAndStorageState<AssemblyGrouping>(
  "group",
  ASSEMBLY_GROUPING_STORAGE_KEY,
  parseAssemblyGrouping,
  (v) => v,
);
```

`toQuery` returns a plain `string` here, never `null`: the stored value has to round-trip, and «no param» must
stay distinguishable from «the default was chosen on purpose». So the default value is written to the URL too,
and `fromQuery` is what maps a missing param back onto it.

### `useDebouncedLocalState(committed, commit, delay?)`

Local state for a lag-free input over a value that lives elsewhere. Returns
`[localValue, setLocalValue, commitNow]`:

- `localValue` / `setLocalValue` — bind to the input; `commit` is called with `localValue` after `delay` ms of
  inactivity (default 300 ms)
- `commitNow(v)` — sets the local value and commits it at once, skipping the debounce. Use it for discrete
  actions made together with other state changes (picking an option, a clear button), so both land in one
  navigation and the data reloads once
- `localValue` is synced back from `committed` when that changes externally (browser back/forward, deep link, a
  reset from the caller)
- `commit` does not have to be stable; the latest one is always called

A value equal to `committed`, or to the last value already sent, is never committed, so an external sync or a
repeated debounce settle does not call `commit` again.

The hook remembers the last value it committed and ignores that echo when it comes back through `committed`,
then forgets it, so a later external change back to the same value is still synced. When the committed value
lives in the URL, the navigation commits in a transition, so the echo can arrive after the user has typed
further characters — syncing it back would rewind the input and swallow them.

`T` is constrained to primitives (`string | number | boolean | null | undefined`) — a `committed` value that is
a fresh object every render would make the external-change check fire on every render and loop.

Keep this hook inside the input component rather than in the page. The state it holds changes on every
keystroke, and whichever component owns it re-renders with it: owned by a list page, every keystroke re-renders
the whole table. The page passes only the committed value and its setter — see `SearchWithItemsInput`. That
value is already debounced, so a list page passes it to `usePaginatedParams` as an immediate param.

### `useDebouncedSyncedWithQueryState(key, fromQuery, toQuery, delay?)`

`useDebouncedLocalState` over `useSyncedWithQueryState`. Returns `[localValue, setLocalValue, urlValue]`.

- `localValue` / `setLocalValue` — bind to the input element (updates instantly, no re-navigation per keystroke)
- `urlValue` — the debounced URL-synced value; pass this to API query params
- Object-valued params belong in plain `useSyncedWithQueryState`, which has no sync-back effect

The component that calls it re-renders on every keystroke, so on a page with a heavy list it belongs in a small
input component, not in the page itself.

```typescript
const [inputValue, setInputValue, searchString] = useDebouncedSyncedWithQueryState(
  "search",
  (q) => (typeof q === "string" ? q : ""),
  (v) => v || null,
);
```

### `useParamsState(debouncedParams, debouncedDeps, immediateParams, delay?)`

Merges debounced and immediate params into one object. Debounced params settle after `delay` ms (default
300 ms); immediate params are always current. Use the merged result as query options.

### `usePaginatedParams(debouncedParams, debouncedDeps, immediateParams?, immediateDeps?, options?)`

Pagination wrapper managing `page` and `pageSize` from the URL. Resets `page` to 1 **atomically** when debounced
params settle or immediate params change — otherwise the new filters and the old page number would fire one
wasted request together. Syncs `page` back from the URL on browser back/forward.

The selected page size is saved in `localStorage` under `table-page-size:<pathname>:<pageSizeParam>` via
`useSyncedWithQueryAndStorageState`. An explicit URL value takes priority; without it, the saved preference
is restored. Page-size changes keep the query param even when the default is selected. The payouts postings
dialog keeps its independent page-size preference under `table-page-size:payouts-postings` without URL state.

```typescript
const {fetchParams, page, setPage, pageSize, setPageSize} = usePaginatedParams(
  {},
  [],
  {searchString},  // immediate params — bypass the internal debounce, also reset page
  [searchString],
);
```

`page` is **1-based** throughout the app, including `DataTableContainer`, which converts to MUI's 0-based
value internally.

### `useSelectedItems(getId, freshItems?)`

Row selection for tables where the selection must outlive the visible page. Stores the **full item objects**,
not ids, so bulk actions still have every field of a row that has since been paged or filtered away.

Returns `{selectedItems, selectedIds, isSelected, allPageSelected, somePageSelected, toggle, toggleAll,
removeIds, clear}` — `selectedIds` is a `Set` of the selected ids and `isSelected(id)` the per-row check built
on it, `allPageSelected` / `somePageSelected` drive the header checkbox and its indeterminate state,
`toggleAll()` selects the current page or clears it when it is already fully selected (leaving off-page
selections untouched), `removeIds` drops the items a bulk action just consumed, and `clear` empties the
selection. `updateSelected(item)` refreshes an existing selection entry after a mutation, even when the item
disappears from the current page; it keeps the selection and range anchor.

`toggle(item, extendRange?)` flips one row and remembers it as the range anchor. With `extendRange` (Shift+click,
as reported by [`SelectionTableCell`](./frontend-components.md#selectiontablecell)) every row of the current page
between the anchor and `item`, both inclusive, takes the state `item` switches to — ticking selects the whole
range, unticking clears it. When there is no anchor or it is not on the current page, the call is a plain single
toggle. `toggleAll`, `removeIds` and `clear` drop the anchor, so the Shift+click after a bulk change starts a
new range.

The second argument is the currently fetched page — it is also what the page-scoped members above operate on.
Whenever it arrives with a new identity the hook writes the matching rows back into the stored selection, so a
row ticked before a refetch carries its current values rather than the snapshot taken back then, and keeps them
after paging away. That write happens **during render** rather than in an effect: React re-runs the render with
the new state before committing, so there is no extra paint and no effect-loop to guard against. Rows the
current page does not contain are left alone.

Call the hook below the query it reads from, and pass the fetched array itself (`data?.items`) — the refresh
keys off its identity, so a fresh literal every render would defeat it.

```tsx
const getOrderId = (order: OrderSummaryDto) => order.id;

const {data} = useQuery(...);
const {selectedItems, isSelected, toggle, toggleAll, clear} = useSelectedItems(getOrderId, data?.items);
```

### `useDrawerSearchParamsState(name)`

Manages the open/close state of a detail drawer (or dialog) by storing the selected entity id in a URL query
param. Returns `[selectedItemId, openDrawer, closeDrawer]`.

- `selectedItemId` — `string | null`; the current value of `?{name}=`, or `null` when closed. Pass directly to
  `open={!!selectedItemId}` and to the entity fetch.
- `openDrawer(id)` — navigates **forward** (no `replace`), so pressing browser back closes the drawer. It also
  records the history index the drawer opened at.
- `closeDrawer()` — walks the history back to that recorded index, so closing via button/×/escape leaves the
  user where they were before opening the drawer, however many entries were pushed while it was open. It falls
  back to dropping the param with `replace: true` whenever that walk is not well defined: no index was recorded
  (the drawer was restored from a bookmarked URL rather than opened in this session), or the recorded index is
  no longer behind the current one and has therefore gone stale. Guards against no-ops when the param is
  already absent.

The index comes from `idx` in `history.state`, which react-router maintains — **not** from `history.length`.
`history.length` counts forward entries too, never shrinks on back, and grows with anything an overlay pushes
on top (see [`useBackClosable`](#usebackclosableopen-onclose)), so a delta measured from it walks back too far.

Use it for any drawer whose open state should survive a refresh; do not use it for transient UI state.

```tsx
const [selectedId, openDrawer, closeDrawer] = useDrawerSearchParamsState("item");

<TableRow onClick={() => openDrawer(item.id)} />
<MyDrawer open={!!selectedId} onClose={closeDrawer} item={…} />
```

Param names in use: `?item=` (`CatalogPage`, page-local), `?storagePlace=` (`WarehouseViewPage`),
`?catalogItem=` / `?unitCatalogItem=` (`ItemsBasePage` and every page showing catalog item links),
`?toplist=` (the full top-items list on `ChannelsSummaryPage`), `?abctimeline=` (the classes by month on `AbcPage`),
`?payoutPostings=` (the postings of a debt bucket on `PayoutsPage`).
`"catalogItem"` is the shared, cold-load-safe name and must never be reused for a nested drawer.

### `useDrawerLocalState()`

Same `[selectedItemId, openDrawer, closeDrawer]` triple, but the id lives in `useState` instead of the URL.

```tsx
const [selectedId, openDrawer, closeDrawer] = useDrawerLocalState();
```

Use it for a drawer nested inside a parent whose own open state is _not_ in the URL — `FulfillmentsDrawer` and
its nested `CatalogItemDrawer` are the reference case. A search param there would survive a cold load and
reopen the nested drawer over a closed parent, so the state must not outlive the parent's own lifetime. The
trade-off is deliberate: no deep link, and «назад» does not close the drawer — pair it with
[`useBackClosable`](#usebackclosableopen-onclose) when the drawer should answer to the Back button.

## Overlays

Every new drawer, modal or fullscreen overlay wires the same two things. They are not optional polish — each
one covers a defect that is invisible on the developer's machine and obvious on a phone.

**Back closes the overlay** — always, including the hardware button in the Capacitor build. There are two ways
to get there and they are mutually exclusive:

- [`useDrawerSearchParamsState`](#usedrawersearchparamsstatename) — the default. The id lives in a search param
  and `openDrawer` navigates forward, so Back already closes the overlay and the URL is deep-linkable. Adding
  `useBackClosable` on top of it would hold a second entry for the same overlay and Back would need two presses.
- [`useBackClosable`](#usebackclosableopen-onclose) — for an overlay whose open state is not in the URL, paired
  with [`useDrawerLocalState`](#usedrawerlocalstate) or a plain `useState`. Pass it the same flag that drives
  `open`, down to confirmations and the small form dialogs. An overlay that refuses to close while a mutation
  runs carries that guard into the hook too (`open && !mutation.isPending`) — Back is one more way out, and it
  has to be shut with the rest of them. The one exception is an overlay that must not be dismissed by accident
  at all: it passes `{blockBack: true}` and drops the `Dialog`'s `onClose`, leaving its own Cancel button as
  the single way out.

Which one applies follows from the parent, and nesting is directional: a URL-driven overlay can host a
`useBackClosable` one above it, never the other way round. `useBackClosable` holds a history entry of its own
while open, so a nested search-param drawer would push its entries above that one, and `closeDrawer`'s walk
back to the recorded index crosses it — router entries carry no overlay chain at all, so the outer overlay
lands on an entry that no longer names it and closes
underneath the inner one. An overlay opened from inside a `useBackClosable` overlay therefore keeps its state
local.

**The body survives the exit animation.** Feed the id through
[`useRetainedValue`](#useretainedvaluetvalue), render the content from `shownValue`, and release it from the
transition's `onExited`:

```tsx
const [shownId, releaseShown] = useRetainedValue(selectedId);

<Drawer
  open={!!selectedId}
  slotProps={{
    transition: {onExited: releaseShown},
    paper: {sx: {pointerEvents: selectedId ? undefined : "none"}},
  }}
>
  {shownId && <Body id={shownId} />}
</Drawer>;
```

An overlay that relied on that unmount to clear a form keeps the same behaviour by splitting in two: the
component itself is a bare shell holding the `<Dialog>`/`<Drawer>` and the retained value, and everything
stateful lives in a `…Content` child rendered only while the value is held. The child then mounts on open and
unmounts on `onExited` — a fresh form every time, one animation later than before.

When a MUI `Drawer` mounts already open, set `slotProps.transition.appear` to `true` for the
entrance animation.

The `pointerEvents: "none"` belongs to the same pattern and is mandatory whenever the overlay is interactive.
The retained body outlives whatever the raw id guarded — an edit lock, a permission check, a mutation's
`enabled` flag — so for the length of the exit animation the user is looking at a live form whose guards are
already gone. Muting the panel makes the closing overlay purely decorative.

## Form Hooks

### `useRhfApiErrors<T extends FieldValues>(form)`

Bridges API error responses to a react-hook-form instance. Returns `{setApiError}` — call it from a mutation's
`onError`.

| Error shape | What happens |
|---|---|
| `AppProblemDetails` with field errors | Each field key (except `"root"`) → `form.setError(field, {type: "server", message})` |
| `AppProblemDetails` with root errors | `"root"` errors → `form.setError("root", …)` |
| `AppProblemDetails` with no matching errors | Falls back to `error.title ?? "Неизвестная ошибка"` on `"root"` |
| Any other error shape | Shows a modal alert via `useModal().showAlert` |

Field error messages are resolved through `resolveErrorMessage`, which prefers the detailed
`errorCodeArgMessages` template when `args` fills **every** `{placeholder}` (e.g. `insufficientInventory` gets
the item name, quantities and the cell path), otherwise falls back to `errorCodeMessages` and interpolates
whatever `args` are present.

```tsx
const form = useForm<LoginFormValues>();
const {setApiError} = useRhfApiErrors(form);

const mutation = useMutation({
  ...postApiAuthLoginMutationOptions(),
  onSuccess: handleSuccess,
  onError: setApiError,
});
```

Field-level errors surface automatically through `FormTextField`. **Root errors must be rendered manually:**

```tsx
{form.formState.errors.root && (
  <Alert severity="error">{form.formState.errors.root.message}</Alert>
)}
```

## `ObservableForm<TFieldValues>`

A class (`components/ObservableForm.ts`) creating a bidirectional bridge between a **react-hook-form** instance
and **MobX**. It holds `_data` — a MobX observable snapshot of the form values — and keeps it in sync with the
RHF form in both directions via a `watch` subscription (RHF → MobX) and a MobX `reaction` (MobX → RHF). A
`_syncing` flag prevents feedback loops.

**When to use:** when a page uses a MobX store alongside an RHF form and you need other store computeds or
reactions to react to form field changes, or you need to push external data (e.g. an API response) back into the
form from the store.

```ts
// In the store
class MyStore {
  form = new ObservableForm<MyFormValues>();

  loadData = async () => {
    const data = await fetchSomething();
    this.form.data = data; // pushes into RHF via setValue / reset
  };
}

// In the component
const rhf = useForm<MyFormValues>();
useEffect(() => store.form.init(rhf), []);

// In an observer component or MobX reaction — reactive read:
const value = store.form.data?.someField;
```

**Key behaviour:**
- `init(deps)` — connects to RHF; must be called once inside `useEffect`. Returns a cleanup function — return it
  from the effect so subscriptions are torn down on unmount.
- `data` getter — MobX-observable; reading it inside an `observer` / `computed` / `reaction` makes that context
  re-run on any field change.
- `data` setter — replaces all form values; changed fields are applied via `setValue`, a full-object replacement
  falls back to `reset` (preserving dirty/touched/error state). Throws if called before `init`.

**MobX → RHF detail:** uses `recursive-diff` to compute the minimal set of changed paths and calls `setValue`
only for those. When the diff touches the root (the entire object was replaced), it falls back to `reset` with
`keepDirtyValues`, `keepErrors`, `keepDirty`, `keepIsSubmitted`, `keepTouched`, `keepIsValid` and
`keepSubmitCount` all `true`, to preserve as much form state as possible.
