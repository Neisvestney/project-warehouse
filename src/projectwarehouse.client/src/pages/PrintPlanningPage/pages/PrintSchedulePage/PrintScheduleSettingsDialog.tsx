import {
  Alert,
  Button,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  FormControlLabel,
  MenuItem,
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
import {profiles} from "./printShiftProfiles";

const numberFields = [
  ["operatorCount", "Количество операторов в смене", 1, 100],
  ["walkMinutes", "Подход к принтерам, мин", 0, 1440],
  ["reserveMinutes", "Резерв до конца смены, мин", 0, 1440],
  ["removalMinutes", "Обслуживание одного стола, мин", 0, 1440],
  ["preparationMinutes", "Подготовка принтера после запуска, мин", 0, 1440],
  ["betweenRunsMinutes", "Пауза после обслуживания стола, мин", 0, 1440],
  ["shiftStartOffsetMinutes", "Отступ от начала смены, мин", 0, 1440],
  ["shiftEndOffsetMinutes", "Отступ до конца смены, мин", 0, 1440],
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
      operatorCount: String(settings.operatorCount ?? 1),
      walkMinutes: String(settings.walkMinutes ?? 5),
      reserveMinutes: String(settings.reserveMinutes ?? 15),
      defaultProfile: settings.defaultProfile ?? "normal",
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
            operatorCount: Number(value.operatorCount),
            walkMinutes: Number(value.walkMinutes),
            reserveMinutes: Number(value.reserveMinutes),
            defaultProfile: value.defaultProfile,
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
          <FormTextField
            control={form.control}
            name="defaultProfile"
            label="Профиль новых смен"
            select
            disabled={busy}
          >
            {Object.entries(profiles).map(([key, label]) => (
              <MenuItem key={key} value={key}>
                {label}
              </MenuItem>
            ))}
          </FormTextField>
          {numberFields.map(([name, label, min, max]) => (
            <FormTextField
              key={name}
              control={form.control}
              name={name}
              label={label}
              type="number"
              disabled={busy}
              helperText={
                name === "removalMinutes"
                  ? "Снять детали, очистить стол, сменить катушку и запустить печать"
                  : name === "betweenRunsMinutes"
                    ? "Ожидание перед запуском. В это время оператор может обслужить другой стол."
                    : undefined
              }
              slotProps={{htmlInput: {min, max, step: 1}}}
              rules={{
                required: "Заполните поле",
                validate: (value) => {
                  const minutes = Number(value);
                  return (
                    (Number.isInteger(minutes) && minutes >= min && minutes <= max) ||
                    `Укажите целое число от ${min} до ${max}`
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
