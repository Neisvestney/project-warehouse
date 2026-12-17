import {
  Accordion,
  AccordionDetails,
  AccordionSummary,
  Alert,
  Button,
  LinearProgress,
  MenuItem,
  Stack,
  TextField,
  Typography,
} from "@mui/material";
import ExpandMoreIcon from "@mui/icons-material/ExpandMore";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {useState, type ReactNode} from "react";
import {
  printSchedulesGetShiftOptions,
  printSchedulesApplyShiftProfileMutation,
  printSchedulesPreviewShiftProfileMutation,
} from "@/api/@tanstack/react-query.gen";
import type {
  PrintScheduleBoard,
  PrintShiftPlanSummary,
  PrintShiftProfile,
  PrintShiftQuantity,
} from "@/api/types.gen";
import {extractErrorMessage, isAppProblemDetails} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";
import {
  printPlanningManage,
  printPlanningManageAssigned,
} from "@/features/printPlanning/permissions";
import {useHasWarehousePermission} from "@/hooks/usePermission";
import {profiles} from "./printShiftProfiles";
import {scheduleDateTime, warehouseWallTime} from "./scheduleTime";

const reasons: Record<string, string> = {
  ProfileChange: "Изменение загрузки",
  Recovery: "Восстановление плана",
  InitialPlan: "Открытие смены",
  Recalculate: "Пересчёт",
};

function quantities(items: PrintShiftQuantity[]) {
  return (
    items
      .map(
        (item) =>
          `${item.catalogItemName ?? "Товар " + item.catalogItemId.slice(0, 8)} — ${item.quantity}`,
      )
      .join(", ") || "нет"
  );
}

export default function PrintShiftSummaryContent({
  warehouseId,
  board,
  children,
}: {
  warehouseId: string;
  board: PrintScheduleBoard;
  children: ReactNode;
}) {
  const localDate = (at: string) => warehouseWallTime(new Date(at), board.timeZoneId).slice(0, 10);
  const today = localDate(board.asOf);
  const next = board.autoPlan?.shiftStartsAt ? localDate(board.autoPlan.shiftStartsAt) : null;
  const [date, setDate] = useState(today);
  const canEdit = useHasWarehousePermission(
    printPlanningManage,
    printPlanningManageAssigned,
    warehouseId,
  );
  const {data, error, isLoading, refetch} = useQuery({
    ...printSchedulesGetShiftOptions({path: {warehouseId, date}}),
    enabled: /^\d{4}-\d{2}-\d{2}$/.test(date),
    retry: false,
    refetchInterval: date === today || date === next ? 20000 : false,
    meta: {suppressGlobalError: true},
  });
  const format = scheduleDateTime(board.timeZoneId);
  const time = (at: string) => format.format(new Date(at));
  return (
    <Stack spacing={2} sx={{pt: 1}}>
      <Stack direction="row" sx={{alignItems: "center", flexWrap: "wrap", gap: 1}}>
        <TextField
          type="date"
          label="Дата смены"
          size="small"
          value={date}
          onChange={(event) => setDate(event.target.value)}
          slotProps={{inputLabel: {shrink: true}}}
        />
        <Button size="small" onClick={() => setDate(today)}>
          Сегодня
        </Button>
        {next && (
          <Button size="small" onClick={() => setDate(next)}>
            Следующая смена
          </Button>
        )}
      </Stack>
      {isLoading && <LinearProgress />}
      {error && (
        <Alert
          severity="error"
          action={
            <Button color="inherit" onClick={() => void refetch()}>
              Повторить
            </Button>
          }
        >
          {extractErrorMessage(error)}
        </Alert>
      )}
      {data && data.date === date && (
        <Stack spacing={1} key={date}>
          <Typography variant="subtitle2">Фактические запуски — {data.actualStarts}</Typography>
          <Typography variant="body2">
            Принято комплектов по товарам — {quantities(data.accepted)}
          </Typography>
          {!data.current && (
            <Alert severity="info">На эту дату нет сохранённого плана смены.</Alert>
          )}
          {data.current && (
            <ShiftPlans
              key={`${date === next}-${data.revision}-${data.current.savedAt}`}
              board={board}
              warehouseId={warehouseId}
              date={date}
              current={data.current}
              revision={data.revision}
              upcoming={date === next}
              editable={
                canEdit &&
                (date === next ||
                  (date === today && Date.parse(board.asOf) < Date.parse(data.current.period.end)))
              }
            />
          )}
          {data.initial ? (
            <Accordion disableGutters>
              <AccordionSummary expandIcon={<ExpandMoreIcon />}>Исходный план</AccordionSummary>
              <AccordionDetails>
                <Plan board={board} plan={data.initial} title="На начало смены" />
              </AccordionDetails>
            </Accordion>
          ) : (
            data.revision > 0 && <Alert severity="info">Исходный план смены не зафиксирован.</Alert>
          )}
          {data.history.length > 0 && (
            <Accordion disableGutters>
              <AccordionSummary expandIcon={<ExpandMoreIcon />}>
                История плана ({data.history.length})
              </AccordionSummary>
              <AccordionDetails>
                <Stack spacing={1}>
                  {data.history.map((entry) => (
                    <Typography key={entry.revision} variant="body2">
                      № {entry.revision} · {time(entry.createdAt)} ·{" "}
                      {reasons[entry.reason] ?? "Изменение плана"} · {profiles[entry.profile]}
                    </Typography>
                  ))}
                </Stack>
              </AccordionDetails>
            </Accordion>
          )}
        </Stack>
      )}
      {date === next && children}
    </Stack>
  );
}

