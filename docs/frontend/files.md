# Файлы и просмотр изображений

[Фронтенд](README.md)

## Files

## The files subsystem (`components/files/`)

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

### Прогресс загрузки

В `SingleFileControl` и `FileListControl` полоса появляется внутри кнопки или зоны загрузки через секунду
после начала отправки текущего файла. При замене изображения полоса отображается на карточке. Процент
показывает долю отправленных данных. Если размер передачи неизвестен, полоса отображается без процента.
После отправки всех данных рядом со 100% появляется подпись «Обработка…» до ответа сервера.

## `FileImage`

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

## `FileViewerModal`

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
instead of leaving the page (see [`useBackClosable`](../frontend-state.md#usebackclosableopen-onclose)) — the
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
