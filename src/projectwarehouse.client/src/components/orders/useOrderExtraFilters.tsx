import {useId, useRef, useState} from "react";
import {
  Box,
  Button,
  Divider,
  Drawer,
  FormHelperText,
  IconButton,
  MenuItem,
  Popover,
  Stack,
  TextField,
  Typography,
  useMediaQuery,
} from "@mui/material";
import type {Theme} from "@mui/material/styles";
import AddIcon from "@mui/icons-material/Add";
import CloseIcon from "@mui/icons-material/Close";
import TuneIcon from "@mui/icons-material/Tune";
import DateField from "@/components/DateField";
import {useBackClosable} from "@/hooks/useBackClosable";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import MarketplaceSupplySelect from "./marketplace/MarketplaceSupplySelect";
import {
  dateFields,
  datePresets,
  type OrderDateField,
  type OrderDateFilter,
  type OrderDatePreset,
} from "./orderDateFilters";

interface OrderExtraFiltersProps {
  fields: OrderDateField[];
  supplyId: string | null;
  supplyEnabled: boolean;
  marketplaceAccountId: string | null;
  dates: OrderDateFilter[];
  onApply: (supplyId: string | null, dates: OrderDateFilter[]) => void;
}

interface DraftDate {
  id: number;
  filter: OrderDateFilter;
}

const customPeriod = "custom";

function dateError({preset, from, to}: OrderDateFilter) {
  if (!preset && from && to && from > to) {
    return "Дата начала должна быть не позже даты окончания";
  }
}

