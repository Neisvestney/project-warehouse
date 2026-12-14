import {Alert, Button, MenuItem, Stack} from "@mui/material";
import {useForm} from "react-hook-form";
import type {PrintDemandPriority, SavePrintDemandRequest} from "@/api/types.gen";
import {FormTextField} from "@/components/form/FormTextField";
import {isPrintQuantity} from "@/features/printPlanning/quantity";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";

type Values = {quantity: string; dueDate: string; priority: PrintDemandPriority};

interface PrintDemandFormProps {
  initial: {quantity?: number | null; dueDate: string; priority?: PrintDemandPriority};
  submit: (request: SavePrintDemandRequest) => Promise<unknown>;
  busy: boolean;
  onCancel: () => void;
  submitLabel?: string;
}

export default function PrintDemandForm({
  initial,
  submit,
  busy,
  onCancel,
  submitLabel = "Сохранить",
}: PrintDemandFormProps) {
  const form = useForm<Values>({
    defaultValues: {
      quantity: initial.quantity == null ? "" : String(initial.quantity),
      dueDate: initial.dueDate,
      priority: initial.priority ?? "normal",
    },
  });
  const {setApiError} = useRhfApiErrors(form);
  const errors = form.formState.errors;
  const message =
    errors.root?.message ?? form.getFieldState("catalogItemId" as keyof Values).error?.message;

  return (
    <Stack
      component="form"
      spacing={2}
      onSubmit={form.handleSubmit(async ({quantity, dueDate, priority}) => {
        try {
          await submit({quantity: Number(quantity), dueDate, priority});
        } catch (error) {
          setApiError(error);
        }
      })}
    >
      {message && <Alert severity="error">{message}</Alert>}
      <FormTextField
        control={form.control}
        name="quantity"
        label="Количество товара"
        type="number"
        disabled={busy}
        slotProps={{htmlInput: {min: 1, step: 1}}}
        rules={{
          validate: (value) => isPrintQuantity(String(value), 1) || "Введите целое число от 1",
        }}
      />
      <FormTextField
        control={form.control}
        name="dueDate"
        label="Дата доступности"
        type="date"
        disabled={busy}
        slotProps={{inputLabel: {shrink: true}}}
        rules={{required: "Укажите дату"}}
      />
      <FormTextField
        control={form.control}
        name="priority"
        label="Приоритет"
        select
        disabled={busy}
      >
        <MenuItem value="normal">Обычный</MenuItem>
        <MenuItem value="urgent">Срочный</MenuItem>
      </FormTextField>
      <Stack direction="row" sx={{gap: 1, flexWrap: "wrap", justifyContent: "flex-end"}}>
        <Button onClick={onCancel} disabled={busy}>
          Отмена
        </Button>
        <Button type="submit" variant="contained" disabled={busy}>
          {submitLabel}
        </Button>
      </Stack>
    </Stack>
  );
}
