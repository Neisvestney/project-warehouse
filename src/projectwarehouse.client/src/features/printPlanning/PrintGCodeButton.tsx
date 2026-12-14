import {Button} from "@mui/material";
import DownloadIcon from "@mui/icons-material/Download";
import {usePrintGCodeDownload} from "./usePrintGCodeDownload";

export default function PrintGCodeButton({
  versionId,
  runId,
  fileName,
}: {
  versionId?: string | null;
  runId?: string | null;
  fileName: string | null;
}) {
  const {download, canDownload} = usePrintGCodeDownload({versionId, runId, fileName});

  if (!canDownload) return null;
  return (
    <Button
      size="small"
      loading={download.isPending}
      startIcon={<DownloadIcon />}
      onClick={() => download.mutate()}
    >
      Скачать G-code
    </Button>
  );
}