function ShiftPlans({
  board,
  warehouseId,
  date,
  current,
  revision,
  upcoming,
  editable,
}: {
  board: PrintScheduleBoard;
  warehouseId: string;
  date: string;
  current: PrintShiftPlanSummary;
  revision: number;
  upcoming: boolean;
  editable: boolean;
}) {
  const client = useQueryClient();
  const path = {warehouseId, date};
  const [profile, setProfile] = useState<PrintShiftProfile | null>(current.profile);
  const preview = useMutation({
    ...printSchedulesPreviewShiftProfileMutation(),
    meta: {suppressGlobalError: true},
  });
  const apply = useMutation({
    ...printSchedulesApplyShiftProfileMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      preview.reset();
      void client.invalidateQueries({
        queryKey: byOperation("printSchedulesGetShift", {path: {warehouseId}}),
      });
      void client.invalidateQueries({
        queryKey: byOperation("printSchedulesGet", {path: {warehouseId}}),
      });
      void client.invalidateQueries({queryKey: byOperation("printDemandsGetPlan")});
      void client.invalidateQueries({queryKey: byOperation("printRunsGetAll")});
    },
    onError: () => {
      preview.reset();
      void client.invalidateQueries({queryKey: byOperation("printSchedulesGetShift", {path})});
    },
  });
  const error = apply.error ?? preview.error;
  const conflict = isAppProblemDetails(error) && error.status === 409;
  const pending = preview.isPending || apply.isPending;
  const proposed = editable && (profile !== null || upcoming) ? preview.data : undefined;
  return (
    <Stack spacing={1.5}>
      {editable && (
        <Stack direction="row" sx={{alignItems: "center", flexWrap: "wrap", gap: 1, pt: 1}}>
          <TextField
            select
            size="small"
            label="Загрузка смены"
            value={profile ?? "default"}
            disabled={pending}
            sx={{minWidth: 200}}
            onChange={(event) => {
              preview.reset();
              apply.reset();
              setProfile(
                event.target.value === "default" ? null : (event.target.value as PrintShiftProfile),
              );
            }}
          >
            {upcoming && <MenuItem value="default">По настройкам склада</MenuItem>}
            {Object.entries(profiles).map(([value, label]) => (
              <MenuItem value={value} key={value}>
                {label}
              </MenuItem>
            ))}
          </TextField>
          <Button
            disabled={pending || (profile === null && !upcoming)}
            loading={preview.isPending}
            onClick={() => {
              apply.reset();
              preview.mutate({path, body: {profile}});
            }}
          >
            Сравнить планы
          </Button>
        </Stack>
      )}
      {error && (
        <Alert severity={conflict ? "warning" : "error"}>
          {conflict
            ? "Данные смены изменились. Сравните планы ещё раз."
            : extractErrorMessage(error)}
        </Alert>
      )}
      {apply.isSuccess && <Alert severity="success">Загрузка смены обновлена.</Alert>}
      <Stack
        direction={{xs: "column", sm: "row"}}
        spacing={2}
        sx={{"& > *": {flex: 1, minWidth: 0}}}
      >
        <Plan
          board={board}
          plan={current}
          title={revision ? `Актуальный план · версия ${revision}` : "Предварительный план"}
        />
        {proposed && <Plan board={board} plan={proposed.plan} title="Предлагаемый план" preview />}
      </Stack>
      {proposed && (
        <>
          <Typography variant="body2">
            Резерв до конца смены — {proposed.reserveMinutes} мин.
          </Typography>
          <Stack direction="row" spacing={1}>
            <Button
              variant="contained"
              loading={apply.isPending}
              onClick={() => apply.mutate({path, body: {profile, token: proposed.token}})}
            >
              Применить
            </Button>
            <Button disabled={pending} onClick={() => preview.reset()}>
              Отмена
            </Button>
          </Stack>
        </>
      )}
    </Stack>
  );
}

