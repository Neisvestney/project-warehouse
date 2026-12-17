import {Box, Typography} from "@mui/material";
import type {PrintShiftPlanSummary} from "@/api/types.gen";
import {profiles} from "./printShiftProfiles";
import {warehouseWallTime} from "./scheduleTime";

type Props = {
  current: PrintShiftPlanSummary | null;
  proposed?: PrintShiftPlanSummary;
  zone: string;
};
const number = new Intl.NumberFormat("ru-RU", {maximumFractionDigits: 1});

export default function PrintShiftComparison({current, proposed, zone}: Props) {
  if (!current && !proposed)
    return <Typography variant="body2">Сравните планы, чтобы увидеть прогноз.</Typography>;
  const time = (at: string) => warehouseWallTime(new Date(at), zone).slice(11);
  const items = new Map(
    [...(current?.removedKits ?? []), ...(proposed?.removedKits ?? [])].map((item) => [
      item.catalogItemId,
      item.catalogItemName,
    ]),
  );
  const row = (
    label: string,
    value: (p: PrintShiftPlanSummary) => string | number | null,
    key = label,
  ) => {
    const display = (plan: PrintShiftPlanSummary | null) => {
      const v = plan && value(plan);
      return typeof v === "number" ? number.format(v) : (v ?? "—");
    };
    return (
      <Box
        key={key}
        sx={{
          display: "grid",
          gridTemplateColumns: proposed ? "1.4fr 1fr 1fr" : "1.4fr 1fr",
          gap: 1,
          py: 0.75,
          borderBottom: 1,
          borderColor: "divider",
          typography: "body2",
          overflowWrap: "anywhere",
        }}
      >
        <Box color="text.secondary">{label}</Box>
        <Box sx={{textAlign: "right"}}>{display(current)}</Box>
        {proposed && <Box sx={{textAlign: "right", fontWeight: 600}}>{display(proposed)}</Box>}
      </Box>
    );
  };
  return (
    <Box>
      <StackHeader proposed={!!proposed} />
      {row("Рабочее время", (p) => time(p.period.start) + "–" + time(p.period.end))}
      {current?.breaks.length || proposed?.breaks.length
        ? row(
            "Перерывы",
            (p) => p.breaks.map((b) => time(b.start) + "–" + time(b.end)).join(", ") || null,
          )
        : null}
      {row("Загруженность", (p) => profiles[p.profile])}
      {row("Обходы", (p) => p.visits.length + p.pickups.length)}
      {row("Работа оператора, мин", (p) => p.laborMinutes)}
      {row("Последний обход до", (p) => {
        const end = [...p.visits, ...p.pickups]
          .map((v) => v.serviceEnd)
          .sort()
          .at(-1);
        return end ? time(end) : null;
      })}
      {row("Резерв по нормативу, мин", (p) => p.reserveMinutes)}
      {row("Запас после обходов, мин", (p) => {
        if (p.laborMinutes == null) return null;
        const from = Math.max(
          Date.parse(p.period.start),
          Date.parse(p.savedAt),
          ...[...p.visits, ...p.pickups].map((v) => Date.parse(v.serviceEnd)),
        );
        const breaks = p.breaks.reduce(
          (sum, b) => sum + Math.max(0, Date.parse(b.end) - Math.max(from, Date.parse(b.start))),
          0,
        );
        return Math.max(0, Date.parse(p.period.end) - from - breaks) / 60000;
      })}
      {row("Ночные запуски", (p) => p.nightStarts)}
      {row("Недобор к сроку", (p) => p.shortfall)}
      {row("Комплекты к снятию", (p) =>
        p.laborMinutes == null
          ? null
          : p.removedKits.reduce((total, item) => total + item.quantity, 0),
      )}
      {Array.from(items, ([id, name]) =>
        row(
          name ?? "Товар " + id.slice(0, 8),
          (p) =>
            p.laborMinutes == null
              ? null
              : (p.removedKits.find((item) => item.catalogItemId === id)?.quantity ?? 0),
          id,
        ),
      )}
    </Box>
  );
}

function StackHeader({proposed}: {proposed: boolean}) {
  return (
    <Box
      sx={{
        display: "grid",
        gridTemplateColumns: proposed ? "1.4fr 1fr 1fr" : "1.4fr 1fr",
        gap: 1,
        typography: "subtitle2",
        textAlign: "right",
      }}
    >
      <Box sx={{textAlign: "left"}}>Прогноз</Box>
      <span>Сейчас</span>
      {proposed && <span>После</span>}
    </Box>
  );
}
