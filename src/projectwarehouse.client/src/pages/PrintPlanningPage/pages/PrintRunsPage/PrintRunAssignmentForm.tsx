import {useState} from "react";
import {
  Alert,
  Autocomplete,
  Button,
  DialogActions,
  DialogContent,
  MenuItem,
  Stack,
  TextField,
  Typography,
} from "@mui/material";
import {useQuery} from "@tanstack/react-query";
import {Controller, useForm, useWatch} from "react-hook-form";
import {
  printRunsGetVersionOptionsOptions,
  printersGetAllOptions,
  printersGetWarehousesOptions,
} from "@/api/@tanstack/react-query.gen";
import type {
  CreatePrintRunRequest,
  PrintPrinterOption,
  PrintRunDto,
  PrintRunManualPriority,
  PrintVersionOption,
} from "@/api/types.gen";
import {FormTextField} from "@/components/form/FormTextField";
import PrintGCodeMetadata from "@/features/printPlanning/PrintGCodeMetadata";
import {
  printPlanningManage,
  printPlanningManageAssigned,
} from "@/features/printPlanning/permissions";
import {printerOptionLabel} from "@/features/printPlanning/printerTypes";
import {useDebounce} from "@/hooks/useDebounce";
import {useHasWarehousePermission} from "@/hooks/usePermission";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";
import {extractErrorMessage} from "@/utils/errorUtils";

type Props = {
  run: PrintRunDto | null;
  selectedWarehouseId: string | null;
  busy: boolean;
  onClose: () => void;
  onCreatePrinter: (
    warehouseId: string,
    name: string,
    onSuccess: (printer: PrintPrinterOption) => void,
    onError: (error: unknown) => void,
  ) => void;
  onSave: (
    request: CreatePrintRunRequest,
    file: File | null,
    onError: (error: unknown) => void,
  ) => void;
};

type PrinterChoice = PrintPrinterOption | {createName: string};
type PrintSource = "library" | "file" | "none";

function versionLabel(version: PrintVersionOption): string {
  return `${version.plateName} · версия ${version.number}`;
}

