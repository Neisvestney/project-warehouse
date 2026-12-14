import {useEffect, useRef, useState} from "react";
import {Alert, Box, Button, IconButton, Paper, Stack, TextField, Typography} from "@mui/material";
import DeleteOutlineIcon from "@mui/icons-material/DeleteOutlined";
import type {PrintMixItemDto, SavePrintMixRequest} from "@/api/types.gen";

const colors = ["#4675b5", "#338273", "#a76035", "#805aa6", "#a14e69", "#55764a"];

type Props = {
  items: PrintMixItemDto[];
  focusedItemId: string | null;
  canEdit: boolean;
  busy: boolean;
  error?: string;
  onSave: (request: SavePrintMixRequest) => void;
};

export default function PrintMixEditor({
  items,
  focusedItemId,
  canEdit,
  busy,
  error,
  onSave,
}: Props) {
  const [draft, setDraft] = useState(items);
  const [emptyInputId, setEmptyInputId] = useState<string | null>(null);
  const selectedRow = useRef<HTMLDivElement>(null);
  const track = useRef<HTMLDivElement>(null);
  const total = draft.reduce((sum, item) => sum + item.percent, 0);
  const changed =
    draft.length !== items.length ||
    draft.some((item, index) => item.percent !== items[index]?.percent);
  const active = draft.flatMap((item, index) => (item.percent > 0 ? [{...item, index}] : []));
  const boundaries = active.slice(0, -1).map((item, index) => ({
    left: item,
    right: active[index + 1]!,
    position: active.slice(0, index + 1).reduce((sum, row) => sum + row.percent, 0),
  }));
  const showBar = total === 100;

  useEffect(() => {
    if (focusedItemId) selectedRow.current?.scrollIntoView({block: "nearest"});
  }, [focusedItemId]);

  function resize(leftIndex: number, rightIndex: number, value: number) {
    setDraft((current) => {
      const combined = current[leftIndex]!.percent + current[rightIndex]!.percent;
      const left = Math.min(combined - 1, Math.max(1, value));
      return current.map((item, index) =>
        index === leftIndex
          ? {...item, percent: left}
          : index === rightIndex
            ? {...item, percent: combined - left}
            : item,
      );
    });
  }

  return (
    <Paper variant="outlined" sx={{p: 2}}>
      <Stack spacing={2}>
        <Typography variant="h6">Пропорции выпуска</Typography>
        <Typography variant="body2" color="text.secondary">
          Доли по штукам готовых товаров. Товары с долей 0% не печатаются по пропорциям.
        </Typography>
        {draft.length === 0 && (
          <Typography variant="body2" color="text.secondary">
            Добавьте товары через «Запланировать 3D-печать» в прогнозе остатков.
          </Typography>
        )}
        {showBar && (
          <Box ref={track} sx={{position: "relative", display: "flex", height: 34, my: 1}}>
            {active.map((item) => (
              <Box
                key={item.catalogItemId}
                title={`${item.catalogItemName} · ${item.percent}%`}
                sx={{
                  width: `${item.percent}%`,
                  minWidth: 0,
                  overflow: "hidden",
                  textAlign: "center",
                  lineHeight: "34px",
                  color: "common.white",
                  bgcolor: colors[item.index % colors.length],
                  fontSize: "0.875rem",
                  fontWeight: 600,
                }}
              >
                {item.percent >= 8 ? `${item.percent}%` : ""}
              </Box>
            ))}
            {canEdit &&
              boundaries.map(({left, right, position}) => (
                <Box
                  key={left.catalogItemId}
                  component="button"
                  type="button"
                  role="slider"
                  disabled={busy}
                  aria-label={`Граница между ${left.catalogItemName} и ${right.catalogItemName}`}
                  aria-valuemin={1}
                  aria-valuemax={left.percent + right.percent - 1}
                  aria-valuenow={left.percent}
                  aria-valuetext={`${left.percent}% и ${right.percent}%`}
                  onPointerDown={(event) => {
                    if (event.button === 0) event.currentTarget.setPointerCapture(event.pointerId);
                  }}
                  onPointerMove={(event) => {
                    if (!event.currentTarget.hasPointerCapture(event.pointerId) || !track.current)
                      return;
                    const rect = track.current.getBoundingClientRect();
                    resize(
                      left.index,
                      right.index,
                      Math.round(((event.clientX - rect.left) / rect.width) * 100) -
                        position +
                        left.percent,
                    );
                  }}
                  onKeyDown={(event) => {
                    if (event.key !== "ArrowLeft" && event.key !== "ArrowRight") return;
                    event.preventDefault();
                    resize(
                      left.index,
                      right.index,
                      left.percent + (event.key === "ArrowLeft" ? -1 : 1),
                    );
                  }}
                  sx={{
                    position: "absolute",
                    top: 0,
                    bottom: 0,
                    left: `${position}%`,
                    transform: "translateX(-50%)",
                    width: 14,
                    p: 0,
                    border: 0,
                    touchAction: "none",
                    bgcolor: "transparent",
                    cursor: "col-resize",
                    "&::after": {
                      content: '""',
                      display: "block",
                      width: 4,
                      height: "100%",
                      mx: "auto",
                      bgcolor: "background.paper",
                      boxShadow: 1,
                    },
                  }}
                />
              ))}
          </Box>
        )}
        {draft.map((item, index) => (
          <Stack
            ref={item.catalogItemId === focusedItemId ? selectedRow : undefined}
            key={item.catalogItemId}
            direction="row"
            spacing={1}
            sx={{
              alignItems: "center",
              p: 0.75,
              borderRadius: 1,
              bgcolor: item.catalogItemId === focusedItemId ? "action.selected" : undefined,
            }}
          >
            <Box
              sx={{
                width: 10,
                height: 10,
                flexShrink: 0,
                borderRadius: "50%",
                bgcolor: colors[index % colors.length],
              }}
            />
            <Typography variant="body2" sx={{flex: 1, overflowWrap: "anywhere"}}>
              {item.catalogItemName || "Товар недоступен"}
            </Typography>
            {canEdit ? (
              <>
                <TextField
                  type="number"
                  size="small"
                  label="Доля, %"
                  value={emptyInputId === item.catalogItemId ? "" : item.percent}
                  disabled={busy}
                  slotProps={{
                    htmlInput: {
                      min: 0,
                      max: 100,
                      step: 1,
                      "aria-label": `Доля товара ${item.catalogItemName}, %`,
                    },
                  }}
                  sx={{width: 94}}
                  onBlur={() => setEmptyInputId(null)}
                  onChange={(event) => {
                    const input = event.target.value;
                    const value = Number(input);
                    if (Number.isInteger(value) && value >= 0 && value <= 100) {
                      setEmptyInputId(input === "" ? item.catalogItemId : null);
                      setDraft((current) =>
                        current.map((row) =>
                          row.catalogItemId === item.catalogItemId ? {...row, percent: value} : row,
                        ),
                      );
                    }
                  }}
                />
                <IconButton
                  aria-label={`Убрать ${item.catalogItemName} из пропорций`}
                  disabled={busy}
                  onClick={() =>
                    setDraft((current) =>
                      current.filter((row) => row.catalogItemId !== item.catalogItemId),
                    )
                  }
                >
                  <DeleteOutlineIcon />
                </IconButton>
              </>
            ) : (
              <Typography variant="body2">{item.percent}%</Typography>
            )}
          </Stack>
        ))}
        {total !== 0 && total !== 100 && (
          <Alert severity="warning">
            Сумма долей — {total}%. Установите 100% или обнулите все доли.
          </Alert>
        )}
        {error && <Alert severity="error">{error}</Alert>}
        {canEdit && changed && (
          <Stack direction="row" spacing={1}>
            <Button disabled={busy} onClick={() => setDraft(items)}>
              Отменить правки
            </Button>
            <Button
              variant="contained"
              loading={busy}
              disabled={total !== 0 && total !== 100}
              onClick={() =>
                onSave({items: draft.map(({catalogItemId, percent}) => ({catalogItemId, percent}))})
              }
            >
              Сохранить пропорции
            </Button>
          </Stack>
        )}
      </Stack>
    </Paper>
  );
}
