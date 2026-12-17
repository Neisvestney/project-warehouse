import {useState} from "react";
import {fileUploadFetch} from "@/services/fileUploadFetch";
import type {UploadProgress} from "../FileUploadProgress";

export function useUploadProgress() {
  const [progress, setProgress] = useState<UploadProgress | null>(null);

  async function trackUpload<T>(file: File, upload: (transport: typeof fetch) => Promise<T>) {
    let percent: number | null = null;
    let visible = false;
    const timer = window.setTimeout(() => {
      visible = true;
      setProgress({percent});
    }, 1000);

    try {
      return await upload(
        fileUploadFetch(file, (value) => {
          percent = value;
          if (visible) setProgress({percent});
        }),
      );
    } finally {
      visible = false;
      window.clearTimeout(timer);
      setProgress(null);
    }
  }

  return {progress, trackUpload};
}
