# Ссылки, аватары, ошибки и подтверждение действий

[Фронтенд](README.md)

## `HoverActionLink`

The base of every "click the text to act on it" label: pointer cursor, `fit-content` width, and an `icon` that
stays hidden until hover. On a device without hover (`@media (hover: none)`) the icon is always shown, since
nothing else there tells the text is clickable. The whole block is the click target, not just the icon. It is a `role="button"` in the tab order: Enter and Space fire `onClick` too, and
keyboard focus reveals the icon the way hover does. Click and those keys `stopPropagation()` before calling
`onClick`, which keeps it safe inside clickable table rows and accordion summaries. `ariaLabel` is only for a
wrapper whose text does not name the action — `CopyableText` passes «Скопировать …», `CatalogItemLink` leaves the
item name as the accessible name. A new action of this kind (open, copy, …) wraps it with a fixed
icon rather than growing flags on the base; `CatalogItemLink` and `CopyableText` are the two wrappers.

## `CopyableText`

A `HoverActionLink` with `ContentCopyIcon` that copies `value` through `copyToClipboard` and reports the result in
a snackbar (`successMessage`, «Скопировано» by default). `children` replaces the shown text when it must differ
from the copied string — a highlighted posting number is rendered by `formatPostingNumber`, yet the raw number is
what lands in the clipboard. `textStyle` goes onto the text span, which wraps anywhere so a long article does not
push the layout.

## `WarehouseChip`, `UserChip`

`<WarehouseChip warehouseId={…} name={…} />` and `<UserChip userId={…} name={…} />` (both in
`components/shared/`) — outlined `size="small"` chips used as the `value` of an `InfoRow` wherever a detail view
names a warehouse («Склад») or a person («Создал», «Кем подключён»).

Each checks the viewer's rights itself: `WarehouseChip` needs `warehouses.view` or `warehouses.view_assigned`
and links to `/storage/warehouses/{id}`, `UserChip` needs `users.view` and links to
`/settings/employees/{id}`. Without the permission — or without an id — the same chip renders unlinked, so the
row keeps its shape either way. `onClick` stops propagation so a chip inside a clickable row doesn't trigger it.
Both forward the remaining `Chip` props.

## `UserAvatar`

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

## `ViewableUserAvatar`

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
[frontend.md § Inline error branches](conventions.md#inline-error-branches).

## `QueryErrorHandler`

Subscribes to the TanStack Query cache and surfaces **unhandled** query/mutation errors as modal alerts. It
skips a query when `meta.suppressGlobalError` is `true` (all errors) or `meta.suppressGlobalNotFound` is `true`
(404s only) — that is the opt-out a page uses when it renders its own inline error state, so the user never
sees the modal and the placeholder at once.

Also listens for the `auth:refreshTokenInvalid` window event and shows a session-expired warning.

## `ConfirmDialog`

Generic confirmation dialog with a spinner on the confirm button; blocks backdrop-click dismissal while
`isPending`. Used for every destructive confirm flow — do not hand-roll another one. `confirmDisabled` greys out
the confirm button for a dialog that also renders why the action cannot run.
