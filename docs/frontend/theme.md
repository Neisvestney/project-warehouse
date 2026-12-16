# Провайдеры, оформление и цвета

[Фронтенд](README.md)

## Providers (in `App.tsx`)

```
ServiceWorkerContext.Provider
  └── ThemeProvider (MUI)
        └── SnackbarProvider (notistack)
              └── ModalProvider
                    ├── QueryErrorHandler    (self-closing — global query error handler)
                    ├── TelemetryRouteLogger (self-closing — logs router transitions)
                    ├── CssBaseline          (self-closing — global CSS reset)
                    ├── ThemeColorMeta       (self-closing — syncs the theme-color meta tags)
                    ├── UpdatePrompt
                    └── AuthProvider
                          └── Suspense
                                └── ProtectedRoutes
                                      └── Routes (lazy pages)
                                            └── MainLayout
                                                  └── RealtimeProvider
                                                        ├── ServiceWorkerUpdateWatcher
                                                        └── SearchParamsProvider
                                                              └── Suspense
                                                                    ├── MainAppBarLayout
                                                                    │     └── GlobalSearchProvider (renders GlobalSearchModal)
                                                                    │           └── app bar + SidebarLayout + Container + Suspense
                                                                    ├── /scanner
                                                                    └── /print
```

`RealtimeProvider` sits in `MainLayout` rather than next to `AuthProvider`: the stream is only useful for an
authenticated user, and `MainLayout` covers every authenticated route including `/scanner` and `/print`.

`AuthProvider` fetches `/me` with `suppressGlobalError` and clears the entire query cache on logout.

Server-wide feature switches are exposed as `AuthContext.features` and cached per origin in
`localStorage` under `auth:features`. The cache survives logout and supplies the flags before the next
successful `/me` response, which replaces the complete cached set. A missing cache leaves feature-gated
UI disabled until the server responds. Protected routes also require authentication and their configured
permissions.

## Theme and color mode

`src/theme.ts` builds the theme with MUI's `colorSchemes` (`light` and `dark`), so both palettes live in
one theme object and MUI swaps them at runtime. Never add a top-level `palette` key: it takes precedence
over `colorSchemes` and pins the app to one mode.

`ThemeProvider` is mounted with `defaultMode="system" noSsr`, so a first-time visitor follows the OS
`prefers-color-scheme` and only departs from it once they choose a scheme themselves. `noSsr` skips the
second render pass, so `mode` is defined on the first render of a client-only app. MUI persists the choice
in `localStorage` under `mui-mode` and syncs it across tabs.

The switch lives in the user menu in `MainAppBar` — a `MenuItem` flipping between `"light"` and `"dark"`.
A component that needs to know which scheme is *currently rendered* reads `scheme` from
`useResolvedColorScheme()` (`hooks/useResolvedColorScheme.ts`), which wraps `useColorScheme()` and
re-exports its result with that field added. `mode` stays `"system"` until the user picks a scheme, so
testing `mode === "dark"` alone mislabels the toggle for anyone on a dark OS who has never touched it —
`scheme` falls back to `systemMode` in that case. Read `mode` itself only to tell an explicit choice from
following the OS, as `ThemeColorMeta` does. Either way the source is this hook, never `theme.palette.mode`.

## Pre-mount paint

The theme only reaches the DOM once React mounts, so the document would otherwise show the browser's
default white ground for the first frames of every load. A blocking inline script in `index.html` closes
that gap: it reads `mui-mode` from `localStorage` (falling back to `matchMedia("(prefers-color-scheme: dark)")`
when the mode is `system`), resolves it through `mui-color-scheme-{light,dark}` and stamps
`data-mui-color-scheme` on `<html>` — the same attribute MUI writes itself, so mounting adds no second
repaint. On `/print` and `/print/*` it stamps `light` regardless of the mode and collapses the
`theme-color` metas onto the light color, matching what `useForcedLightScheme` and `ThemeColorMeta` hold once
the page mounts. An inline `<style>` in the same head paints `<html>` from that attribute and sets
`color-scheme` so the browser's own scrollbars and native controls start out in the right scheme. Both the script and
the style are duplicated state: the color there must track `palette.background.default`, and the whole
block runs before any bundle, so it stays dependency-free ES5-shaped JS wrapped in `try`/`catch`.

## Browser theme color

`index.html` carries two `<meta name="theme-color">` tags, one per `prefers-color-scheme`, holding
`APP_BAR_LIGHT_BG` and `APP_BAR_DARK_BG` from `theme.ts`. They override `manifest.theme_color`, which the
manifest keeps only as a fallback, and they colour the mobile status bar and the installed-PWA title bar
to match the app bar rather than a single fixed blue.

Media-scoped tags answer the OS, not the user, so an explicit choice has to override them: the pre-mount
script collapses both tags onto the picked colour when `mui-mode` is not `system`, and `ThemeColorMeta`
(mounted next to `CssBaseline` inside `ThemeProvider`) keeps doing that from `useResolvedColorScheme()`
for the rest of the session, so flipping the switch updates the status bar without a reload. Going back
to `system` restores one colour per tag and lets the media queries decide again. On print paths
(`isPrintPath` from `@/utils/printUtils`, the same check as the pre-mount script) both tags hold the light
colour whatever the mode, since those pages are forced light.

