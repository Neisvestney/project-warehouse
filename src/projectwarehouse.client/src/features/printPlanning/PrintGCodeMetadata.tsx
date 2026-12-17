import {Box, Stack, Tooltip, Typography} from "@mui/material";
import type {PrintPlateVersionDto} from "@/api/types.gen";

type Props = {
  metadata: PrintPlateVersionDto["gCodeMetadata"];
  outputCount?: number;
  durationMinutes?: number | null;
  layout?: "inline" | "grid";
  fileName?: string | null;
};

const number = new Intl.NumberFormat("ru-RU", {maximumFractionDigits: 2});

export default function PrintGCodeMetadata({
  metadata,
  outputCount,
  durationMinutes,
  layout = "inline",
  fileName,
}: Props) {
  const {
    estimatedPrintSeconds,
    filamentType,
    filamentWeightGrams,
    layerCount,
    layerHeightMm,
    profileName,
    slicer,
  } = metadata ?? {};
  const slicing = [
    slicer,
    profileName && `профиль «${profileName}»`,
    estimatedPrintSeconds != null && `оценка слайсера ${Math.ceil(estimatedPrintSeconds / 60)} мин`,
  ].filter(Boolean);
  const filament = [
    filamentType,
    filamentWeightGrams != null && `${number.format(filamentWeightGrams)} г`,
  ].filter(Boolean);
  const layers = [
    layerCount != null && `слоёв: ${layerCount}`,
    layerHeightMm != null && `слой ${number.format(layerHeightMm)} мм`,
  ].filter(Boolean);
  const metrics = [
    {label: "Время", value: durationMinutes != null ? `${durationMinutes} мин` : null},
    {label: "Материал", value: filamentType},
    {
      label: "Масса",
      value: filamentWeightGrams != null ? `${number.format(filamentWeightGrams)} г` : null,
    },
    {label: "Слои", value: layerCount != null ? number.format(layerCount) : null},
    {
      label: "Высота слоя",
      value: layerHeightMm != null ? `${number.format(layerHeightMm)} мм` : null,
    },
  ].filter(({value}) => value);
  const fileDescription = fileName ? slicing.join(" · ") : "";
  const details =
    layout === "grid" ? (fileName ? [] : slicing) : [...slicing, ...filament, ...layers];
  const perPart =
    metadata && outputCount && outputCount > 1
      ? [
          durationMinutes != null && `${number.format(durationMinutes / outputCount)} мин`,
          filamentWeightGrams != null && `${number.format(filamentWeightGrams / outputCount)} г`,
        ].filter(Boolean)
      : [];
  const showGrid = layout === "grid" && metrics.length > 0;
  if (!fileName && !showGrid && !details.length && !perPart.length) return null;

  return (
    <Stack spacing={0.5}>
      {fileName && (
        <Tooltip title={fileDescription} describeChild>
          <Typography
            variant="body2"
            color="text.secondary"
            tabIndex={fileDescription ? 0 : undefined}
            sx={{
              alignSelf: "flex-start",
              textDecoration: fileDescription ? "underline dotted" : undefined,
            }}
          >
            {fileName}
          </Typography>
        </Tooltip>
      )}
      {showGrid && (
        <Box
          component="dl"
          sx={{
            m: 0,
            p: 1.25,
            display: "grid",
            gridTemplateColumns: {
              xs: `repeat(${Math.min(metrics.length, 2)}, minmax(0, 1fr))`,
              sm: `repeat(${metrics.length}, minmax(0, 1fr))`,
            },
            gap: 1,
            border: 1,
            borderColor: "divider",
            borderRadius: 1,
            maxWidth: 720,
          }}
        >
          {metrics.map(({label, value}) => (
            <Box key={label}>
              <Typography component="dt" variant="caption" color="text.secondary">
                {label}
              </Typography>
              <Typography component="dd" variant="body2" sx={{m: 0, fontWeight: 600}}>
                {value}
              </Typography>
            </Box>
          ))}
        </Box>
      )}
      {!!details.length && (
        <Typography variant="body2" color="text.secondary">
          {details.join(" · ")}
        </Typography>
      )}
      {!!perPart.length && (
        <Typography variant="body2" color="text.secondary">
          В среднем на деталь: {perPart.join(" · ")}
        </Typography>
      )}
    </Stack>
  );
}
