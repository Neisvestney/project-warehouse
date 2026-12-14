import {useMutation} from "@tanstack/react-query";
import {printPlatesDownloadGCode, printRunsDownloadGCode} from "@/api/sdk.gen";
import {saveBlob} from "@/utils/downloadUtils";

type GCodeSource = {
  versionId?: string | null;
  runId?: string | null;
  fileName: string | null;
};

export function usePrintGCodeDownload({versionId, runId, fileName}: GCodeSource) {
  const id = versionId ?? runId;
  const download = useMutation({
    mutationFn: async () => {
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
  return {download, canDownload: !!id && !!fileName};
}
