import {Box, LinearProgress, Typography} from "@mui/material";

export interface UploadProgress {
  percent: number | null;
}

export default function FileUploadProgress({percent}: UploadProgress) {
  return (
    <Box
      component="span"
      sx={{
        position: "absolute",
        inset: 0,
        display: "grid",
        placeItems: "center",
        pointerEvents: "none",
      }}
    >
      <LinearProgress
        aria-label={percent === 100 ? "Обработка файла" : "Загрузка файла"}
        variant={percent === null ? "indeterminate" : "determinate"}
        value={percent ?? undefined}
        sx={{position: "absolute", bottom: 0, left: 0, right: 0}}
      />
      <Typography
        component="span"
        variant="caption"
        aria-hidden
        sx={{textAlign: "center", lineHeight: 1}}
      >
        {percent === null ? "Загрузка…" : `${percent}%`}
        {percent === 100 && (
          <Box component="span" sx={{display: "block", fontSize: "0.625rem"}}>
            Обработка…
          </Box>
        )}
      </Typography>
    </Box>
  );
}
