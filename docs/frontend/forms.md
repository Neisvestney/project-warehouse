# Поля форм

[Фронтенд](README.md)

## Forms

## `FormTextField`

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

## `TextFieldWithScanner`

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

## `FormTimeZoneField`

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

## `DateField`

Native `type="date"` `TextField` for a date bound to state that lands a render later — a URL param set through
`setParam`, which commits in a transition. Takes `value: string | null` (`yyyy-MM-dd`) and calls
`onChange(value | null)` on every keystroke. While focused it shows its own draft instead of `value`: a
re-render with the stale value would reset the segment being typed, so `15` in the day would end up as `05`.
On blur it goes back to showing `value`. The label is always shrunk. Every date filter kept in the URL uses it;
a date in a form bound to local or RHF state can stay a plain `TextField`.

## `ClampedIntegerField`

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