export default function PrintRunAssignmentForm({
  run,
  selectedWarehouseId,
  busy,
  onClose,
  onCreatePrinter,
  onSave,
}: Props) {
  const [printerInput, setPrinterInput] = useState<string | null>(null);
  const [versionSearch, setVersionSearch] = useState("");
  const [file, setFile] = useState<File | null>(null);
  const printerSearch = printerInput?.trim() ?? "";
  const printerFilter = useDebounce(printerSearch);
  const versionFilter = useDebounce(versionSearch);
  const warehouses = useQuery(printersGetWarehousesOptions({query: {forEdit: true}}));
  const initialWarehouse =
    warehouses.data?.find((warehouse) => warehouse.id === selectedWarehouseId) ??
    (warehouses.data?.length === 1 ? warehouses.data[0] : null);
  const form = useForm({
    defaultValues: {
      warehouseId: run?.warehouseId ?? initialWarehouse?.id ?? "",
      printerId: run
        ? {id: run.printerId, name: run.printerName, type: run.printerType}
        : (null as PrintPrinterOption | null),
      plateVersionId:
        run?.plateVersionId && run.plateVersionNumber != null && run.fileName
          ? {
              id: run.plateVersionId,
              plateName: run.plateName,
              number: run.plateVersionNumber,
              durationMinutes: run.durationMinutes,
              fileName: run.fileName,
              outputs: run.expectedOutputs,
              gCodeMetadata: run.gCodeMetadata ?? null,
              transferMinutes: null,
            }
          : (null as PrintVersionOption | null),
      source: (run
        ? run.plateVersionId
          ? "library"
          : run.gCodeFileId
            ? "file"
            : "none"
        : "library") as PrintSource,
      durationMinutes: run && !run.plateVersionId ? String(run.durationMinutes) : "",
      manualPriority: (run?.manualPriority ?? "afterDemands") as PrintRunManualPriority,
    },
  });
  const warehouseId = useWatch({control: form.control, name: "warehouseId"});
  const canCreatePrinter = useHasWarehousePermission(
    printPlanningManage,
    printPlanningManageAssigned,
    warehouseId || undefined,
  );
  const printer = useWatch({control: form.control, name: "printerId"});
  const version = useWatch({control: form.control, name: "plateVersionId"});
  const source = useWatch({control: form.control, name: "source"});
  const pinned = run?.isSchedulePinned === true;
  const printers = useQuery({
    ...printersGetAllOptions({
      query: {warehouseId, isActive: true, search: printerFilter || undefined},
    }),
    enabled: !!warehouseId,
    meta: {suppressGlobalError: true},
  });
  const versions = useQuery({
    ...printRunsGetVersionOptionsOptions({
      query: {
        warehouseId,
        printerId: printer?.id,
        runId: run?.id,
        search: versionFilter || undefined,
      },
    }),
    enabled: !!warehouseId && !!printer && source === "library",
    retry: false,
    meta: {suppressGlobalError: true},
  });
  const {setApiError} = useRhfApiErrors(form);
  const transferMinutes =
    versions.data?.items.find(({id}) => id === version?.id)?.transferMinutes ??
    version?.transferMinutes;
  const fieldError =
    form.formState.errors.warehouseId?.message ||
    form.formState.errors.printerId?.message ||
    form.formState.errors.plateVersionId?.message ||
    form.formState.errors.durationMinutes?.message ||
    form.formState.errors.root?.message;

  function selectPrinter(selected: PrintPrinterOption | null) {
    form.setValue("printerId", selected, {shouldDirty: true});
    form.clearErrors("printerId");
    form.setValue("plateVersionId", null);
    setPrinterInput(null);
    setVersionSearch("");
  }

  return (
    <form
      onSubmit={form.handleSubmit((value) => {
        if (
          !busy &&
          printerInput === null &&
          value.warehouseId &&
          value.printerId &&
          (value.source !== "library" || value.plateVersionId) &&
          (value.source !== "file" || file || run?.gCodeFileId)
        ) {
          onSave(
            {
              warehouseId: value.warehouseId,
              printerId: value.printerId.id,
              plateVersionId: value.source === "library" ? value.plateVersionId?.id : null,
              gCodeFileId: value.source === "file" && !file ? run?.gCodeFileId : null,
              durationMinutes:
                value.source !== "library" && value.durationMinutes.trim()
                  ? Number(value.durationMinutes)
                  : null,
              manualPriority: value.manualPriority,
            },
            value.source === "file" ? file : null,
            setApiError,
          );
        }
      })}
    >
      <DialogContent>
        <Stack spacing={2} sx={{pt: 1}}>
          {run ? (
            <Typography>{run.warehouseName}</Typography>
          ) : (
            <Controller
              control={form.control}
              name="warehouseId"
              rules={{required: "Выберите склад"}}
              render={({field}) => (
                <Autocomplete
                  value={warehouses.data?.find(({id}) => id === field.value) ?? null}
                  options={warehouses.data ?? []}
                  loading={warehouses.isFetching}
                  disabled={busy}
                  getOptionLabel={(item) => item.name}
                  getOptionKey={(item) => item.id}
                  onChange={(_, selected) => {
                    field.onChange(selected?.id ?? "");
                    selectPrinter(null);
                  }}
                  noOptionsText="Нет доступных складов"
                  loadingText="Загрузка складов…"
                  renderInput={(params) => <TextField {...params} label="Склад" />}
                />
              )}
            />
          )}
          <Controller
            control={form.control}
            name="printerId"
            rules={{required: "Выберите принтер"}}
            render={({field}) => {
              const choices: PrinterChoice[] = [
                ...withSelected<PrintPrinterOption>(printers.data?.items, field.value),
              ];
              if (
                canCreatePrinter &&
                printerSearch.length > 0 &&
                printerSearch.length <= 100 &&
                printerSearch === printerFilter &&
                printers.isSuccess &&
                !printers.isFetching &&
                !choices.some(
                  (choice) =>
                    "name" in choice && choice.name.toLowerCase() === printerSearch.toLowerCase(),
                )
              ) {
                choices.push({createName: printerSearch});
              }

              return (
                <Autocomplete<PrinterChoice>
                  value={field.value}
                  inputValue={printerInput ?? (field.value ? printerOptionLabel(field.value) : "")}
                  options={choices}
                  filterOptions={(choices) => choices}
                  loading={printers.isFetching}
                  disabled={busy || pinned || !warehouseId}
                  getOptionLabel={(item) =>
                    "createName" in item
                      ? `Создать неуправляемый «${item.createName}»`
                      : printerOptionLabel(item)
                  }
                  getOptionKey={(item) => ("createName" in item ? "" : item.id)}
                  isOptionEqualToValue={(item, selected) =>
                    "id" in item && "id" in selected && item.id === selected.id
                  }
                  onChange={(_, selected) => {
                    if (selected && "createName" in selected) {
                      if (!canCreatePrinter || busy) return;
                      form.clearErrors("printerId");
                      onCreatePrinter(
                        warehouseId,
                        selected.createName,
                        (created) => {
                          if (form.getValues("warehouseId") === warehouseId) selectPrinter(created);
                        },
                        (error) => {
                          if (form.getValues("warehouseId") === warehouseId) {
                            form.setError("printerId", {
                              type: "server",
                              message: extractErrorMessage(error),
                            });
                          }
                        },
                      );
                    } else {
                      selectPrinter(selected);
                    }
                  }}
                  onInputChange={(_, text, reason) => {
                    if (reason === "input" || reason === "clear")
                      setPrinterInput(text.slice(0, 200));
                  }}
                  noOptionsText="Активные принтеры не найдены"
                  loadingText="Поиск принтеров…"
                  renderInput={(params) => <TextField {...params} label="Принтер" />}
                />
              );
            }}
          />
          {pinned && (
            <Alert severity="info">
              Чтобы изменить принтер, источник или длительность, снимите закрепление в расписании.
            </Alert>
          )}
          <FormTextField
            control={form.control}
            name="source"
            label="Источник печати"
            select
            disabled={busy || pinned}
          >
            <MenuItem value="library">Нарезка из библиотеки</MenuItem>
            <MenuItem value="file">Разовый G-code</MenuItem>
            <MenuItem value="none">Запуск на принтере без файла в WMS</MenuItem>
          </FormTextField>
          {source === "library" && (
            <Controller
              control={form.control}
              name="plateVersionId"
              rules={{required: "Выберите версию нарезки"}}
              render={({field}) => (
                <Autocomplete
                  value={field.value}
                  options={withSelected(versions.data?.items, field.value)}
                  filterOptions={(choices) => choices}
                  loading={versions.isFetching}
                  disabled={busy || pinned || !printer}
                  getOptionLabel={versionLabel}
                  getOptionKey={(item) => item.id}
                  isOptionEqualToValue={(item, selected) => item.id === selected.id}
                  onChange={(_, selected) => field.onChange(selected)}
                  onInputChange={(_, text, reason) => {
                    if (reason === "input" || reason === "clear")
                      setVersionSearch(text.slice(0, 200));
                  }}
                  noOptionsText="Совместимые версии не найдены"
                  loadingText="Поиск версий…"
                  renderInput={(params) => <TextField {...params} label="Версия нарезки" />}
                />
              )}
            />
          )}
          {source === "library" && version && (
            <Stack spacing={0.5} sx={{color: "text.secondary"}}>
              <Typography variant="body2" sx={{overflowWrap: "anywhere"}}>
                {version.fileName} · {version.durationMinutes} мин
              </Typography>
              {transferMinutes != null && (
                <Typography variant="body2">
                  {transferMinutes === 0
                    ? "На принтере есть копия G-code"
                    : `Передача G-code ≈ ${transferMinutes} мин без ожидания шлюза`}
                </Typography>
              )}
              <PrintGCodeMetadata
                metadata={version.gCodeMetadata}
                durationMinutes={version.durationMinutes}
                outputCount={version.outputs.reduce((sum, part) => sum + part.quantity, 0)}
              />
              <Typography variant="body2">
                {version.outputs.map((part) => `${part.partName} × ${part.quantity}`).join(", ")}
              </Typography>
            </Stack>
          )}
          {source === "file" && (
            <Stack spacing={0.5} sx={{alignItems: "flex-start"}}>
              <Button component="label" variant="outlined" disabled={busy || pinned}>
                {file || run?.gCodeFileId ? "Заменить G-code" : "Выбрать G-code"}
                <input
                  type="file"
                  accept=".gcode,.gco"
                  aria-label="Файл G-code"
                  disabled={busy || pinned}
                  onChange={(event) => {
                    if (event.target.files?.[0]) setFile(event.target.files[0]);
                    event.target.value = "";
                  }}
                  style={{
                    position: "absolute",
                    width: 1,
                    height: 1,
                    overflow: "hidden",
                    clipPath: "inset(50%)",
                  }}
                />
              </Button>
              <Typography variant="body2" sx={{overflowWrap: "anywhere"}}>
                {file?.name ?? (run?.gCodeFileId ? run.fileName : "Файл не выбран")}
              </Typography>
              {!file && run?.gCodeFileId && (
                <PrintGCodeMetadata metadata={run.gCodeMetadata ?? null} />
              )}
            </Stack>
          )}
          {source !== "library" && (
            <FormTextField
              control={form.control}
              name="durationMinutes"
              label="Длительность печати, мин"
              helperText={source === "file" && file ? "Пусто — взять оценку из G-code" : undefined}
              type="number"
              disabled={busy || pinned}
              slotProps={{htmlInput: {min: 1, max: 525600, step: 1}}}
              rules={{
                validate: (value) => {
                  if (source === "file" && file && value === "") return true;
                  const minutes = Number(value);
                  return (
                    (Number.isInteger(minutes) && minutes > 0 && minutes <= 525600) ||
                    "Укажите длительность от 1 до 525 600 минут"
                  );
                },
              }}
            />
          )}
          <FormTextField
            control={form.control}
            name="manualPriority"
            label="Приоритет"
            select
            disabled={busy}
          >
            <MenuItem value="afterDemands">После потребностей</MenuItem>
            <MenuItem value="beforeDemands">До потребностей</MenuItem>
          </FormTextField>
          {printers.isLoadingError && <Alert severity="error">Не удалось загрузить принтеры</Alert>}
          {source === "library" && versions.isLoadingError && (
            <Alert severity="error">
              Не удалось подобрать версии. Проверьте, что принтер активен и находится на складе
              прогона.
            </Alert>
          )}
          {fieldError && <Alert severity="error">{fieldError}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={busy}>
          Отмена
        </Button>
        <Button
          type="submit"
          variant="contained"
          loading={busy}
          disabled={
            printerInput !== null ||
            !printer ||
            (source === "library" && (!version || versions.isLoadingError)) ||
            (source === "file" && !file && !run?.gCodeFileId)
          }
        >
          Сохранить
        </Button>
      </DialogActions>
    </form>
  );
}

function withSelected<T extends {id: string}>(items: T[] | undefined, selected: T | null): T[] {
  const options = items ?? [];
  return selected && !options.some((option) => option.id === selected.id)
    ? [selected, ...options]
    : options;
}
