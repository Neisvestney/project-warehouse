import AutorenewIcon from "@mui/icons-material/Autorenew";
import {
  Alert,
  Button,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  IconButton,
  Tooltip,
  LinearProgress,
  MenuItem,
  Stack,
  TextField,
  Typography,
} from "@mui/material";
import {useMutation, useQuery} from "@tanstack/react-query";
import {type ReactNode, useId, useState} from "react";
import {
  printSchedulesApplyShiftProfileMutation,
  printSchedulesGetShiftOptions,
  printSchedulesPreviewShiftProfileMutation,
} from "@/api/@tanstack/react-query.gen";
import type {
  PrintScheduleBoard,
  PrintShiftProfile,
  PrintShiftSummary,
  ApplyPrintShiftProfileRequest,
} from "@/api/types.gen";
import {useBackClosable} from "@/hooks/useBackClosable";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {formatDateOnly} from "@/utils/dateOnly";
import {extractErrorMessage, isAppProblemDetails} from "@/utils/errorUtils";
import {profiles} from "./printShiftProfiles";
import {warehouseWallTime, warehouseWallTimeToIso} from "./scheduleTime";
import PrintShiftComparison from "./PrintShiftComparison";

type Props = {
  date: string | null;
  dates: string[];
  warehouseId: string;
  board: PrintScheduleBoard;
  onClose: () => void;
  onSaved: (replan: boolean) => void;
};
const descriptions: Record<PrintShiftProfile, string> = {
  light: "Частые обходы ради большего выпуска",
  normal: "Баланс выпуска, трудозатрат и пропорций",
  busy: "Более крупные группы для экономии времени",
  rush: "Минимум времени на обслуживание",
};

export default function PrintShiftSettingsDialog(props: Props) {
  const [shown, release] = useRetainedValue(props.date);
  return shown && <SettingsContent {...props} initialDate={shown} onExited={release} />;
}

function SettingsContent({
  date: selectedDate,
  dates,
  warehouseId,
  board,
  onSaved,
  onClose,
  initialDate,
  onExited,
}: Props & {initialDate: string; onExited: () => void}) {
  const titleId = useId();
  const [date, setDate] = useState(initialDate);
  const path = {warehouseId, date};
  const {data, error, isLoading, refetch} = useQuery({
    ...printSchedulesGetShiftOptions({path}),
    retry: false,
    meta: {suppressGlobalError: true},
  });
  const apply = useMutation({
    ...printSchedulesApplyShiftProfileMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (_, {body}) => {
      onSaved(body.replan);
      onClose();
    },
    onError: () => void refetch(),
  });
  const open = !!selectedDate;
  const pending = apply.isPending;
  useBackClosable(open && !pending, onClose);
  const editable = dates.includes(date);
  const hasForm = editable && (data?.current || data?.defaultPeriod);
  const dateField = (
    <TextField
      fullWidth
      select
      label="Дата смены"
      size="small"
      value={date}
      disabled={pending}
      onChange={(event) => {
        apply.reset();
        setDate(event.target.value);
      }}
    >
      {!editable && (
        <MenuItem disabled value={date}>
          {formatDateOnly(date)}
        </MenuItem>
      )}
      {dates.map((day) => (
        <MenuItem key={day} value={day}>
          {formatDateOnly(day)}
        </MenuItem>
      ))}
    </TextField>
  );
  return (
    <Dialog
      open={open}
      onClose={pending ? undefined : onClose}
      fullWidth
      maxWidth="sm"
      aria-labelledby={titleId}
      slotProps={{
        transition: {appear: true, onExited},
        paper: {sx: {pointerEvents: open ? undefined : "none"}},
      }}
    >
      <DialogTitle id={titleId}>Настроить смену</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{pt: 1}}>
          {!hasForm && dateField}
          {isLoading && <LinearProgress />}
          {error && (
            <Alert
              severity="error"
              action={<Button onClick={() => void refetch()}>Повторить</Button>}
            >
              {extractErrorMessage(error)}
            </Alert>
          )}
          {apply.error && (
            <Alert severity="error">
              {extractErrorMessage(apply.error)}{" "}
              {isAppProblemDetails(apply.error) &&
                apply.error.status === 409 &&
                "Сравните планы ещё раз."}
            </Alert>
          )}
          {data &&
            (hasForm ? (
              <SettingsForm
                key={date}
                shift={data}
                board={board}
                dateField={dateField}
                pending={pending}
                resetError={apply.reset}
                onApply={(body) => apply.mutate({path, body})}
              />
            ) : (
              <Alert severity="info">
                {editable
                  ? "На эту дату нет рабочей смены."
                  : "Выберите текущую или будущую смену."}
              </Alert>
            ))}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button disabled={pending} onClick={onClose}>
          Отмена
        </Button>
      </DialogActions>
    </Dialog>
  );
}

