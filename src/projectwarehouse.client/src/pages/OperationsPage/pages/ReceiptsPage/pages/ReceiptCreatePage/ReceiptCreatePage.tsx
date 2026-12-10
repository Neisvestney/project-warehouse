import {
  Alert,
  Box,
  Button,
  CircularProgress,
  FormControlLabel,
  MenuItem,
  Paper,
  Select,
  Stack,
  Switch,
  Typography,
} from "@mui/material";
import {Controller, useForm} from "react-hook-form";
import {useMutation} from "@tanstack/react-query";
import {useNavigate} from "react-router";
import {receiptsCreateMutation} from "@/api/@tanstack/react-query.gen";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";
import {FormTextField} from "@/components/form/FormTextField";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import PageTitle from "@/components/PageTitle.tsx";
import PageGenericHeader from "@/components/PageGenericHeader";
import WarehousesSelect from "@/components/WarehousesSelect";
import {RECEIPT_REASON_LABELS} from "@/components/receipts/receiptUtils";
import type {ReceiptReason} from "@/api/types.gen";

type CreateFormValues = {
  name: string;
  reason: ReceiptReason;
  warehouseId: string | null;
  notes: string;
  plannedDeliveryDate: string;
  startProcessing: boolean;
};

const ALL_REASONS: ReceiptReason[] = ["newGoods", "return", "other"];

function ReceiptCreatePage() {
  const navigate = useNavigate();

  const form = useForm<CreateFormValues>({
    defaultValues: {
      name: "",
      reason: "newGoods",
      warehouseId: null,
      notes: "",
      plannedDeliveryDate: "",
      startProcessing: false,
    },
  });
  const {setApiError} = useRhfApiErrors(form);

  const mutation = useMutation({
    ...receiptsCreateMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (data) => navigate(`/operations/receipts/${data.id}`),
    onError: setApiError,
  });

  const onSubmit = form.handleSubmit((values) => {
    if (!values.warehouseId) return;
    mutation.mutate({
      body: {
        name: values.name || null,
        reason: values.reason,
        warehouseId: values.warehouseId,
        notes: values.notes || null,
        plannedDeliveryDate: values.plannedDeliveryDate || null,
        startProcessing: values.startProcessing,
      },
    });
  });

  return (
    <Stack spacing={2}>
      <PageTitle title="Новая приемка" />
      <AppBreadcrumbs
        path={[{name: "Приемки", link: "/operations/receipts"}, {name: "Новая приемка"}]}
      />
      <PageGenericHeader title="Новая приемка" />
      <Paper>
        <Box component="form" onSubmit={onSubmit} sx={{p: 3}}>
          <Stack spacing={2.5}>
            <FormTextField
              control={form.control}
              name="name"
              label="Название"
              disabled={mutation.isPending}
              fullWidth
              autoFocus
            />
            <Controller
              control={form.control}
              name="reason"
              render={({field}) => (
                <Stack spacing={0.5}>
                  <Typography variant="body2" color="text.secondary">
                    Причина поступления
                  </Typography>
                  <Select {...field} size="small" fullWidth disabled={mutation.isPending}>
                    {ALL_REASONS.map((r) => (
                      <MenuItem key={r} value={r}>
                        {RECEIPT_REASON_LABELS[r]}
                      </MenuItem>
                    ))}
                  </Select>
                </Stack>
              )}
            />
            <Controller
              control={form.control}
              name="warehouseId"
              rules={{required: "Обязательное поле"}}
              render={({field, fieldState}) => (
                <WarehousesSelect
                  value={field.value}
                  onChange={field.onChange}
                  canAutoSelect
                  disabled={mutation.isPending}
                  textFieldProps={{
                    label: "Склад",
                    error: !!fieldState.error,
                    helperText: fieldState.error?.message,
                  }}
                  fullWidth
                />
              )}
            />
            <FormTextField
              control={form.control}
              name="plannedDeliveryDate"
              label="Планируемая дата поставки"
              type="date"
              disabled={mutation.isPending}
              fullWidth
              slotProps={{inputLabel: {shrink: true}}}
            />
            <FormTextField
              control={form.control}
              name="notes"
              label="Примечания"
              multiline
              rows={3}
              disabled={mutation.isPending}
              fullWidth
            />
            <Controller
              control={form.control}
              name="startProcessing"
              render={({field}) => (
                <FormControlLabel
                  label="Без планового количества"
                  disabled={mutation.isPending}
                  control={
                    <Switch
                      checked={field.value}
                      onChange={(event) => field.onChange(event.target.checked)}
                      onBlur={field.onBlur}
                      name={field.name}
                      slotProps={{input: {ref: field.ref}}}
                    />
                  }
                />
              )}
            />
            {form.formState.errors.root && (
              <Alert severity="error">{form.formState.errors.root.message}</Alert>
            )}
            <Stack direction="row" spacing={1} sx={{justifyContent: "flex-end"}}>
              <Button
                onClick={() => navigate("/operations/receipts")}
                disabled={mutation.isPending}
              >
                Отмена
              </Button>
              <Button type="submit" variant="contained" disabled={mutation.isPending}>
                {mutation.isPending ? <CircularProgress size={22} color="inherit" /> : "Создать"}
              </Button>
            </Stack>
          </Stack>
        </Box>
      </Paper>
    </Stack>
  );
}

export default ReceiptCreatePage;
