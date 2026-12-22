import {
  Accordion,
  AccordionDetails,
  AccordionSummary,
  Alert,
  Button,
  LinearProgress,
  Paper,
  Table,
  TableBody,
  TableCell,
  TableContainer,
  TableHead,
  TableRow,
  useMediaQuery,
  Stack,
  TextField,
  Typography,
} from "@mui/material";
import ExpandMoreIcon from "@mui/icons-material/ExpandMore";
import {useQuery} from "@tanstack/react-query";
import {useState} from "react";
import {printSchedulesGetShiftOptions} from "@/api/@tanstack/react-query.gen";
import type {
  PrintScheduleBoard,
  PrintShiftSummary,
  PrintShiftPlanSummary,
  PrintShiftQuantity,
} from "@/api/types.gen";
import {extractErrorMessage} from "@/utils/errorUtils";
import {profiles} from "./printShiftProfiles";
import {scheduleDateTime, warehouseWallTime} from "./scheduleTime";

const reasons: Record<string, string> = {
  ProfileChange: "Изменение загрузки",
  ShiftSettings: "Настройка смены",
  Replan: "Перепланирование смены",
  StartVisit: "Начало обхода",
  SkipOptionalVisit: "Пропуск дополнительного обхода",
  Recovery: "Восстановление плана",
  InitialPlan: "Открытие смены",
  Recalculate: "Пересчёт",
};

