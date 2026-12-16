# Загрузка страниц и блоков

[Фронтенд](README.md)

## `RouteFallback`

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

## `LoadingOverlay`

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
