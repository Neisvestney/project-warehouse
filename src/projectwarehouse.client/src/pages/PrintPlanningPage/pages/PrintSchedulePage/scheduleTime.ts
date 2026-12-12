import type {PrintScheduleIssue, PrintSlotReason} from "@/api/types.gen";

export const issueLabels: Record<PrintScheduleIssue, string> = {
  noSlot: "Нет подходящего слота",
  printerUnavailable: "Принтер недоступен или несовместим",
  outsideWorkHours: "Конфликт с рабочим графиком",
  overlappingBedUse: "Стол занят другим прогоном",
  startOverdue: "Плановый запуск просрочен",
};

export const reasonLabels: Record<PrintSlotReason, string> = {
  duringShift: "Печать и снятие в одну смену",
  nextShiftRemoval: "Печать заканчивается вне смены, стол занят до снятия",
  combinedRemoval: "Снятие совмещено с обходом",
  pinned: "Интервал закреплён",
  manual: "Интервал выбран оператором",
  inProgress: "Печать начата",
  awaitingRemoval: "Исход зафиксирован",
};

export function scheduleDateTime(zone: string) {
  return new Intl.DateTimeFormat("ru-RU", {
    timeZone: zone,
    day: "numeric",
    month: "short",
    hour: "2-digit",
    minute: "2-digit",
  });
}

export function warehouseWallTime(date: Date, zone: string) {
  const parts = new Intl.DateTimeFormat("sv-SE", {
    timeZone: zone,
    year: "numeric",
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
    hourCycle: "h23",
  }).format(date);
  return parts.replace(" ", "T");
}

export function warehouseWallTimeToIso(value: string, zone: string, preferred?: string) {
  const naive = Date.parse(`${value}:00Z`);
  if (!Number.isFinite(naive)) return null;
  if (preferred && warehouseWallTime(new Date(preferred), zone) === value) return preferred;
  const hour = 3600000;
  const possible = [naive - 24 * hour, naive, naive + 24 * hour].map((probe) => {
    const displayed = warehouseWallTime(new Date(probe), zone);
    const offset = Date.parse(`${displayed}:00Z`) - probe;
    return naive - offset;
  });
  const match = possible
    .filter((estimate) => warehouseWallTime(new Date(estimate), zone) === value)
    .sort((left, right) => left - right)[0];
  return match === undefined ? null : new Date(match).toISOString();
}
