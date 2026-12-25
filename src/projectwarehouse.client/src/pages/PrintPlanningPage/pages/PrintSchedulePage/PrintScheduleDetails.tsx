import {Alert, Button, Chip, Divider, Stack, Typography} from "@mui/material";
import {Link} from "react-router";
import type {
  PrintScheduleBoard,
  PrintSchedulePreview,
  PrintSchedulePrinter,
  PrintScheduleRun,
} from "@/api/types.gen";
import PrintRunTimeline from "@/features/printPlanning/PrintRunTimeline";
import {printRunLabel} from "@/features/printPlanning/runLabel";
import {formatDateOnly} from "@/utils/dateOnly";
import {resolveErrorMessage} from "@/utils/errorUtils";
import PrintRemoteActions from "@/features/printPlanning/PrintRemoteActions";
import {issueLabels, reasonLabels, scheduleDateTime} from "./scheduleTime";

type Props = {
  board: PrintScheduleBoard;
  warehouseId: string;
  canEdit: boolean;
  selected: PrintScheduleRun | undefined;
  missingSelection: boolean;
  selectedPrinter: PrintSchedulePrinter | undefined;
  onMove: (() => void) | null;
};

export default function PrintScheduleDetails({
  board,
  warehouseId,
  canEdit,
  selected,
  missingSelection,
  selectedPrinter,
  onMove,
}: Props) {
  const format = scheduleDateTime(board.timeZoneId);
  const at = (value: string | null | undefined) => (value ? format.format(new Date(value)) : "—");
  const slot = selected?.slot;
  const unconfirmed = selected?.run.remoteStartUnconfirmed || selected?.run.remoteNeedsReview;
  return (
    <Stack spacing={2} sx={{p: 2, border: 1, borderColor: "divider", borderRadius: 2}}>
      {selected && (
        <Stack id={`print-schedule-details-${selected.run.id}`} tabIndex={-1} spacing={1}>
          <Typography variant="subtitle2" color="text.secondary">
            Выбрано:
          </Typography>
          <Stack direction="row" sx={{gap: 1, alignItems: "center", flexWrap: "wrap"}}>
            <Typography variant="h6">{printRunLabel(selected.run)}</Typography>
            {selected.isPinned && <Chip size="small" label="Закреплён" />}
          </Stack>
          <Typography variant="body2">
            {selected.run.expectedOutputs
              .map((part) => `${part.partName} × ${part.quantity}`)
              .join(", ")}
            {selected.run.expectedOutputs.length > 0 && " · "}
            {selected.run.durationMinutes} мин
          </Typography>
          {selected.run.remoteStartError && (
            <Alert severity="error">{resolveErrorMessage(selected.run.remoteStartError)}</Alert>
          )}
          {selected.run.remoteStartDeferred && (
            <Alert severity="info">
              Стол зарезервирован. После восстановления связи запуск продолжится автоматически, даже
              если смена уже закончилась.
            </Alert>
          )}
          {unconfirmed && !selected.run.remoteStartDeferred && !selected.run.remoteStartError && (
            <Alert severity={selected.run.remotePrinterError ? "error" : "warning"}>
              {selected.run.remotePrinterError && "Принтер сообщил об ошибке. "}
              {selected.run.remoteNeedsReview
                ? "Требуется сверка. Выпуск учитывается как неподтверждённое покрытие."
                : selected.run.remoteStartPending
                  ? "Идёт подготовка к запуску. Стол зарезервирован."
                  : "Ожидается подтверждение запуска. Покрытие неподтверждено."}
            </Alert>
          )}
          <Stack direction="row" sx={{flexWrap: "wrap"}}>
            <PrintRemoteActions run={selected.run} />
          </Stack>
          <PrintRunTimeline run={selected.run} slot={slot} timeZone={board.timeZoneId} />
          {slot && !unconfirmed && (
            <Typography variant="body2" color="text.secondary">
              {reasonLabels[slot.reason]}
            </Typography>
          )}
          {selected.issues.map((issue) => (
            <Alert key={issue} severity="warning">
              {issueLabels[issue]}
            </Alert>
          ))}
          {selected.allocations.map((link) => (
            <Typography
              key={`${link.demandId}:${link.partId}`}
              variant="body2"
              color={link.isLate ? "error.main" : "text.secondary"}
            >
              {link.productName} · {link.priority === "urgent" ? "срочно" : "обычный приоритет"} ·
              срок {formatDateOnly(link.dueDate)} · {link.partName} × {link.quantity}
              {link.isLate ? " · опаздывает" : ""}
            </Typography>
          ))}
          <Stack direction="row" sx={{gap: 1, flexWrap: "wrap"}}>
            <Button
              component={Link}
              to={`/print-planning/runs?runId=${selected.run.id}`}
              variant="outlined"
            >
              К прогону в списке
            </Button>
            {canEdit && (
              <Button variant="outlined" disabled={!onMove} onClick={onMove ?? undefined}>
                {selected.isPinned ? "Изменить закрепление" : "Закрепить"}
              </Button>
            )}
          </Stack>
          <Divider />
        </Stack>
      )}
      {selectedPrinter && (
        <Stack spacing={1} sx={{alignItems: "flex-start"}}>
          <Typography variant="subtitle2" color="text.secondary">
            Выбрано:
          </Typography>
          <Typography variant="h6">{selectedPrinter.name}</Typography>
          <Button
            component={Link}
            to={`/print-planning/printers?printerId=${selectedPrinter.id}`}
            variant="outlined"
          >
            К принтеру в списке
          </Button>
          <Divider flexItem />
        </Stack>
      )}
      {!selected && !selectedPrinter && (
        <Typography color="text.secondary">
          {missingSelection ? "Прогон отсутствует в расписании" : "Выберите принтер или прогон"}
        </Typography>
      )}
      <Stack direction="row" sx={{gap: 1, alignItems: "center", flexWrap: "wrap"}}>
        <Typography variant="subtitle1" sx={{fontWeight: 650}}>
          Потребности склада
        </Typography>
        <Button
          size="small"
          component={Link}
          to={`/print-planning/demands?warehouseId=${warehouseId}`}
        >
          Управление потребностями
        </Button>
      </Stack>
      {board.demands.length === 0 && (
        <Typography color="text.secondary">Открытых потребностей нет</Typography>
      )}
      {board.demands.map(
        ({demand, availableAt, uncoveredQuantity, lateQuantity, unconfirmedQuantity}) => (
          <Stack key={demand.id} spacing={0.25}>
            <Typography variant="body2" sx={{fontWeight: 650}}>
              {demand.catalogItemName}
            </Typography>
            <Typography
              variant="body2"
              color={lateQuantity || uncoveredQuantity ? "error.main" : "text.secondary"}
            >
              Срок {formatDateOnly(demand.dueDate)} · выход {at(availableAt)}
              {uncoveredQuantity ? ` · без покрытия ${uncoveredQuantity}` : ""}
              {lateQuantity ? ` · опаздывает ${lateQuantity}` : ""}
              {unconfirmedQuantity ? ` · неподтверждённое покрытие ${unconfirmedQuantity}` : ""}
            </Typography>
          </Stack>
        ),
      )}
    </Stack>
  );
}

