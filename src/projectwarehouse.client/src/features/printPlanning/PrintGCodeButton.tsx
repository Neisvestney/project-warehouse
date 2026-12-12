import {Button} from "@mui/material";
import DownloadIcon from "@mui/icons-material/Download";
import {useMutation} from "@tanstack/react-query";
import {printPlatesDownloadGCode} from "@/api/sdk.gen";
import {saveBlob} from "@/utils/downloadUtils";

export default function PrintGCodeButton({
  versionId,
  fileName,
}: {
  versionId: string;
  fileName: string;
}) {
  const download = useMutation({
    mutationFn: async () => {
      const {data} = await printPlatesDownloadGCode({
        path: {id: versionId},
        parseAs: "blob",
        throwOnError: true,
      });
      saveBlob(data as unknown as Blob, fileName);
    },
  });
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