function SettingsForm({
  shift,
  board,
  dateField,
  pending,
  onApply,
  resetError,
}: {
  shift: PrintShiftSummary;
  board: PrintScheduleBoard;
  dateField: ReactNode;
  pending: boolean;
  onApply: (body: ApplyPrintShiftProfileRequest) => void;
  resetError: () => void;
}) {
  const {date, warehouseId, current, defaultPeriod, defaultProfile} = shift;
  const period = current?.period ?? defaultPeriod!;
  const zone = board.timeZoneId;
  const time = (at: string) => warehouseWallTime(new Date(at), zone).slice(11);
  const started = Date.parse(period.start) <= Date.parse(board.asOf);
  const closed = Date.parse(period.end) <= Date.parse(board.asOf);
  const [from, setFrom] = useState(time(period.start));
  const [to, setTo] = useState(time(period.end));
  const [profile, setProfile] = useState(current?.profile ?? defaultProfile);
  const [restore, setRestore] = useState(false);
  const preview = useMutation({
    ...printSchedulesPreviewShiftProfileMutation(),
    meta: {suppressGlobalError: true},
  });
  function edit() {
    preview.reset();
    resetError();
    setRestore(false);
  }
  const start = warehouseWallTimeToIso(date + "T" + from, zone, period.start);
  const endDate = to === "00:00" ? new Date(date + "T24:00:00Z").toISOString().slice(0, 10) : date;
  const end = warehouseWallTimeToIso(endDate + "T" + to, zone, period.end);
  const valid = start && end && Date.parse(start) < Date.parse(end);
  const outside =
    valid &&
    defaultPeriod &&
    (Date.parse(start) < Date.parse(defaultPeriod.start) ||
      Date.parse(end) > Date.parse(defaultPeriod.end));
  const disabled = pending || preview.isPending;
  const result = preview.data;
  const replan = preview.variables?.body.replan === true;
  const dirty =
    restore ||
    from !== time(period.start) ||
    to !== time(period.end) ||
    profile !== (current?.profile ?? defaultProfile);
  if (closed)
    return (
      <>
        {dateField}
        <Alert severity="info">Смена завершена. Итоги доступны в сводке.</Alert>
      </>
    );
  return (
    <>
      <Stack direction="row" spacing={1} sx={{alignItems: "center"}}>
        {dateField}
        <Tooltip
          title={
            dirty ? "Сначала примените или отмените изменения настроек" : "Перепланировать смену"
          }
        >
          <span>
            <IconButton
              aria-label="Перепланировать смену"
              disabled={disabled || dirty}
              loading={replan && preview.isPending}
              onClick={() => {
                resetError();
                preview.mutate({
                  path: {warehouseId, date},
                  body: {profile: null, startVisit: false, replan: true},
                });
              }}
            >
              <AutorenewIcon />
            </IconButton>
          </span>
        </Tooltip>
      </Stack>
      <Stack direction="row" spacing={1}>
        <TextField
          type="time"
          label="Начало"
          fullWidth
          size="small"
          value={from}
          disabled={disabled || started}
          onChange={(e) => {
            edit();
            setFrom(e.target.value);
          }}
        />
        <TextField
          type="time"
          label="Окончание"
          fullWidth
          size="small"
          value={to}
          disabled={disabled}
          onChange={(e) => {
            edit();
            setTo(e.target.value);
          }}
        />
      </Stack>
      {outside && (
        <Alert severity="warning">
          Время выходит за штатный график склада. Изменения действуют только на эту дату.
        </Alert>
      )}
      {!valid && <Alert severity="warning">Проверьте время начала и окончания смены.</Alert>}
      <TextField
        select
        label="Загруженность оператора"
        size="small"
        value={profile}
        helperText={descriptions[profile]}
        disabled={disabled}
        onChange={(e) => {
          edit();
          setProfile(e.target.value as PrintShiftProfile);
        }}
      >
        {Object.entries(profiles).map(([key, label]) => (
          <MenuItem value={key} key={key}>
            {label}
          </MenuItem>
        ))}
      </TextField>
      <Stack direction={{xs: "column", sm: "row"}} spacing={1}>
        {defaultPeriod && (
          <Button
            disabled={disabled}
            onClick={() => {
              edit();
              setRestore(true);
              setFrom(time(started ? period.start : defaultPeriod.start));
              setTo(time(defaultPeriod.end));
              setProfile(defaultProfile);
            }}
          >
            Вернуть значения склада
          </Button>
        )}
        {!replan && (
          <Button
            variant="outlined"
            disabled={disabled || !valid}
            loading={preview.isPending}
            onClick={() => {
              resetError();
              preview.mutate({
                path: {warehouseId, date},
                body: restore
                  ? {profile: null, startVisit: false, replan: false}
                  : {profile, start, end, startVisit: false, replan: false},
              });
            }}
          >
            Сравнить планы
          </Button>
        )}
      </Stack>
      {replan && result && (
        <Alert severity="info">
          Будущие обходы рассчитаны заново. Текущий вызов сохранится, но неготовые принтеры могут
          перейти в следующий обход. При применении планировщик также обновит связанную смену.
        </Alert>
      )}
      {restore && (
        <Typography variant="body2">
          После применения смена будет использовать настройки склада.
        </Typography>
      )}
      {preview.error && (
        <Alert severity="error">
          {isAppProblemDetails(preview.error) && preview.error.status === 422
            ? replan
              ? "Не удалось построить план. Проверьте текущий вызов и занятые столы, затем повторите сравнение."
              : "В это время нельзя завершить смену безопасно. Проверьте границы смены, перерывы, начатые работы и брони."
            : extractErrorMessage(preview.error)}
        </Alert>
      )}
      <PrintShiftComparison
        current={result?.current ?? current}
        proposed={result?.plan}
        zone={zone}
      />
      {result && (
        <Button
          variant="contained"
          loading={pending}
          onClick={() => {
            onApply({...preview.variables!.body, token: result.token});
            preview.reset();
          }}
        >
          {replan ? "Применить план" : "Применить изменения"}
        </Button>
      )}
    </>
  );
}
