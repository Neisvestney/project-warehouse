import {Typography} from "@mui/material";
import type {PrintPlateVersionDto} from "@/api/types.gen";

type Props = {
  metadata: PrintPlateVersionDto["gCodeMetadata"];
  outputCount?: number;
  durationMinutes?: number | null;
};

const number = new Intl.NumberFormat("ru-RU", {maximumFractionDigits: 2});

export default function PrintGCodeMetadata({metadata, outputCount, durationMinutes}: Props) {
  if (!metadata) return null;

  const {
    estimatedPrintSeconds,
    filamentType,
    filamentWeightGrams,
    layerCount,
    layerHeightMm,
    profileName,
    slicer,
  } = metadata;
  const details = [
    slicer,
    profileName && `профиль «${profileName}»`,
    estimatedPrintSeconds != null && `оценка слайсера ${Math.ceil(estimatedPrintSeconds / 60)} мин`,
    filamentType,
    filamentWeightGrams != null && `${number.format(filamentWeightGrams)} г`,
    layerCount != null && `слоёв: ${layerCount}`,
    layerHeightMm != null && `слой ${number.format(layerHeightMm)} мм`,
  ].filter(Boolean);
  const perPart =
    outputCount && outputCount > 1
      ? [
          durationMinutes != null && `${number.format(durationMinutes / outputCount)} мин`,
          filamentWeightGrams != null && `${number.format(filamentWeightGrams / outputCount)} г`,
        ].filter(Boolean)
      : [];
  if (!details.length && !perPart.length) return null;

  return (
    <>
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
    </>
  );
}