export default function PrintShiftSummaryContent({
  warehouseId,
  board,
  initialDate,
}: {
  warehouseId: string;
  board: PrintScheduleBoard;
  initialDate: string;
}) {
  const localDate = (at: string) => warehouseWallTime(new Date(at), board.timeZoneId).slice(0, 10);
  const today = localDate(board.asOf);
  const next = board.autoPlan?.shiftStartsAt ? localDate(board.autoPlan.shiftStartsAt) : null;
  const [date, setDate] = useState(initialDate);
  const {data, error, isLoading, refetch} = useQuery({
    ...printSchedulesGetShiftOptions({path: {warehouseId, date}}),
    enabled: /^\d{4}-\d{2}-\d{2}$/.test(date),
    retry: false,
    refetchInterval: date === today || date === next ? 20000 : false,
    meta: {suppressGlobalError: true, suppressGlobalNotFound: true},
  });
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
        <Button size="small" disabled={!next} onClick={() => next && setDate(next)}>
          Следующая смена
        </Button>
      </Stack>
      {isLoading && <LinearProgress />}
      {error && !data && (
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
      {data && data.date === date && <Report key={date} board={board} data={data} />}
    </Stack>
  );
}

function Report({board, data}: {board: PrintScheduleBoard; data: PrintShiftSummary}) {
  const {current, initial} = data;
  const format = scheduleDateTime(board.timeZoneId);
  const time = (at: string) => format.format(new Date(at));
  const now = Date.parse(board.asOf);
  const period = current?.period ?? data.defaultPeriod;
  const status = !period
    ? "Нет рабочего окна"
    : now < Date.parse(period.start)
      ? "Предстоит"
      : now >= Date.parse(period.end)
        ? "Завершена"
        : "Идёт смена";
  const removed = (plan: PrintShiftPlanSummary | null) =>
    plan?.laborMinutes != null ? plan.removedKits : undefined;
  const visits = (plan: PrintShiftPlanSummary | null) =>
    plan?.laborMinutes != null ? plan.visits.length + plan.pickups.length : null;
  const starts = (plan: PrintShiftPlanSummary | null) =>
    plan?.laborMinutes != null
      ? plan.visits.reduce((n, visit) => n + visit.printerIds.length, 0)
      : null;
  const first = quantities(removed(initial));
  const planned = quantities(removed(current));
  const assembled = quantities(data.assembledAtRevision)!;
  const accepted = quantities(data.accepted)!;
  const forecast = quantities(data.forecast)!;
  const projected = quantities(current?.projectedKits);
  const products = new Map(
    [
      ...(initial?.removedKits ?? []),
      ...(current?.removedKits ?? []),
      ...data.accepted,
      ...data.forecast,
      ...(current?.projectedKits ?? []),
      ...(initial?.mix ?? []),
      ...(current?.mix ?? []),
    ].map((q) => [q.catalogItemId, q.catalogItemName ?? "Товар " + q.catalogItemId.slice(0, 8)]),
  );
  const before = new Map(initial?.mix.map((m) => [m.catalogItemId, m]));
  const after = new Map(current?.mix.map((m) => [m.catalogItemId, m]));
  const rows = [...products]
    .map(([id, label]) => ({id, label}))
    .sort((a, b) => a.label.localeCompare(b.label, "ru"));
  const night = rows
    .map((row) => ({...row, values: [(projected?.get(row.id) ?? 0) - (planned?.get(row.id) ?? 0)]}))
    .filter((row) => row.values[0] > 0);
  return (
    <Stack spacing={1.5}>
      <Stack>
        <Typography variant="subtitle1">
          {status}
          {period && ` · ${time(period.start)} — ${time(period.end)}`}
          {period && ` · ${profiles[current?.profile ?? data.defaultProfile]}`}
        </Typography>
        {current?.breaks.map((b) => (
          <Typography variant="body2" key={b.start}>
            Перерыв {time(b.start)} — {time(b.end)}
          </Typography>
        ))}
        <Typography variant="caption" color="text.secondary">
          {board.timeZoneId} · Исходный план {initial ? time(initial.savedAt) : "не зафиксирован"}
          {current &&
            ` · ${data.revision ? "Актуальный план № " + data.revision : "Предварительный план"} · ${time(current.savedAt)}`}
        </Typography>
      </Stack>
      {!current && <Alert severity="info">На эту дату нет сохранённого плана смены.</Alert>}
      <Comparison
        title="Показатель"
        columns={["Исходный план", "Актуальный план", "Факт", "Изменение плана", "Факт минус план"]}
        rows={[
          {
            id: "kits",
            label: "Комплекты",
            values: comparison(
              total(removed(initial)),
              planned ? total(removed(current))! + total(data.assembledAtRevision)! : null,
              total(data.accepted)!,
            ),
          },
          {
            id: "starts",
            label: "Запуски",
            values: comparison(
              starts(initial),
              planned ? starts(current)! + data.startsAtRevision : null,
              data.actualStarts,
            ),
          },
          {
            id: "visits",
            label: "Обходы со снятиями",
            values: comparison(visits(initial), visits(current), null),
          },
          {
            id: "labor",
            label: "Оператор, чел.-мин",
            values: comparison(initial?.laborMinutes, current?.laborMinutes, null),
          },
        ]}
      />
      <Typography variant="caption" color="text.secondary">
        Обходы и время оператора показаны на оставшуюся часть смены. Фактическое число обходов и
        время оператора не фиксируются.
      </Typography>
      <Typography variant="subtitle2">Выпуск за смену, комплектов</Typography>
      <Comparison
        title="Товар"
        columns={["Исходный план", "Актуальный план", "Принято", "Прогноз к закрытию"]}
        rows={rows.map((row) => ({
          ...row,
          values: [
            first ? (first.get(row.id) ?? 0) : null,
            planned ? (planned.get(row.id) ?? 0) + (assembled.get(row.id) ?? 0) : null,
            accepted.get(row.id) ?? 0,
            planned ? (forecast.get(row.id) ?? 0) : null,
          ],
        }))}
      />
      <Typography variant="caption" color="text.secondary">
        Актуальный план включает собранные к пересчёту комплекты и план снятий. Прогноз учитывает
        также сборку сверх плана. Принято — размещено на складе.
      </Typography>
      <Accordion disableGutters>
        <AccordionSummary expandIcon={<ExpandMoreIcon />}>Пропорции выпуска</AccordionSummary>
        <AccordionDetails>
          <Comparison
            title="Товар"
            columns={["Исходная доля, %", "Текущая доля, %", "Компенсация, компл."]}
            rows={rows
              .filter((row) => before.has(row.id) || after.has(row.id))
              .map((row) => ({
                ...row,
                values: [
                  before.get(row.id)?.percent,
                  after.get(row.id)?.percent,
                  after.get(row.id)?.carry,
                ],
              }))}
          />
        </AccordionDetails>
      </Accordion>
      <Accordion disableGutters>
        <AccordionSummary expandIcon={<ExpandMoreIcon />}>Ночная печать</AccordionSummary>
        <AccordionDetails>
          {planned && (
            <Typography variant="body2">
              Запуски со снятием после смены — {current?.nightStarts}
            </Typography>
          )}
          <Comparison
            title="Товар"
            columns={["Дополнительные комплекты после снятия"]}
            rows={night}
          />
        </AccordionDetails>
      </Accordion>
      <Accordion disableGutters>
        <AccordionSummary expandIcon={<ExpandMoreIcon />}>
          История изменений ({data.history.length})
        </AccordionSummary>
        <AccordionDetails>
          <Stack spacing={1}>
            {!data.history.length && <Typography variant="body2">Нет записей</Typography>}
            {data.history.map((entry) => (
              <Typography key={entry.revision} variant="body2">
                {entry.revision < 0
                  ? "Предварительный план № " + Math.abs(entry.revision)
                  : "№ " + entry.revision}{" "}
                · {time(entry.createdAt)} ·{" "}
                {entry.authorName ||
                  (entry.authorId ? "Пользователь " + entry.authorId.slice(0, 8) : "Система")}{" "}
                · {reasons[entry.reason] ?? "Изменение плана"} ·{" "}
                {entry.previousProfile &&
                  entry.previousProfile !== entry.profile &&
                  profiles[entry.previousProfile] + " → "}
                {profiles[entry.profile]}
              </Typography>
            ))}
          </Stack>
        </AccordionDetails>
      </Accordion>
    </Stack>
  );
}

type ComparisonRow = {id: string; label: string; values: (number | null | undefined)[]};

function Comparison({
  title,
  columns,
  rows,
}: {
  title: string;
  columns: string[];
  rows: ComparisonRow[];
}) {
  const phone = useMediaQuery((theme) => theme.breakpoints.down("sm"));
  const value = (n: number | null | undefined) =>
    n?.toLocaleString("ru-RU", {maximumFractionDigits: 2}) ?? "—";
  if (!rows.length) return <Typography variant="body2">Нет данных</Typography>;
  if (phone)
    return (
      <Stack spacing={1}>
        {rows.map((row) => (
          <Paper variant="outlined" key={row.id} sx={{p: 1.5}}>
            <Typography variant="subtitle2">{row.label}</Typography>
            {columns.map((column, i) => (
              <Stack key={column} direction="row" sx={{justifyContent: "space-between"}}>
                <Typography variant="caption" color="text.secondary">
                  {column}
                </Typography>
                <Typography variant="caption">{value(row.values[i])}</Typography>
              </Stack>
            ))}
          </Paper>
        ))}
      </Stack>
    );
  return (
    <TableContainer>
      <Table size="small" sx={{"& th, & td": {px: 1}}}>
        <TableHead>
          <TableRow>
            <TableCell>{title}</TableCell>
            {columns.map((column) => (
              <TableCell key={column} align="right">
                {column}
              </TableCell>
            ))}
          </TableRow>
        </TableHead>
        <TableBody>
          {rows.map((row) => (
            <TableRow key={row.id}>
              <TableCell component="th" scope="row" sx={{overflowWrap: "anywhere"}}>
                {row.label}
              </TableCell>
              {columns.map((column, i) => (
                <TableCell key={column} align="right">
                  {value(row.values[i])}
                </TableCell>
              ))}
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </TableContainer>
  );
}

function quantities(items: PrintShiftQuantity[] | undefined) {
  return items && new Map(items.map((item) => [item.catalogItemId, item.quantity]));
}

function total(items: PrintShiftQuantity[] | undefined) {
  return items?.reduce((sum, item) => sum + item.quantity, 0);
}

function comparison(
  initial: number | undefined | null,
  current: number | undefined | null,
  actual: number | null,
) {
  return [
    initial,
    current,
    actual,
    initial != null && current != null ? current - initial : null,
    actual != null && current != null ? actual - current : null,
  ];
}
