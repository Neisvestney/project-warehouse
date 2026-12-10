import {useEffect, useState} from "react";
import {useParams} from "react-router";
import {Alert, Button, IconButton, Paper, Stack, Typography} from "@mui/material";
import AddIcon from "@mui/icons-material/Add";
import DeleteIcon from "@mui/icons-material/Delete";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {useFieldArray, useForm, type Control} from "react-hook-form";
import {
  warehousesGetWorkScheduleOptions,
  warehousesUpdateWorkScheduleMutation,
} from "@/api/@tanstack/react-query.gen";
import type {WarehouseWorkSchedule, WarehouseWorkScheduleDto} from "@/api/types.gen";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import NotFound from "@/components/NotFound";
import PageGenericHeader from "@/components/PageGenericHeader";
import PageLoader from "@/components/PageLoader";
import PageTitle from "@/components/PageTitle";
import QueryError from "@/components/QueryError";
import {FormTextField} from "@/components/form/FormTextField";
import {useHasWarehousePermission} from "@/hooks/usePermission";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";
import {isAppProblemDetails, isNotFoundError} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";

const weekdays = [
  "Понедельник",
  "Вторник",
  "Среда",
  "Четверг",
  "Пятница",
  "Суббота",
  "Воскресенье",
];
const title = "Рабочий график склада";
const timePattern = /^(?:[01][0-9]|2[0-3]):[0-5][0-9]$/;
const emptySchedule: WarehouseWorkSchedule = {
  week: weekdays.map(() => ({intervals: []})),
  exceptions: [],
};

interface WorkIntervalsProps {
  control: Control<WarehouseWorkSchedule>;
  name: `week.${number}.intervals` | `exceptions.${number}.intervals`;
  disabled: boolean;
  canEdit: boolean;
}

function WorkIntervals({control, name, disabled, canEdit}: WorkIntervalsProps) {
  const {fields, append, remove} = useFieldArray({control, name});

  return (
    <Stack spacing={1.5}>
      {fields.length === 0 && <Typography color="text.secondary">Выходной</Typography>}
      {fields.map((field, index) => (
        <Stack key={field.id} direction="row" spacing={1} sx={{alignItems: "flex-start"}}>
          <FormTextField
            control={control}
            name={`${name}.${index}.start`}
            label="Начало"
            placeholder="09:00"
            size="small"
            disabled={disabled}
            sx={{maxWidth: 140}}
            rules={{validate: (value) => timePattern.test(String(value)) || "Введите ЧЧ:ММ"}}
          />
          <FormTextField
            control={control}
            name={`${name}.${index}.end`}
            label="Конец"
            placeholder="18:00"
            size="small"
            disabled={disabled}
            sx={{maxWidth: 140}}
            rules={{
              validate: (value, values) => {
                if (typeof value !== "string" || (!timePattern.test(value) && value !== "24:00"))
                  return "Введите ЧЧ:ММ";
                const [section, day] = name.split(".") as ["week" | "exceptions", string];
                const intervals = values[section][Number(day)].intervals;
                const {start} = intervals[index];
                if (timePattern.test(start) && value <= start)
                  return "Конец должен быть позже начала";
                return (
                  intervals.every(
                    (other, i) => i === index || other.start >= value || other.end <= start,
                  ) || "Интервалы пересекаются"
                );
              },
            }}
          />
          {canEdit && (
            <IconButton
              aria-label={`Удалить интервал ${index + 1}`}
              disabled={disabled}
              onClick={() => remove(index)}
            >
              <DeleteIcon />
            </IconButton>
          )}
        </Stack>
      ))}
      {canEdit && (
        <Button
          startIcon={<AddIcon />}
          disabled={disabled}
          onClick={() => append({start: "", end: ""})}
          sx={{alignSelf: "flex-start"}}
        >
          Добавить интервал
        </Button>
      )}
    </Stack>
  );
}

