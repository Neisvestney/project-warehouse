import {Button} from "@mui/material";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {useSnackbar} from "notistack";
import {useState} from "react";
import {
  printSchedulesApplyShiftProfileMutation,
  printSchedulesGetShiftOptions,
  printSchedulesPreviewShiftProfileMutation,
} from "@/api/@tanstack/react-query.gen";
import type {
  ApplyPrintShiftProfileRequest,
  PrintMainVisit,
  PrintScheduleBoard,
} from "@/api/types.gen";
import ConfirmDialog from "@/components/ConfirmDialog";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {byOperation} from "@/utils/queryKeys";
import {scheduleDateTime, warehouseWallTime} from "./scheduleTime";

type Props = {
  board: PrintScheduleBoard;
  visit: PrintMainVisit | undefined;
  warehouseId: string;
  now: number;
  startsPaused: boolean;
  canEdit: boolean;
  onRefresh: () => Promise<unknown>;
};

type Confirmation = {
  path: {warehouseId: string; date: string};
  body: ApplyPrintShiftProfileRequest;
  visitId: string;
  early: boolean;
  at: number;
};

export default function PrintVisitStart({
  board,
  visit,
  warehouseId,
  now,
  startsPaused,
  canEdit,
  onRefresh,
}: Props) {
  const {enqueueSnackbar} = useSnackbar();
  const client = useQueryClient();
  const date = warehouseWallTime(new Date(now), board.timeZoneId).slice(0, 10);
  const path = {warehouseId, date};
  const [confirmation, setConfirmation] = useState<Confirmation | null>(null);
  const [shown, release] = useRetainedValue(confirmation);
  const group = board.tasks
    .filter((t) => t.kind === "start" && t.groupNotifyAt && t.canAct)
    .sort((a, b) => Date.parse(a.groupNotifyAt!) - Date.parse(b.groupNotifyAt!))[0];
  const {data} = useQuery({
    ...printSchedulesGetShiftOptions({path}),
    enabled: !!group && !!visit?.runIds.includes(group.id),
    refetchInterval: 20000,
    meta: {suppressGlobalError: true},
  });
  const preview = useMutation({
    ...printSchedulesPreviewShiftProfileMutation(),
    meta: {suppressGlobalError: true},
  });
  const apply = useMutation({
    ...printSchedulesApplyShiftProfileMutation(),
    meta: {suppressGlobalError: true},
  });
  const current = data?.current;
  const canStart =
    group?.isGroupReady &&
    visit?.runIds.includes(group.id) &&
    current &&
    now < Date.parse(current.period.end) &&
    current.visits.some((v) => v.notifyAt === group.groupNotifyAt && now < Date.parse(v.arrivalAt));

  async function prepare() {
    if (!current || !canStart || !visit || startsPaused) return;
    const at = Math.floor(now / 60000) * 60000;
    const early = at < Date.parse(current.period.start);
    const body = {
      startVisit: true,
      replan: false,
      profile: current.profile,
      start: early ? new Date(at).toISOString() : current.period.start,
      end: current.period.end,
    };
    try {
      const {token} = await preview.mutateAsync({path, body});
      setConfirmation({path, body: {...body, token}, visitId: visit.id, early, at});
    } catch {
      enqueueSnackbar("Обход недоступен. Проверьте готовность столов, паузы и брони.", {
        variant: "warning",
      });
      void onRefresh();
    }
  }

  async function confirm() {
    if (!confirmation || !canStart || startsPaused || confirmation.visitId !== visit?.id) return;
    try {
      await apply.mutateAsync({path: confirmation.path, body: confirmation.body});
      enqueueSnackbar("Обход начат", {variant: "success"});
    } catch {
      enqueueSnackbar("Расписание изменилось. Проверьте обход ещё раз.", {variant: "warning"});
    } finally {
      setConfirmation(null);
      void client.invalidateQueries({
        queryKey: byOperation("printSchedulesGetShift", {path: confirmation.path}),
      });
      void onRefresh();
    }
  }

  return (
    <>
      <Button
        size="small"
        disabled={!canStart || startsPaused || preview.isPending || apply.isPending}
        onClick={prepare}
        sx={{visibility: canEdit || canStart ? "visible" : "hidden", whiteSpace: "nowrap"}}
      >
        Начать обход
      </Button>
      <ConfirmDialog
        open={!!confirmation}
        onClose={() => setConfirmation(null)}
        onExited={release}
        title={shown?.early ? "Начать смену раньше?" : "Начать обход?"}
        confirmText="Начать обход"
        isPending={apply.isPending}
        onConfirm={confirm}
        confirmDisabled={
          startsPaused ||
          !canStart ||
          shown?.visitId !== visit?.id ||
          shown?.path.warehouseId !== warehouseId
        }
      >
        {shown && (
          <>
            Начало обхода в {scheduleDateTime(board.timeZoneId).format(shown.at)}. Время на подход
            не учитывается.
            {shown.early &&
              " Начало работы сдвинется только на сегодня. Вы можете выйти за пределы графика склада."}{" "}
            Запуск печати подтверждается отдельно.
          </>
        )}
      </ConfirmDialog>
    </>
  );
}