`manifest.background_color` cannot follow the scheme — it paints the Android splash screen before any
page code runs, and the manifest has no media queries.

## Dark scheme

The dark scheme overrides the MUI defaults rather than inheriting them:

- `text.primary` is held just below full white — full-strength white on a near-black surface reads as
  glare and haloes at the glyph edges.
- `background.default` / `paper` are a slightly cool near-black, `paper` a step above `default`.
- `MuiPaper` drops the elevation overlay in the dark scheme (`backgroundImage: none`). MUI tints every
  Paper by its elevation, which compounds on nested Paper — a menu or dialog inside a card ends up
  visibly lighter than the surface it sits on. Without it a Paper is exactly its palette color and
  depth reads from the shadow instead.
- `error.main` is softened; MUI's default is the only fully saturated hue on a dark page and outshouts
  the content it belongs to.
- `MuiTableCell` takes its bottom border from `divider` in the dark scheme. MUI derives that border from
  a formula — `darken(alpha(divider, 1), 0.68)` — which lands far heavier against a dark surface than its
  light counterpart does against white, and heavier than every other line in the app.
- A raised sub-surface inside a `Paper` — an `AccordionSummary` header, a sticky table head — takes
  `action.hover` (and `action.selected` on hover), never a hard-coded `grey.50`/`grey.100`. The `grey` ramp
  is one fixed scale shared by both schemes, so a light grey stays light on a near-black card and the header
  turns into a white bar.
- `MuiListItemIcon` is retinted to `text.secondary` in the dark scheme. MUI gives list icons
  `action.active`, which is a little over half-opacity black in light but pure white in dark — so icons
  come out *brighter* than the labels beside them and the hierarchy inverts between schemes.

The app bar is dark in the dark scheme: `MuiAppBar.styleOverrides` wraps its rules in
`theme.applyStyles("dark", …)`, drops the elevation overlay and shadow, and separates the bar from the
page with a `divider` bottom border. The brand mark carries the accent instead — the `WarehouseIcon` and
the "Warehouse" wordmark in `MainAppBar` take `primary.main` through the same `applyStyles("dark", …)`
helper, since in the light scheme the bar is already `primary` and the mark stays white.

## Chip colors

Built-in and catalog chips are labels, not actions, so in the dark scheme their filled variant is a muted tint — a dark colored
ground with a light colored label — instead of a saturated block with dark text. Two tint tables in
`theme.ts` carry that, and they are deliberately separate:

- `DARK_CHIP_TINTS` — one entry per hue (`bg`, `fg`, `hover`) for MUI's **built-in** colors.
- `ITEM_CHIP_TINTS` — one entry per **catalog item type**.

**Built-in colors** (`default`, `primary`, `secondary`, `error`, `info`, `success`, `warning`) are
retinted through `MuiChip.styleOverrides`, which targets `&.MuiChip-filled.MuiChip-color*` inside
`theme.applyStyles("dark", …)`. This covers order kinds, statuses and assembly task states, so a screen
never mixes muted and saturated chips.

**Catalog item types** get their own palette colors — `itemStandard`, `itemUnit`, `itemProductGroup`,
`itemVariation`, `itemBundle` — declared per scheme and augmented in `src/extend-theme.d.ts` (both
`Palette`/`PaletteOptions` and `ChipPropsColorOverrides`), the same pattern as `ozon`, `wb` and `ym`.
`CATALOG_ITEM_TYPE_CONFIG` in `features/catalog/catalogItemTypes.ts` maps each `CatalogItemType` to one
of them, and `CatalogItemTypeChip` passes it straight to `Chip`.

Marketplace chips use brand palettes. In the dark scheme `ozon`, `wb` and `ym` have bright grounds and dark
labels; Yandex Market keeps its yellow hue. The shared `MarketplaceAccountChip` controls sizing and navigation.

Item types hold hues of their own rather than reusing the built-in ones. `ORDER_STATUS_COLORS`,
`ORDER_TYPE_COLORS` and `TASK_STATUS_COLORS` between them already claim all six built-ins, and an order
list puts an order kind, a status and an item type in the same row — sharing a hue there makes the three
read as one thing. The `ozon` and `wb` brand colors are spoken for too, so the item set stays clear of
those hues as well.

Two of the entries encode a relationship rather than an identity: `itemStandard` and `itemUnit` share a
hue and differ only in tone, because they are exactly `PHYSICAL_CATALOG_ITEMS` — the types that hold
stock. Keep that pairing if either color changes.

Note the token roles when editing any of these. `main` is the chip ground and `contrastText` the label,
while `dark` is what `Chip` uses on **hover** — so in the dark scheme `dark` is *lighter* than `main`,
which reads like a typo and is not. Labels are white on every light-scheme item chip; a ground light
enough to need dark text breaks that row, and such a ground also fails to clear 4.5:1 against white — so
grounds are chosen dark enough to keep the white label.

Both tint tables are dark-scheme-only, so the built-in chips render as stock MUI in the light scheme.
Item-type chips are the exception: they carry their own colors in both schemes.
