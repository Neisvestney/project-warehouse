import {useState} from "react";
import {
  Alert,
  Autocomplete,
  Button,
  DialogActions,
  DialogContent,
  Stack,
  TextField,
  Typography,
} from "@mui/material";
import {useQuery} from "@tanstack/react-query";
import {useForm} from "react-hook-form";
import {printOutputGetReceiptOptionsOptions} from "@/api/@tanstack/react-query.gen";
import type {PrintReceiptOptionDto} from "@/api/types.gen";
import {FormTextField} from "@/components/form/FormTextField";
import {formatReceiptNumber} from "@/components/receipts/receiptUtils";
import {isPrintQuantity} from "@/features/printPlanning/quantity";
import {useDebounce} from "@/hooks/useDebounce";

type FormProps = {busy: boolean; error?: string; onClose: () => void};

export function QuantityForm({
  label,
  quantityLabel,
  initial,
  minimum,
  maximum,
  busy,
  error,
  onClose,
  onSave,
}: FormProps & {
  label: string;
  quantityLabel: string;
  initial: number;
  minimum: number;
  maximum?: number;
  onSave: (quantity: number) => void;
}) {
  const form = useForm({defaultValues: {quantity: String(initial)}});
  return (
    <form onSubmit={form.handleSubmit(({quantity}) => onSave(Number(quantity)))}>
      <DialogContent>
        <Stack spacing={2} sx={{pt: 1}}>
          <Typography>{label}</Typography>
          {error && <Alert severity="error">{error}</Alert>}
          <FormTextField
            name="quantity"
            control={form.control}
            label={quantityLabel}
            slotProps={{htmlInput: {inputMode: "numeric"}}}
            disabled={busy}
            rules={{
              validate: (value) =>
                isPrintQuantity(value, minimum, maximum) ||
                (maximum == null
                  ? `Введите целое число от ${minimum}`
                  : `Введите целое число от ${minimum} до ${maximum}`),
            }}
          />
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={busy}>
          Закрыть
        </Button>
        <Button type="submit" variant="contained" loading={busy}>
          Подтвердить
        </Button>
      </DialogActions>
    </form>
  );
}

export function TransferForm({
  warehouseId,
  busy,
  error,
  onClose,
  onSave,
}: FormProps & {warehouseId: string; onSave: (id: string) => void}) {
  const [selected, setSelected] = useState<PrintReceiptOptionDto | null>(null);
  const [search, setSearch] = useState("");
  const cleaned = useDebounce(search.trim().replace(/^ПРХ-\s*/i, ""));
  const receipts = useQuery({
    ...printOutputGetReceiptOptionsOptions({
      path: {warehouseId},
      query: {search: cleaned || undefined},
    }),
    meta: {suppressGlobalError: true},
  });
  return (
    <>
      <DialogContent>
        <Stack spacing={2} sx={{pt: 1}}>
          {error && <Alert severity="error">{error}</Alert>}
          {receipts.isError && <Alert severity="error">Не удалось загрузить приёмки</Alert>}
          <Autocomplete
            options={receipts.data?.items ?? []}
            value={selected}
            loading={receipts.isPending}
            filterOptions={(options) => options}
            getOptionLabel={(receipt) =>
              receipt.name
                ? `${formatReceiptNumber(receipt.number)} · ${receipt.name}`
                : formatReceiptNumber(receipt.number)
            }
            getOptionKey={(receipt) => receipt.id}
            isOptionEqualToValue={(option, value) => option.id === value.id}
            onChange={(_, receipt) => setSelected(receipt)}
            onInputChange={(_, value, reason) => {
              if (reason === "clear" || reason === "input") setSearch(value);
            }}
            disabled={busy}
            renderInput={(params) => <TextField {...params} label="Приёмка" />}
            loadingText="Загрузка приёмок…"
            noOptionsText="Нет подходящих приёмок"
          />
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={busy}>
          Закрыть
        </Button>
        <Button
          variant="contained"
          disabled={!selected}
          loading={busy}
          onClick={() => selected && onSave(selected.id)}
        >
          Передать
        </Button>
      </DialogActions>
    </>
  );
}
