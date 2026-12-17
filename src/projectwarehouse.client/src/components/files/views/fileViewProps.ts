import type {DataFileDto} from "@/api";
import type {UploadProgress} from "../FileUploadProgress";

/** Shared contract of the view layer. Pure display — no API access. */
export interface FileViewProps {
  file: DataFileDto;
  loading?: boolean;
  progress?: UploadProgress | null;
  disabled?: boolean;
  onDelete?: () => void;
  onReplace?: () => void;
  onOpen?: () => void;
}
