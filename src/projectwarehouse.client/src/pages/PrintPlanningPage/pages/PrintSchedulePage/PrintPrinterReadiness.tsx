import {Alert, Box, Button, Checkbox, FormControlLabel, Stack, Typography} from "@mui/material";
import {useMutation, useQuery} from "@tanstack/react-query";
import {useSnackbar} from "notistack";
import {useState} from "react";
import {
  printRunsGetReadinessOptions,
  printRunsSetReadinessMutation,
} from "@/api/@tanstack/react-query.gen";
import type {PrinterReadinessDto, PrinterReadinessResult} from "@/api/types.gen";
import ConfirmDialog from "@/components/ConfirmDialog";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {extractErrorMessage} from "@/utils/errorUtils";
import PrintScheduleDisclosure from "./PrintScheduleDisclosure";
import {scheduleDateTime} from "./scheduleTime";

type Props = {
  warehouseId: string;
  timeZoneId: string;
  onRefresh: () => Promise<unknown>;
};

type Selection = {
  warehouseId: string;
  printers: PrinterReadinessDto[];
  selected: Set<string>;
};

export default function PrintPrinterReadiness({warehouseId, timeZoneId, onRefresh}: Props) {
  const {enqueueSnackbar} = useSnackbar();
  const [dialog, setDialog] = useState<Selection | null>(null);
  const [shown, releaseDialog] = useRetainedValue(dialog);
  const [results, setResults] = useState<PrinterReadinessResult[]>([]);
  const [error, setError] = useState<string | null>(null);
  const query = useQuery({
    ...printRunsGetReadinessOptions({query: {warehouseId}}),
    refetchInterval: 10000,
    meta: {suppressGlobalError: true},
  });
  const mutation = useMutation({
    ...printRunsSetReadinessMutation(),
    retry: false,
    meta: {suppressGlobalError: true},
  });
  const printers = query.data ?? [];
  const available = printers.filter((printer) => printer.canConfirm && !printer.readyUntil);
  const waiting = printers.filter((printer) => printer.readyUntil);
  const format = scheduleDateTime(timeZoneId);

  function open() {
    setError(null);
    setResults([]);
    setDialog({
      warehouseId,
      printers: available,
      selected: new Set(available.map(({printerId}) => printerId)),
    });
  }

  function toggle(printerId: string, checked: boolean) {
    setDialog((current) => {
      if (!current) return current;
      const selected = new Set(current.selected);
      if (checked) selected.add(printerId);
      else selected.delete(printerId);
      return {...current, selected};
    });
  }

  async function save(printerIds: string[], ready: boolean) {
    if (mutation.isPending || printerIds.length === 0) return;
    setError(null);
    try {
      const response = await mutation.mutateAsync({body: {warehouseId, printerIds, ready}});
      if (ready) {
        setResults(response);
        if (response.length === printerIds.length && response.every(({success}) => success)) {
          setDialog(null);
          enqueueSnackbar("Готовность подтверждена", {variant: "success"});
        }
      } else if (response.some(({success}) => !success)) {
        setError("Не удалось отозвать готовность. Обновите список принтеров.");
      }
    } catch (problem) {
      setError(extractErrorMessage(problem));
    } finally {
      await Promise.allSettled([query.refetch(), onRefresh()]);
    }
  }

  return (
    <>
      <Box sx={{py: 0.75, px: 1, border: 1, borderColor: "divider", borderRadius: 1}}>
        <PrintScheduleDisclosure
          summary={
            waiting.length ? `Разрешения на запуск: ${waiting.length}` : "Разрешения на запуск"
          }
          empty=""
          height="auto"
        >
          <Stack spacing={1}>
            <Button
              variant="contained"
              sx={{alignSelf: "flex-start"}}
              disabled={mutation.isPending || available.length === 0}
              onClick={open}
            >
              Подтвердить готовность принтеров
            </Button>
            {query.isError && !query.data && (
              <Typography variant="body2" color="error.main">
                Не удалось загрузить разрешения
              </Typography>
            )}
            {waiting.length > 0 && (
              <Stack spacing={1} sx={{maxBlockSize: "min(24rem, 55dvh)", overflowY: "auto"}}>
                {waiting.map(({printerId, printerName, readyUntil, canRevoke}) => (
                  <Alert
                    key={printerId}
                    severity="info"
                    action={
                      canRevoke && (
                        <Button
                          disabled={mutation.isPending}
                          onClick={() => void save([printerId], false)}
                        >
                          Отозвать
                        </Button>
                      )
                    }
                  >
                    {printerName} · Готов, ждёт задания
                    {readyUntil && ` · до ${format.format(new Date(readyUntil))}`}
                  </Alert>
                ))}
              </Stack>
            )}
          </Stack>
        </PrintScheduleDisclosure>
      </Box>
      {!dialog && error && <Alert severity="error">{error}</Alert>}
      <ConfirmDialog
        open={dialog?.warehouseId === warehouseId}
        onClose={() => setDialog(null)}
        onExited={releaseDialog}
        title="Подтвердить готовность принтеров"
        isPending={mutation.isPending}
        confirmDisabled={!shown?.selected.size || results.length > 0}
        onConfirm={() => {
          if (dialog?.warehouseId === warehouseId) void save([...dialog.selected], true);
        }}
      >
        {shown && (
          <Stack spacing={1}>
            <Typography variant="body2">
              Проверьте столы и материал. Для каждого отмеченного принтера WMS сможет запустить один
              прогон до конца смены.
            </Typography>
            {shown.printers.map(({printerId, printerName}) => {
              const result = results.find((item) => item.printerId === printerId);
              if (result) {
                return (
                  <Alert key={printerId} severity={result.success ? "success" : "warning"}>
                    {printerName} ·{" "}
                    {result.success ? "Готовность подтверждена" : readinessError(result.error)}
                  </Alert>
                );
              }
              return (
                <FormControlLabel
                  key={printerId}
                  label={printerName}
                  control={
                    <Checkbox
                      checked={shown.selected.has(printerId)}
                      disabled={mutation.isPending || results.length > 0}
                      onChange={(_, checked) => toggle(printerId, checked)}
                    />
                  }
                />
              );
            })}
            {error && <Alert severity="error">{error}</Alert>}
          </Stack>
        )}
      </ConfirmDialog>
    </>
  );
}

function readinessError(error: string | null) {
  switch (error) {
    case "notReady":
      return "принтер или смена больше не доступны для подтверждения";
    default:
      return "готовность не подтверждена";
  }
}
