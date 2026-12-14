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
import {Controller, useForm, useWatch} from "react-hook-form";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {
  printersCreateMutation,
  printersGetWarehousesOptions,
  printersUpdateMutation,
} from "@/api/@tanstack/react-query.gen";
import type {PrinterDto, SavePrinterRequest} from "@/api/types.gen";
import {FormTextField} from "@/components/form/FormTextField";
import {printerTypeLabels} from "@/features/printPlanning/printerTypes";
import {useBackClosable} from "@/hooks/useBackClosable";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";
import {byOperation} from "@/utils/queryKeys";

export interface PrinterFormTarget {
  printer: PrinterDto | null;
  warehouseId: string | null;
}

interface PrinterDialogProps {
  target: PrinterFormTarget | null;
  onClose: () => void;
}

function PrinterDialog({target, onClose}: PrinterDialogProps) {
  const [shown, release] = useRetainedValue(target);
  const queryClient = useQueryClient();
  const onSuccess = () => {
    void queryClient.invalidateQueries({queryKey: byOperation("printersGetAll")});
    void queryClient.invalidateQueries({queryKey: byOperation("printersGetById")});
    void queryClient.invalidateQueries({queryKey: byOperation("printersGetStatuses")});
    onClose();
  };
  const create = useMutation({
    ...printersCreateMutation(),
    meta: {suppressGlobalError: true},
    onSuccess,
  });
  const update = useMutation({
    ...printersUpdateMutation(),
    meta: {suppressGlobalError: true},
    onSuccess,
  });
  const pending = create.isPending || update.isPending;
  useBackClosable(Boolean(target), onClose, {blockBack: pending});

  return (
    <Dialog
      open={Boolean(target)}
      onClose={pending ? undefined : onClose}
      slotProps={{
        transition: {onExited: release},
        paper: {sx: {pointerEvents: target ? undefined : "none"}},
      }}
      maxWidth="xs"
      fullWidth
    >
      {shown && (
        <PrinterForm
          key={shown.printer?.id ?? "new"}
          target={shown}
          pending={pending}
          onCancel={onClose}
          onSave={(body, onError) => {
            if (shown.printer) {
              update.mutate({path: {id: shown.printer.id}, body}, {onError});
            } else {
              create.mutate({body}, {onError});
            }
          }}
        />
      )}
    </Dialog>
  );
}

interface PrinterFormProps {
  target: PrinterFormTarget;
  pending: boolean;
  onCancel: () => void;
  onSave: (body: SavePrinterRequest, onError: (error: unknown) => void) => void;
}

function PrinterForm({target, pending, onCancel, onSave}: PrinterFormProps) {
  const warehouses = useQuery(printersGetWarehousesOptions({query: {forEdit: true}}));
  const {printer} = target;
  const defaultWarehouseId =
    warehouses.data?.find((warehouse) => warehouse.id === target.warehouseId)?.id ??
    (warehouses.data?.length === 1 ? warehouses.data[0].id : "");

  if (warehouses.isPending) {
    return <DialogTitle>Загрузка складов…</DialogTitle>;
  }
  if (warehouses.isError || !warehouses.data?.length) {
    return (
      <>
        <DialogTitle>Склад принтера</DialogTitle>
        <DialogContent>
          <Alert severity={warehouses.isError ? "error" : "info"}>
            {warehouses.isError
              ? "Не удалось загрузить склады"
              : "Нет складов, доступных для управления печатью"}
          </Alert>
        </DialogContent>
        <DialogActions>
          <Button onClick={onCancel}>Закрыть</Button>
        </DialogActions>
      </>
    );
  }

  return (
    <PrinterFields
      deviceName={Boolean(printer?.serialNumber)}
      defaultValues={{
        warehouseId: defaultWarehouseId,
        name: printer?.name ?? "",
        type: printer?.type ?? "unmanaged",
        model: printer?.type === "unmanaged" ? (printer.model ?? "") : "",
        isActive: printer?.isActive ?? true,
        preparationMinutes: printer?.preparationMinutes?.toString() ?? "",
      }}
      warehouses={warehouses.data}
      title={printer ? "Редактировать принтер" : "Добавить принтер"}
      pending={pending}
      onCancel={onCancel}
      onSave={onSave}
    />
  );
}

