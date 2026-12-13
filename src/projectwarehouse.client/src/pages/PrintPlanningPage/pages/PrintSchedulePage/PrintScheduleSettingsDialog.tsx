import {
  Alert,
  Button,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  FormControlLabel,
  Stack,
  Switch,
} from "@mui/material";
import {useMutation} from "@tanstack/react-query";
import {Controller, useForm} from "react-hook-form";
import {printSchedulesUpdateSettingsMutation} from "@/api/@tanstack/react-query.gen";
import type {WarehousePrintSettings} from "@/api/types.gen";
import {FormTextField} from "@/components/form/FormTextField";
import {useBackClosable} from "@/hooks/useBackClosable";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";

const minuteFields = [
  ["preparationMinutes", "Подготовка по умолчанию, мин"],
  ["shiftStartOffsetMinutes", "Отступ от начала смены, мин"],
  ["shiftEndOffsetMinutes", "Отступ до конца смены, мин"],
  ["betweenRunsMinutes", "Пауза после освобождения стола, мин"],
  ["removalMinutes", "Снятие и очистка стола, мин"],
] as const;

type Props = {
  warehouseId: string;
  settings: WarehousePrintSettings | null;
  onClose: () => void;
  onSaved: () => void;
};

export default function PrintScheduleSettingsDialog({
  warehouseId,
  settings,
  onClose,
  onSaved,
}: Props) {
  const [shown, release] = useRetainedValue(settings);
  const save = useMutation({
    ...printSchedulesUpdateSettingsMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: onSaved,
  });
  useBackClosable(Boolean(settings), onClose, {blockBack: save.isPending});

  return (
    <Dialog
      open={Boolean(settings)}
      onClose={save.isPending ? undefined : onClose}
      maxWidth="xs"
      fullWidth
      slotProps={{
        transition: {onExited: release},
        paper: {sx: {pointerEvents: settings ? undefined : "none"}},
      }}
    >
      {shown && (
        <SettingsForm
          settings={shown}
          busy={save.isPending}
          onClose={onClose}
          onSave={(body, onError) => save.mutate({path: {warehouseId}, body}, {onError})}
        />
      )}
    </Dialog>
  );
}

function SettingsForm({
  settings,
  busy,
  onClose,
  onSave,
}: {
  settings: WarehousePrintSettings;
  busy: boolean;
  onClose: () => void;
  onSave: (body: WarehousePrintSettings, onError: (error: unknown) => void) => void;
}) {
  const form = useForm({
    defaultValues: {
      preparationMinutes: String(settings.preparationMinutes),
      shiftStartOffsetMinutes: String(settings.shiftStartOffsetMinutes),
      shiftEndOffsetMinutes: String(settings.shiftEndOffsetMinutes),
      betweenRunsMinutes: String(settings.betweenRunsMinutes),
      removalMinutes: String(settings.removalMinutes),
      allowUnattendedPrinting: settings.allowUnattendedPrinting,
    },
  });
  const {setApiError} = useRhfApiErrors(form);

  return (
    <form
      onSubmit={form.handleSubmit((value) =>
        onSave(
          {
            preparationMinutes: Number(value.preparationMinutes),
            shiftStartOffsetMinutes: Number(value.shiftStartOffsetMinutes),
            shiftEndOffsetMinutes: Number(value.shiftEndOffsetMinutes),
            betweenRunsMinutes: Number(value.betweenRunsMinutes),
            removalMinutes: Number(value.removalMinutes),
            allowUnattendedPrinting: value.allowUnattendedPrinting,
          },
          setApiError,
        ),
      )}
    >
      <DialogTitle>Настройки 3D-печати склада</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{pt: 1}}>
          {form.formState.errors.root && (
            <Alert severity="error">{form.formState.errors.root.message}</Alert>
          )}
          {minuteFields.map(([name, label]) => (
            <FormTextField
              key={name}
              control={form.control}
              name={name}
              label={label}
              type="number"
              disabled={busy}
              slotProps={{htmlInput: {min: 0, max: 1440, step: 1}}}
              rules={{
                required: "Укажите время",
                validate: (value) => {
                  const minutes = Number(value);
                  return (
                    (Number.isInteger(minutes) && minutes >= 0 && minutes <= 1440) ||
                    "Укажите целое число от 0 до 1440"
                  );
                },
              }}
            />
          ))}
          <Controller
            name="allowUnattendedPrinting"
            control={form.control}
            render={({field}) => (
              <FormControlLabel
                label="Разрешить печать вне окна обслуживания"
                control={
                  <Switch
                    checked={field.value}
                    onChange={(_, checked) => field.onChange(checked)}
                    disabled={busy}
                  />
                }
              />
            )}
          />
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={busy}>
          Отмена
        </Button>
        <Button type="submit" variant="contained" loading={busy}>
          Сохранить
        </Button>
      </DialogActions>
    </form>
  );
}
