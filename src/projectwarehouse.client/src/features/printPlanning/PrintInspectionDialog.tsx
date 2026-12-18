import {useState} from "react";
import {
  Alert,
  Box,
  Button,
  Checkbox,
  FormControlLabel,
  DialogActions,
  DialogContent,
  Stack,
  Typography,
} from "@mui/material";
import {useMutation, useQueryClient} from "@tanstack/react-query";
import {useForm} from "react-hook-form";
import {printRunsInspectMutation} from "@/api/@tanstack/react-query.gen";
import type {InspectPrintRunRequest, PrintRunDto} from "@/api/types.gen";
import {FormTextField} from "@/components/form/FormTextField";
import PrintFormDialog from "./PrintFormDialog";
import {isPrintQuantity} from "@/features/printPlanning/quantity";
import {extractErrorMessage} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";

type Props = {
  run: PrintRunDto | null;
  manual?: boolean;
  onClose: () => void;
  onInspected: (run: PrintRunDto) => void;
};

export default function PrintInspectionDialog({run, manual, onClose, onInspected}: Props) {
  const queryClient = useQueryClient();
  const mutation = useMutation({
    ...printRunsInspectMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (updated) => {
      onInspected(updated);
      void queryClient.invalidateQueries({queryKey: byOperation("printOutputGetParts")});
      void queryClient.invalidateQueries({queryKey: byOperation("printOutputGetAssemblyOptions")});
    },
  });
  function close() {
    mutation.reset();
    onClose();
  }
  return (
    <PrintFormDialog
      target={run}
      title="Проверка деталей"
      busy={mutation.isPending}
      onClose={close}
    >
      {(shown) => (
        <InspectionForm
          key={shown.id}
          run={shown}
          initiallyManual={manual}
          busy={mutation.isPending}
          error={mutation.error ? extractErrorMessage(mutation.error) : undefined}
          onClose={close}
          onSave={(body) => mutation.mutate({path: {id: shown.id}, body})}
        />
      )}
    </PrintFormDialog>
  );
}

function InspectionForm({
  run,
  initiallyManual,
  busy,
  error,
  onClose,
  onSave,
}: {
  run: PrintRunDto;
  initiallyManual?: boolean;
  busy: boolean;
  error?: string;
  onClose: () => void;
  onSave: (request: InspectPrintRunRequest) => void;
}) {
  const [manual, setManual] = useState(initiallyManual || run.outcome !== "completed");
  const releaseBed = run.bedReleasedAt === null;
  const canApprove = releaseBed && run.printerType === "flashForgeAdventurer5M";
  const [approveNextStart, setApproveNextStart] = useState(canApprove);
  const form = useForm({
    defaultValues: {
      parts: run.expectedOutputs.map((part) => ({
        partId: part.partId,
        goodCount: "",
        rejectedCount: "",
      })),
    },
  });
  const quantityRules = {
    validate: (value: unknown) =>
      (typeof value === "string" && isPrintQuantity(value)) || "Введите целое число от 0",
  };
  return (
    <Box
      component="form"
      onSubmit={form.handleSubmit(({parts}) =>
        onSave({
          allGood: false,
          releaseBed,
          approveNextStart: canApprove && approveNextStart,
          parts: parts.map((part) => ({
            ...part,
            goodCount: Number(part.goodCount),
            rejectedCount: Number(part.rejectedCount),
          })),
        }),
      )}
    >
      <DialogContent>
        <Stack spacing={2} sx={{pt: 1}}>
          <Typography>
            {run.plateName} · {run.printerName}
          </Typography>
          {error && <Alert severity="error">{error}</Alert>}
          {canApprove && (
            <FormControlLabel
              control={
                <Checkbox
                  checked={approveNextStart}
                  onChange={(_, checked) => setApproveNextStart(checked)}
                  disabled={busy}
                />
              }
              label="Стол и материал готовы к следующей печати"
            />
          )}
          {!manual ? (
            <Stack spacing={0.5}>
              <Typography>Все детали годные?</Typography>
              {run.expectedOutputs.map((part) => (
                <Typography key={part.partId} variant="body2" color="text.secondary">
                  {part.partName} × {part.quantity}
                </Typography>
              ))}
            </Stack>
          ) : (
            run.expectedOutputs.map((part, index) => (
              <Stack key={part.partId} spacing={1}>
                <Typography variant="body2">
                  {part.partName} · план {part.quantity}
                </Typography>
                <Stack direction="row" spacing={1}>
                  <FormTextField
                    control={form.control}
                    name={`parts.${index}.goodCount`}
                    label="Годные"
                    rules={quantityRules}
                    slotProps={{htmlInput: {inputMode: "numeric"}}}
                    disabled={busy}
                    fullWidth
                  />
                  <FormTextField
                    control={form.control}
                    name={`parts.${index}.rejectedCount`}
                    label="Брак"
                    rules={quantityRules}
                    slotProps={{htmlInput: {inputMode: "numeric"}}}
                    disabled={busy}
                    fullWidth
                  />
                </Stack>
              </Stack>
            ))
          )}
        </Stack>
      </DialogContent>
      <DialogActions sx={{flexWrap: "wrap"}}>
        <Button onClick={onClose} disabled={busy}>
          Закрыть
        </Button>
        {manual ? (
          <Button type="submit" variant="contained" loading={busy}>
            {releaseBed ? "Освободить стол и сохранить результат" : "Подтвердить выход"}
          </Button>
        ) : (
          <>
            <Button onClick={() => setManual(true)} disabled={busy}>
              Нет, указать выход
            </Button>
            <Button
              variant="contained"
              onClick={() =>
                onSave({
                  allGood: true,
                  releaseBed,
                  approveNextStart: canApprove && approveNextStart,
                  parts: [],
                })
              }
              loading={busy}
            >
              {releaseBed ? "Освободить стол и принять" : "Да, все годные"}
            </Button>
          </>
        )}
      </DialogActions>
    </Box>
  );
}