function Plan({
  board,
  plan,
  title,
  preview,
}: {
  board: PrintScheduleBoard;
  plan: PrintShiftPlanSummary;
  title: string;
  preview?: boolean;
}) {
  const format = scheduleDateTime(board.timeZoneId);
  const time = (at: string) => format.format(new Date(at));
  const names = new Map(board.printers.map((p) => [p.id, p.name]));
  const events = [...plan.visits, ...plan.pickups].sort(
    (a, b) => Date.parse(a.notifyAt) - Date.parse(b.notifyAt),
  );
  return (
    <Stack spacing={1}>
      <Typography variant="subtitle1">{title}</Typography>
      <Typography variant="body2">
        {time(plan.period.start)} — {time(plan.period.end)} · {profiles[plan.profile]}
      </Typography>
      <Typography variant="caption" color="text.secondary">
        {preview ? "Рассчитан" : "Сохранён"} {time(plan.savedAt)} · {board.timeZoneId}
      </Typography>
      <Typography variant="body2">
        Обходы с запуском — {plan.visits.length} · Отдельные снятия — {plan.pickups.length}
      </Typography>
      <Typography variant="body2">
        План снятия, комплектов — {quantities(plan.removedKits)}
      </Typography>
      <Typography variant="body2">
        Прогноз с ночной печатью — {quantities(plan.projectedKits)}
      </Typography>
      {plan.laborMinutes != null && (
        <Typography variant="body2">
          Трудозатраты — {plan.laborMinutes.toLocaleString("ru-RU")} чел.-мин.
        </Typography>
      )}
      {events.length > 0 && (
        <Accordion disableGutters>
          <AccordionSummary expandIcon={<ExpandMoreIcon />}>
            Обходы и снятия ({events.length})
          </AccordionSummary>
          <AccordionDetails>
            <Stack spacing={1.5}>
              {events.map((event) => (
                <Stack
                  key={
                    event.notifyAt +
                    event.printerIds.join(",") +
                    ("arrivalAt" in event ? "visit" : "pickup")
                  }
                >
                  <Typography variant="body2">
                    {"arrivalAt" in event ? "Запуск" : "Снятие"} ·{" "}
                    {event.printerIds.map((id) => names.get(id) ?? id.slice(0, 8)).join(", ")}
                  </Typography>
                  <Typography variant="caption" color="text.secondary">
                    Вызов {time(event.notifyAt)}
                    {"arrivalAt" in event &&
                      typeof event.arrivalAt === "string" &&
                      ` · подход ${time(event.arrivalAt)}`}{" "}
                    · окончание {time(event.serviceEnd)}
                  </Typography>
                </Stack>
              ))}
            </Stack>
          </AccordionDetails>
        </Accordion>
      )}
    </Stack>
  );
}
