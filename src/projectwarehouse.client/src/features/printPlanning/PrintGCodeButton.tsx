import {Button} from "@mui/material";
import DownloadIcon from "@mui/icons-material/Download";
import {useMutation} from "@tanstack/react-query";
import {printPlatesDownloadGCode, printRunsDownloadGCode} from "@/api/sdk.gen";
import {saveBlob} from "@/utils/downloadUtils";

export default function PrintGCodeButton({
  versionId,
  runId,
  fileName,
}: {
  versionId?: string | null;
  runId?: string | null;
  fileName: string | null;
}) {
  const download = useMutation({
    mutationFn: async () => {
      const id = versionId ?? runId;
      if (!id || !fileName) return;
      const get = versionId ? printPlatesDownloadGCode : printRunsDownloadGCode;
      const {data} = await get({
        path: {id},
        parseAs: "blob",
        throwOnError: true,
      });
      saveBlob(data as unknown as Blob, fileName);
    },
  });

  if ((!versionId && !runId) || !fileName) return null;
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
