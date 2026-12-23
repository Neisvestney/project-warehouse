import {
  Button,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  Stack,
  Typography,
} from "@mui/material";
import {useQuery} from "@tanstack/react-query";
import {useId, useState} from "react";
import {printSchedulesGetShiftOptions} from "@/api/@tanstack/react-query.gen";
import type {PrintScheduleBoard} from "@/api/types.gen";
import {useBackClosable} from "@/hooks/useBackClosable";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {formatDateOnly} from "@/utils/dateOnly";
import {plural} from "@/utils/pluralUtils";
import {profiles} from "./printShiftProfiles";
import PrintShiftSettingsDialog from "./PrintShiftSettingsDialog";
import PrintShiftSummaryContent from "./PrintShiftSummaryContent";
import {warehouseWallTime} from "./scheduleTime";

type Props = {
  warehouseId: string;
  board: PrintScheduleBoard;
  canEdit: boolean;
  onSaved: (replan: boolean) => void;
};

export default function PrintShiftHeader({warehouseId, board, canEdit, onSaved}: Props) {
  const titleId = useId();
  const [summaryOpen, setSummaryOpen] = useState(false);
  const [shown, release] = useRetainedValue(summaryOpen ? true : null);
  const [settingsDate, setSettingsDate] = useState<string | null>(null);
  const closeSummary = () => setSummaryOpen(false);
  useBackClosable(summaryOpen, closeSummary);
  const {timeZoneId} = board;
  const local = (at: string) => warehouseWallTime(new Date(at), timeZoneId);
  const today = local(board.asOf).slice(0, 10);
  const now = Date.parse(board.asOf);
  const windows = board.workPeriods.map(({start, end}) => ({
    day: local(start).slice(0, 10),
    start: Date.parse(start),
    end: Date.parse(end),
  }));
  const active =
    windows.some((w) => w.day === today && w.start <= now) &&
    windows.some((w) => w.day === today && w.end > now);
  const dates = Array.from(
    new Set(windows.filter((w) => w.day >= today && w.end > now).map((w) => w.day)),
  ).slice(0, active ? 2 : 1);
  const date = dates[0] ?? today;
  const {data, isLoading, isError} = useQuery({
    ...printSchedulesGetShiftOptions({path: {warehouseId, date}}),
    refetchInterval: 20000,
    meta: {suppressGlobalError: true},
  });
  const plan = data?.current;
  const period = plan?.period ?? data?.defaultPeriod;
  const profile = plan?.profile ?? data?.defaultProfile;
  const visits = (plan?.visits.length ?? 0) + (plan?.pickups.length ?? 0);
  const kits = plan?.removedKits.reduce((sum, item) => sum + item.quantity, 0) ?? 0;
  const minutes = Math.round(plan?.laborMinutes ?? 0);
  const duration = [
    minutes >= 60 && Math.floor(minutes / 60) + " ч",
    (minutes % 60 !== 0 || !minutes) && (minutes % 60) + " мин",
  ]
    .filter(Boolean)
    .join(" ");
  return (
    <>
      <Stack
        direction="row"
        sx={{
          display: "grid",
          gridTemplateColumns: {xs: "minmax(0, 1fr)", lg: "repeat(2, minmax(0, 1fr))"},
          alignItems: "start",
          gap: 1,
        }}
      >
        <Stack
          direction="row"
          sx={{alignItems: "center", flexWrap: "wrap", columnGap: 2, rowGap: 1}}
        >
          <Stack>
            <Typography variant="subtitle1" sx={{fontWeight: 600}}>
              Смена · {formatDateOnly(date)}
              {period && ` · ${local(period.start).slice(11)}–${local(period.end).slice(11)}`}
            </Typography>
            <Typography variant="body2" color="text.secondary">
              {profile && period
                ? `Загруженность оператора — ${profiles[profile]}`
                : isLoading
                  ? "Загрузка смены…"
                  : isError
                    ? "Смена недоступна"
                    : board.isWorkScheduleConfigured
                      ? "Нет ближайших рабочих окон"
                      : "Задайте рабочий график склада"}
            </Typography>
          </Stack>
          {canEdit && (
            <Button
              variant="outlined"
              size="small"
              disabled={dates.length === 0}
              onClick={() => setSettingsDate(date)}
            >
              Настроить смену
            </Button>
          )}
        </Stack>
        <Stack
          direction="row"
          sx={{alignItems: "center", flexWrap: "wrap", columnGap: 2, rowGap: 1}}
        >
          <Typography
            variant="body2"
            color="text.secondary"
            sx={{
              flex: "1 1 200px",
              minBlockSize: "2lh",
              fontVariantNumeric: "tabular-nums",
              "& strong": {color: "text.primary", fontWeight: 600},
            }}
          >
            {plan?.laborMinutes != null && dates.length > 0 ? (
              <>
                По плану осталось <strong>{visits}</strong>{" "}
                {plural(visits, {one: "обход", few: "обхода", many: "обходов"})}
                {" · "}
                <strong>{duration}</strong> работы
                {" · "}
                <strong>{kits}</strong>{" "}
                {plural(kits, {one: "комплект", few: "комплекта", many: "комплектов"})} к снятию
              </>
            ) : isLoading ? (
              "Загрузка плана смены…"
            ) : (
              "Нет плана работы на смену"
            )}
          </Typography>
          <Button variant="outlined" size="small" onClick={() => setSummaryOpen(true)}>
            Сводка смены
          </Button>
        </Stack>
      </Stack>
      <Dialog
        open={summaryOpen}
        onClose={closeSummary}
        aria-labelledby={titleId}
        fullWidth
        maxWidth="md"
        slotProps={{
          transition: {onExited: release},
          paper: {sx: {pointerEvents: summaryOpen ? undefined : "none"}},
        }}
      >
        <DialogTitle id={titleId}>Сводка смены</DialogTitle>
        <DialogContent>
          {shown && (
            <PrintShiftSummaryContent warehouseId={warehouseId} board={board} initialDate={date} />
          )}
        </DialogContent>
        <DialogActions>
          <Button onClick={closeSummary}>Закрыть</Button>
        </DialogActions>
      </Dialog>
      {canEdit && (
        <PrintShiftSettingsDialog
          warehouseId={warehouseId}
          date={settingsDate}
          dates={dates}
          board={board}
          onClose={() => setSettingsDate(null)}
          onSaved={onSaved}
        />
      )}
    </>
  );
}