export function PrintScheduleImpacts({preview}: {preview: PrintSchedulePreview}) {
  const format = scheduleDateTime(preview.schedule.timeZoneId);
  const at = (value: string | null) => (value ? format.format(new Date(value)) : "—");
  return (
    <Stack spacing={1}>
      <Typography variant="subtitle1" sx={{fontWeight: 650}}>
        Изменения сроков
      </Typography>
      {preview.impacts.length === 0 && (
        <Typography>Сроки и покрытие потребностей не меняются</Typography>
      )}
      {preview.impacts.map((impact) => (
        <Alert key={impact.demand.id} severity={impact.isNewOrIncreasedDelay ? "warning" : "info"}>
          <Typography variant="body2" sx={{fontWeight: 650}}>
            {impact.demand.catalogItemName}
          </Typography>
          <Typography variant="body2">
            Доступность {at(impact.beforeAvailableAt)} → {at(impact.afterAvailableAt)}
            {" · "}срок {formatDateOnly(impact.demand.dueDate)}
          </Typography>
          <Typography variant="body2">
            Опаздывает {impact.beforeLateQuantity} → {impact.afterLateQuantity}
            {" · "}без покрытия {impact.beforeUncoveredQuantity} → {impact.afterUncoveredQuantity}
            {(impact.beforeUnconfirmedQuantity > 0 || impact.afterUnconfirmedQuantity > 0) && (
              <>
                {" · "}неподтверждённое покрытие {impact.beforeUnconfirmedQuantity} →{" "}
                {impact.afterUnconfirmedQuantity}
              </>
            )}
          </Typography>
        </Alert>
      ))}
    </Stack>
  );
}