function ScheduleForm({
  warehouse,
  canEdit,
  isFetching,
}: {
  warehouse: WarehouseWorkScheduleDto;
  canEdit: boolean;
  isFetching: boolean;
}) {
  const schedule = warehouse.workSchedule ?? emptySchedule;
  const form = useForm<WarehouseWorkSchedule>({defaultValues: schedule});
  const {
    reset,
    formState: {defaultValues, isDirty, errors},
  } = form;
  const isStale = JSON.stringify(defaultValues) !== JSON.stringify(schedule);
  useEffect(() => {
    if (isStale && !isDirty) reset(schedule);
  }, [isDirty, isStale, reset, schedule]);
  const {setApiError} = useRhfApiErrors(form);
  const {fields, append, remove} = useFieldArray({control: form.control, name: "exceptions"});
  const queryClient = useQueryClient();
  const [saved, setSaved] = useState(false);
  const path = {id: warehouse.id};
  const save = useMutation({
    ...warehousesUpdateWorkScheduleMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (updated) => {
      if (updated.workSchedule) form.reset(updated.workSchedule);
      queryClient.setQueryData(warehousesGetWorkScheduleOptions({path}).queryKey, updated);
      void queryClient.invalidateQueries({queryKey: byOperation("warehousesGetById", {path})});
      setSaved(true);
    },
    onError: setApiError,
  });
  const disabled = !canEdit || save.isPending;
  const canSave = !isStale && !isFetching && (isDirty || !warehouse.workSchedule);

  return (
    <Stack
      component="form"
      spacing={2}
      noValidate
      onSubmit={form.handleSubmit((body) => {
        if (!disabled && canSave) save.mutate({path, body});
      })}
    >
      <Typography color="text.secondary">Часовой пояс: {warehouse.timeZoneId}</Typography>
      {!warehouse.workSchedule && <Alert severity="info">График пока не настроен.</Alert>}
      {isStale && isDirty && (
        <Alert
          severity="warning"
          action={
            <Button color="inherit" onClick={() => reset(schedule)}>
              Загрузить график
            </Button>
          }
        >
          График изменился. При загрузке сохранённого графика ваши правки сбросятся.
        </Alert>
      )}
      <Paper sx={{p: {xs: 2, sm: 3}}}>
        <Stack spacing={2}>
          <Typography variant="h6" component="h2">
            Обычная неделя
          </Typography>
          {weekdays.map((day, index) => (
            <Stack key={day} spacing={1} sx={{borderTop: 1, borderColor: "divider", pt: 2}}>
              <Typography component="h3" variant="subtitle1">
                {day}
              </Typography>
              <WorkIntervals
                control={form.control}
                name={`week.${index}.intervals`}
                disabled={disabled}
                canEdit={canEdit}
              />
            </Stack>
          ))}
        </Stack>
      </Paper>
      <Paper sx={{p: {xs: 2, sm: 3}}}>
        <Stack spacing={2}>
          <Typography variant="h6" component="h2">
            Исключения по датам
          </Typography>
          <Typography color="text.secondary">
            Исключение заменяет график на эту дату. Оставьте дату без интервалов, чтобы сделать её
            выходным.
          </Typography>
          {fields.map((field, index) => (
            <Stack key={field.id} spacing={1.5} sx={{borderTop: 1, borderColor: "divider", pt: 2}}>
              <Stack direction="row" spacing={1} sx={{alignItems: "flex-start"}}>
                <FormTextField
                  control={form.control}
                  name={`exceptions.${index}.date`}
                  label="Дата"
                  type="date"
                  size="small"
                  disabled={disabled}
                  slotProps={{inputLabel: {shrink: true}}}
                  rules={{
                    required: "Укажите дату",
                    validate: (value, values) =>
                      values.exceptions.every((day, i) => i === index || day.date !== value) ||
                      "На эту дату уже есть исключение",
                  }}
                />
                {canEdit && (
                  <IconButton
                    aria-label={`Удалить исключение ${index + 1}`}
                    disabled={disabled}
                    onClick={() => remove(index)}
                  >
                    <DeleteIcon />
                  </IconButton>
                )}
              </Stack>
              <WorkIntervals
                key={index}
                control={form.control}
                name={`exceptions.${index}.intervals`}
                disabled={disabled}
                canEdit={canEdit}
              />
            </Stack>
          ))}
          {canEdit && (
            <Button
              startIcon={<AddIcon />}
              disabled={disabled}
              onClick={() =>
                append({date: "", intervals: []}, {focusName: `exceptions.${fields.length}.date`})
              }
              sx={{alignSelf: "flex-start"}}
            >
              Добавить дату
            </Button>
          )}
        </Stack>
      </Paper>
      {errors.root?.message && <Alert severity="error">{errors.root.message}</Alert>}
      {saved && !isDirty && <Alert severity="success">График сохранён.</Alert>}
      {canEdit && (
        <Button
          type="submit"
          variant="contained"
          loading={save.isPending}
          disabled={!canSave}
          sx={{alignSelf: "flex-start"}}
        >
          Сохранить
        </Button>
      )}
    </Stack>
  );
}

export default function WarehouseWorkSchedulePage() {
  const {id} = useParams<{id: string}>();
  const query = useQuery({
    ...warehousesGetWorkScheduleOptions({path: {id: id!}}),
    meta: {suppressGlobalError: true},
  });
  const warehouse = query.data;
  const canEdit = useHasWarehousePermission(
    "warehouses.edit",
    "warehouses.edit_assigned",
    warehouse?.id,
  );

  if (query.isLoading) return <PageLoader inline />;
  if (isNotFoundError(query.error)) return <NotFound />;
  if (isAppProblemDetails(query.error) && query.error.status === 403)
    return <QueryError error={query.error} />;
  if (!warehouse) {
    if (query.error) return <QueryError error={query.error} />;
    return <NotFound />;
  }

  return (
    <Stack spacing={2}>
      <PageTitle title={title} />
      <AppBreadcrumbs
        path={[
          {name: "Склады", link: "/storage/warehouses"},
          {name: warehouse.name, link: `/storage/warehouses/${warehouse.id}`},
          {name: "Рабочий график"},
        ]}
      />
      <PageGenericHeader title={title} />
      <ScheduleForm
        key={warehouse.id}
        warehouse={warehouse}
        canEdit={canEdit}
        isFetching={query.isFetching}
      />
    </Stack>
  );
}