export function useOrderExtraFilters({
  fields,
  supplyId,
  supplyEnabled,
  marketplaceAccountId,
  dates,
  onApply,
}: OrderExtraFiltersProps) {
  const isMobile = useMediaQuery((theme: Theme) => theme.breakpoints.down("sm"));
  const panelId = useId();
  const [anchor, setAnchor] = useState<HTMLElement | null>(null);
  const [shownAnchor, releaseAnchor] = useRetainedValue(anchor);
  const [draftSupplyId, setDraftSupplyId] = useState<string | null>(null);
  const [draftDates, setDraftDates] = useState<DraftDate[]>([]);
  const nextId = useRef(0);
  const pending = useRef<Parameters<OrderExtraFiltersProps["onApply"]> | "cancel" | null>(null);

  const open = anchor !== null;
  useBackClosable(open, () => {
    const applied = pending.current;
    pending.current = null;
    setAnchor(null);
    if (applied && applied !== "cancel") onApply(...applied);
  });

  function close() {
    if (!open || pending.current) return;
    pending.current = "cancel";
    window.history.back();
  }

  function apply(...values: Parameters<OrderExtraFiltersProps["onApply"]>) {
    if (!open || pending.current) return;
    // Let the overlay's history entry pop before replacing the filter URL.
    pending.current = values;
    window.history.back();
  }

  function handleExited() {
    const activeElement = document.activeElement;
    if (
      activeElement === document.body ||
      document.getElementById(panelId)?.contains(activeElement)
    ) {
      document.getElementById(`${panelId}-trigger`)?.focus({preventScroll: true});
    }
    releaseAnchor();
  }

  function updateDate(id: number, filter: OrderDateFilter) {
    setDraftDates((rows) => rows.map((row) => (row.id === id ? {...row, filter} : row)));
  }

  const usedFields = new Set(draftDates.map(({filter}) => filter.field));
  const firstFreeField = fields.find((field) => !usedFields.has(field));
  const invalid = draftDates.some(({filter}) => dateError(filter));

  const content = shownAnchor && (
    <Stack
      component="form"
      onSubmit={(event) => {
        event.preventDefault();
        if (!invalid) {
          const dateFilters = draftDates
            .map(({filter}) => filter)
            .filter(({preset, from, to}) => preset || from || to);
          apply(supplyEnabled ? draftSupplyId : null, dateFilters);
        }
      }}
      sx={{minHeight: 0, maxHeight: "inherit"}}
    >
      <Stack direction="row" sx={{alignItems: "center", justifyContent: "space-between", p: 2}}>
        <Typography id={`${panelId}-title`} variant="h6">
          Дополнительные фильтры
        </Typography>
        <IconButton size="small" aria-label="Закрыть" onClick={close}>
          <CloseIcon />
        </IconButton>
      </Stack>
      <Stack spacing={2} sx={{overflowY: "auto", px: 2, pb: 2, pt: 0.5}}>
        {supplyEnabled && (
          <>
            <MarketplaceSupplySelect
              value={draftSupplyId}
              onChange={setDraftSupplyId}
              marketplaceAccountId={marketplaceAccountId}
            />
            <Divider />
          </>
        )}
        {draftDates.map(({id, filter}) => {
          const error = dateError(filter);
          const errorId = `${panelId}-date-${id}-error`;
          return (
            <Stack
              key={id}
              spacing={1.5}
              sx={{p: 1.5, border: 1, borderColor: "divider", borderRadius: 1}}
            >
              <Box
                sx={{
                  display: "grid",
                  gap: 1,
                  gridTemplateColumns: {
                    xs: "minmax(0, 1fr) auto",
                    sm: "minmax(0, 1.3fr) minmax(0, 1fr) auto",
                  },
                  alignItems: "center",
                }}
              >
                <TextField
                  select
                  size="small"
                  label="Поле даты"
                  value={filter.field}
                  onChange={(event) =>
                    updateDate(id, {...filter, field: event.target.value as OrderDateField})
                  }
                >
                  {fields.map((field) => (
                    <MenuItem
                      key={field}
                      value={field}
                      disabled={field !== filter.field && usedFields.has(field)}
                    >
                      {dateFields[field]}
                    </MenuItem>
                  ))}
                </TextField>
                <TextField
                  select
                  size="small"
                  label="Период"
                  value={filter.preset ?? customPeriod}
                  onChange={(event) =>
                    updateDate(
                      id,
                      event.target.value === customPeriod
                        ? {field: filter.field}
                        : {field: filter.field, preset: event.target.value as OrderDatePreset},
                    )
                  }
                  sx={{gridColumn: {xs: "1 / -1", sm: "auto"}}}
                >
                  {Object.entries(datePresets).map(([preset, label]) => (
                    <MenuItem key={preset} value={preset}>
                      {label}
                    </MenuItem>
                  ))}
                  <MenuItem value={customPeriod}>Свой период</MenuItem>
                </TextField>
                <IconButton
                  size="small"
                  aria-label={`Удалить условие «${dateFields[filter.field]}»`}
                  sx={{gridColumn: {xs: 2, sm: 3}, gridRow: 1}}
                  onClick={() => setDraftDates((rows) => rows.filter((row) => row.id !== id))}
                >
                  <CloseIcon fontSize="small" />
                </IconButton>
              </Box>
              {!filter.preset && (
                <>
                  <Stack direction="row" spacing={1}>
                    <DateField
                      size="small"
                      fullWidth
                      label="С"
                      value={filter.from ?? null}
                      onChange={(from) => updateDate(id, {...filter, from: from ?? undefined})}
                      error={Boolean(error)}
                      slotProps={{
                        htmlInput: {
                          max: "9999-12-31",
                          "aria-describedby": error ? errorId : undefined,
                        },
                      }}
                    />
                    <DateField
                      size="small"
                      fullWidth
                      label="По"
                      value={filter.to ?? null}
                      onChange={(to) => updateDate(id, {...filter, to: to ?? undefined})}
                      error={Boolean(error)}
                      slotProps={{
                        htmlInput: {
                          max: "9999-12-31",
                          "aria-describedby": error ? errorId : undefined,
                        },
                      }}
                    />
                  </Stack>
                  {error && (
                    <FormHelperText id={errorId} error>
                      {error}
                    </FormHelperText>
                  )}
                </>
              )}
            </Stack>
          );
        })}
        <Button
          startIcon={<AddIcon />}
          disabled={!firstFreeField}
          onClick={() => {
            if (!firstFreeField) return;
            const id = nextId.current++;
            setDraftDates((rows) => [...rows, {id, filter: {field: firstFreeField}}]);
          }}
          sx={{alignSelf: "flex-start"}}
        >
          Добавить условие по дате
        </Button>
      </Stack>
      <Divider />
      <Stack
        direction="row"
        spacing={1}
        sx={{
          justifyContent: "space-between",
          p: 2,
          pb: {xs: "max(16px, env(safe-area-inset-bottom))", sm: 2},
        }}
      >
        <Button onClick={() => apply(null, [])}>Сбросить</Button>
        <Button type="submit" variant="contained" disabled={invalid}>
          Применить
        </Button>
      </Stack>
    </Stack>
  );

  const paper = {
    id: panelId,
    role: "dialog",
    "aria-modal": true,
    "aria-labelledby": `${panelId}-title`,
  };
  const pointerEvents = open ? undefined : "none";

  const trigger = (
    <Button
      id={panelId + "-trigger"}
      variant="outlined"
      size="small"
      startIcon={<TuneIcon />}
      aria-haspopup="dialog"
      aria-expanded={open}
      aria-controls={open ? panelId : undefined}
      onClick={(event) => {
        const initialDates: OrderDateFilter[] = dates.length ? dates : [{field: "plannedShipment"}];
        setDraftSupplyId(supplyId);
        setDraftDates(initialDates.map((filter, id) => ({id, filter})));
        nextId.current = initialDates.length;
        setAnchor(event.currentTarget);
      }}
    >
      Ещё фильтры
    </Button>
  );
  const panel = isMobile ? (
    <Drawer
      anchor="bottom"
      open={open}
      onClose={close}
      disableRestoreFocus
      slotProps={{
        paper: {...paper, sx: {maxHeight: "90dvh", pointerEvents}},
        transition: {appear: true, onExited: handleExited},
      }}
    >
      {content}
    </Drawer>
  ) : (
    <Popover
      anchorEl={() => document.getElementById(panelId + "-trigger") ?? shownAnchor!}
      open={open}
      onClose={close}
      disableRestoreFocus
      anchorOrigin={{vertical: "bottom", horizontal: "right"}}
      transformOrigin={{vertical: "top", horizontal: "right"}}
      slotProps={{
        paper: {
          ...paper,
          sx: {width: 560, display: "flex", flexDirection: "column", pointerEvents},
        },
        transition: {onExited: handleExited},
      }}
    >
      {content}
    </Popover>
  );
  return {trigger, panel, visible: shownAnchor !== null};
}