interface PrinterFieldsProps extends Omit<PrinterFormProps, "target"> {
  defaultValues: Omit<SavePrinterRequest, "preparationMinutes"> & {preparationMinutes: string};
  deviceName: boolean;
  warehouses: {id: string; name: string}[];
  title: string;
}

function PrinterFields({
  defaultValues,
  warehouses,
  title,
  deviceName,
  pending,
  onCancel,
  onSave,
}: PrinterFieldsProps) {
  const form = useForm({defaultValues});
  const {control, handleSubmit, formState} = form;
  const type = useWatch({control, name: "type"});
  const {setApiError} = useRhfApiErrors(form);

  return (
    <form
      onSubmit={handleSubmit((body) =>
        onSave(
          {
            ...body,
            name: body.name.trim(),
            model: body.type === "unmanaged" ? body.model : null,
            preparationMinutes:
              body.preparationMinutes === "" ? null : Number(body.preparationMinutes),
          },
          setApiError,
        ),
      )}
    >
      <DialogTitle>{title}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{mt: 1}}>
          {formState.errors.root && <Alert severity="error">{formState.errors.root.message}</Alert>}
          <FormTextField
            control={control}
            name="name"
            label="Название"
            autoFocus
            disabled={pending || deviceName}
            helperText={deviceName ? "Название синхронизируется с принтера" : undefined}
            rules={{
              validate: (value) =>
                (typeof value === "string" && value.trim().length > 0) || "Укажите название",
              maxLength: {value: 100, message: "Не больше 100 символов"},
            }}
          />
          <FormTextField
            control={control}
            name="type"
            label="Тип принтера"
            select
            disabled={pending}
            rules={{required: "Выберите тип принтера"}}
          >
            {Object.entries(printerTypeLabels).map(([type, label]) => (
              <MenuItem key={type} value={type}>
                {label}
              </MenuItem>
            ))}
          </FormTextField>
          {type === "unmanaged" && (
            <FormTextField
              control={control}
              name="model"
              label="Модель"
              disabled={pending}
              rules={{maxLength: {value: 100, message: "Не больше 100 символов"}}}
            />
          )}
          <FormTextField
            control={control}
            name="warehouseId"
            label="Склад"
            select
            disabled={pending}
            rules={{required: "Выберите склад"}}
          >
            {warehouses.map((warehouse) => (
              <MenuItem key={warehouse.id} value={warehouse.id}>
                {warehouse.name}
              </MenuItem>
            ))}
          </FormTextField>
          <FormTextField
            control={control}
            name="preparationMinutes"
            label="Подготовка, мин"
            type="number"
            disabled={pending}
            helperText="Пустое поле использует настройку склада"
            slotProps={{htmlInput: {min: 0, max: 1440, step: 1}}}
            rules={{
              validate: (value) => {
                const minutes = Number(value);
                return (
                  (Number.isInteger(minutes) && minutes >= 0 && minutes <= 1440) ||
                  "Укажите целое число от 0 до 1440"
                );
              },
            }}
          />
          <Controller
            control={control}
            name="isActive"
            render={({field}) => (
              <FormControlLabel
                label="Принтер активен"
                control={
                  <Switch
                    checked={field.value}
                    onChange={(_, checked) => field.onChange(checked)}
                    disabled={pending}
                  />
                }
              />
            )}
          />
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onCancel} disabled={pending}>
          Отмена
        </Button>
        <Button type="submit" variant="contained" loading={pending}>
          Сохранить
        </Button>
      </DialogActions>
    </form>
  );
}

export default PrinterDialog;
