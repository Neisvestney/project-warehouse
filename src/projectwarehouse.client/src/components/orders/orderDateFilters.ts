import {addDays, parseDateOnly, todayDateOnly, toDateOnly} from "@/utils/dateOnly";

const commonDateFields = {
  plannedShipment: "Плановая отгрузка",
  created: "Создание",
  confirmed: "Подтверждение",
  assemblyStarted: "Начало сборки",
  assembled: "Завершение сборки",
  shipped: "Фактическая отгрузка",
};

export const dateFields = {
  ...commonDateFields,
  effective: "Дата в календаре",
  inProcess: "Оформление на площадке",
  labelFetched: "Получение стикера",
  shipmentDate: "Срок отгрузки на площадке",
  shipmentDateWithoutDelay: "Рекомендуемая отгрузка",
  delivering: "Передача в доставку",
  statusSynced: "Последняя синхронизация",
};

export const commonFields = Object.keys(commonDateFields) as OrderDateField[];
export const fbsFields = Object.keys(dateFields) as OrderDateField[];
export const datePresets = {
  today: "Сегодня",
  tomorrow: "Завтра",
  yesterday: "Вчера",
  thisWeek: "Эта неделя",
  nextWeek: "Следующая неделя",
  thisMonth: "Этот месяц",
  lastMonth: "Прошлый месяц",
};

export type OrderDateField = keyof typeof dateFields;
export type OrderDatePreset = keyof typeof datePresets;
export interface OrderDateFilter {
  field: OrderDateField;
  preset?: OrderDatePreset;
  from?: string;
  to?: string;
}

export function dateBounds({preset, from, to}: OrderDateFilter, today = todayDateOnly()) {
  if (!preset) return {from, to};
  const date = parseDateOnly(today);
  if (preset === "thisWeek" || preset === "nextWeek") {
    const monday = addDays(today, (preset === "nextWeek" ? 7 : 0) - ((date.getDay() + 6) % 7));
    return {from: monday, to: addDays(monday, 6)};
  }
  if (preset === "thisMonth" || preset === "lastMonth") {
    const month = date.getMonth() - (preset === "lastMonth" ? 1 : 0);
    return {
      from: toDateOnly(new Date(date.getFullYear(), month, 1)),
      to: toDateOnly(new Date(date.getFullYear(), month + 1, 0)),
    };
  }
  const day = addDays(today, {today: 0, tomorrow: 1, yesterday: -1}[preset]);
  return {from: day, to: day};
}

export function orderDateQuery(filters: OrderDateFilter[], today: string) {
  const query: Partial<Record<`${OrderDateField}${"From" | "To"}`, string>> = {};
  for (const filter of filters) {
    const {from, to} = dateBounds(filter, today);
    if (from) query[`${filter.field}From`] = from;
    if (to) query[`${filter.field}To`] = to;
  }
  return query;
}

export function dateFilterLabel({field, preset, from, to}: OrderDateFilter) {
  const formatDateOnly = (value: string) => value.split("-").reverse().join(".");
  const range = preset
    ? datePresets[preset]
    : from && to
      ? from === to
        ? formatDateOnly(from)
        : `${formatDateOnly(from)} – ${formatDateOnly(to)}`
      : from
        ? `с ${formatDateOnly(from)}`
        : `по ${formatDateOnly(to!)}`;
  return `${dateFields[field]} · ${range}`;
}

export function encodeOrderDates(filters: OrderDateFilter[]) {
  return (
    filters
      .map(({field, preset, from, to}) => `${field}:${preset ?? `${from ?? ""}:${to ?? ""}`}`)
      .join(",") || null
  );
}

function validDate(value: string) {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(value) || value.startsWith("0000")) return false;
  const day = new Date(value);
  return Number.isFinite(day.getTime()) && day.toISOString().slice(0, 10) === value;
}

export function parseOrderDates(raw: string | null) {
  const filters: OrderDateFilter[] = [];
  for (const part of raw?.split(",") ?? []) {
    const [key, value, end, extra] = part.split(":");
    if (
      !Object.hasOwn(dateFields, key) ||
      filters.some((f) => f.field === key) ||
      extra !== undefined
    )
      continue;
    const field = key as OrderDateField;
    if (end === undefined && Object.hasOwn(datePresets, value)) {
      filters.push({field, preset: value as OrderDatePreset});
    } else if (
      end !== undefined &&
      (value || end) &&
      (!value || validDate(value)) &&
      (!end || validDate(end)) &&
      (!end || value <= end)
    ) {
      filters.push({field, from: value || undefined, to: end || undefined});
    }
  }
  return filters;
}
