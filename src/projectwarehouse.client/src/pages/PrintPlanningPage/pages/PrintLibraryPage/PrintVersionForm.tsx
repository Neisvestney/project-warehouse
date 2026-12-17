import {useState} from "react";
import {
  Alert,
  Autocomplete,
  Button,
  Checkbox,
  DialogActions,
  DialogContent,
  FormControlLabel,
  Stack,
  TextField,
  Typography,
} from "@mui/material";
import {useQuery} from "@tanstack/react-query";
import {Controller, useForm, useWatch} from "react-hook-form";
import {printersGetAllOptions} from "@/api/@tanstack/react-query.gen";
import type {
  PrintPlateVersionDto,
  PrintPrinterOption,
  SavePrintPlateVersionRequest,
} from "@/api/types.gen";
import {FormTextField} from "@/components/form/FormTextField";
import PrintGCodeMetadata from "@/features/printPlanning/PrintGCodeMetadata";
import PrintPartQuantities from "@/features/printPlanning/PrintPartQuantities";
import {
  toPrintPartQuantities,
  validPrintPartQuantities,
} from "@/features/printPlanning/partQuantities";
import {printerOptionLabel} from "@/features/printPlanning/printerTypes";
import {useDebounce} from "@/hooks/useDebounce";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";

type Props = {
  version: PrintPlateVersionDto;
  busy: boolean;
  onClose: () => void;
  onSave: (request: SavePrintPlateVersionRequest, onError: (error: unknown) => void) => void;
};

export default function PrintVersionForm({version, busy, onClose, onSave}: Props) {
  const isCopy = !!version.publishedAt;
  const form = useForm({
    defaultValues: {
      durationMinutes: version.durationMinutes?.toString() ?? "",
      outputs: version.outputs,
      anyPrinter: version.anyPrinter,
      compatiblePrinterIds: version.compatiblePrinters,
    },
  });
  const anyPrinter = useWatch({control: form.control, name: "anyPrinter"});
  const {setApiError} = useRhfApiErrors(form);
  const message =
    form.formState.errors.root?.message ||
    form.formState.errors.outputs?.message ||
    form.formState.errors.compatiblePrinterIds?.message;

  return (
    <form
      onSubmit={form.handleSubmit((value) =>
        onSave(
          {
            durationMinutes: Number(value.durationMinutes),
            outputs: toPrintPartQuantities(value.outputs),
            anyPrinter: value.anyPrinter,
            compatiblePrinterIds: value.anyPrinter
              ? []
              : value.compatiblePrinterIds.map((printer) => printer.id),
          },
          setApiError,
        ),
      )}
    >
      <DialogContent>
        <Stack spacing={2} sx={{pt: 1}}>
          {isCopy && (
            <Alert severity="info">
              Новые параметры сохранятся в черновике с тем же файлом G-code.
            </Alert>
          )}
          <Typography color="text.secondary" sx={{overflowWrap: "anywhere"}}>
            {version.fileName}
          </Typography>
          <PrintGCodeMetadata metadata={version.gCodeMetadata} />
          <FormTextField
            control={form.control}
            name="durationMinutes"
            label="Время печати, мин"
            helperText="От первого слоя до окончания печати. Подготовка и снятие учитываются отдельно."
            type="number"
            disabled={busy}
            slotProps={{htmlInput: {min: 1, max: 525600, step: 1}}}
            rules={{
              validate: (value) => {
                const minutes = Number(value);
                return (
                  (Number.isInteger(minutes) && minutes >= 1 && minutes <= 525600) ||
                  "Укажите длительность в целых минутах от 1 до 525600"
                );
              },
            }}
          />
          <Typography variant="subtitle2">Ожидаемый выход за прогон</Typography>
          <Controller
            control={form.control}
            name="outputs"
            rules={{validate: validPrintPartQuantities}}
            render={({field}) => (
              <PrintPartQuantities value={field.value} onChange={field.onChange} disabled={busy} />
            )}
          />
          <Controller
            control={form.control}
            name="anyPrinter"
            render={({field}) => (
              <FormControlLabel
                label="Подходит для всех принтеров"
                control={
                  <Checkbox
                    checked={field.value}
                    onChange={(_, checked) => field.onChange(checked)}
                    disabled={busy}
                  />
                }
              />
            )}
          />
          {!anyPrinter && (
            <Controller
              control={form.control}
              name="compatiblePrinterIds"
              rules={{
                validate: (value) =>
                  form.getValues("anyPrinter") ||
                  value.length > 0 ||
                  "Выберите совместимые принтеры",
              }}
              render={({field}) => (
                <CompatibilitySelect
                  value={field.value}
                  onChange={field.onChange}
                  disabled={busy}
                />
              )}
            />
          )}
          {message && <Alert severity="error">{message}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={busy}>
          Отмена
        </Button>
        <Button type="submit" variant="contained" loading={busy}>
          {isCopy ? "Создать черновик" : "Сохранить"}
        </Button>
      </DialogActions>
    </form>
  );
}

function CompatibilitySelect({
  value,
  onChange,
  disabled,
}: {
  value: PrintPrinterOption[];
  onChange: (value: PrintPrinterOption[]) => void;
  disabled: boolean;
}) {
  const [search, setSearch] = useState("");
  const debounced = useDebounce(search);
  const query = useQuery(printersGetAllOptions({query: {search: debounced || undefined}}));
  const options = new Map((query.data?.items ?? []).map((printer) => [printer.id, printer]));
  return (
    <Autocomplete<PrintPrinterOption, true>
      multiple
      disabled={disabled}
      value={value}
      options={[...options.values(), ...value.filter(({id}) => !options.has(id))]}
      filterOptions={(choices) => choices}
      filterSelectedOptions
      loading={query.isFetching}
      getOptionLabel={printerOptionLabel}
      getOptionKey={(item) => item.id}
      isOptionEqualToValue={(item, selected) => item.id === selected.id}
      getOptionDisabled={() => value.length >= 200}
      onChange={(_, selected) => onChange(selected)}
      onInputChange={(_, text, reason) => {
        if (reason === "input" || reason === "clear") setSearch(text.slice(0, 200));
      }}
      renderOption={(props, item) => {
        const {key, ...rest} = props;
        const warehouse = options.get(item.id)?.warehouseName;
        return (
          <li key={key} {...rest}>
            {warehouse ? `${printerOptionLabel(item)} · ${warehouse}` : printerOptionLabel(item)}
          </li>
        );
      }}
      noOptionsText="Принтеры не найдены"
      loadingText="Поиск принтеров…"
      renderInput={(params) => <TextField {...params} label="Совместимые принтеры" />}
    />
  );
}
