import {useRef, type ReactNode} from "react";
import Button, {type ButtonProps} from "@mui/material/Button";
import AddPhotoAlternateOutlinedIcon from "@mui/icons-material/AddPhotoAlternateOutlined";
import FileUploadProgress, {type UploadProgress} from "../FileUploadProgress";

export interface FileInputProps {
  onChange: (files: File[]) => void;
  loading?: boolean;
  progress?: UploadProgress | null;
  disabled?: boolean;
  accept?: string;
  multiple?: boolean;
  label?: string;
}

interface AddFileInputProps extends FileInputProps {
  size?: ButtonProps["size"];
  startIcon?: ReactNode;
}

export default function AddFileInput({
  onChange,
  loading,
  progress,
  disabled,
  accept,
  multiple,
  label = "Добавить файл",
  size = "small",
  startIcon = <AddPhotoAlternateOutlinedIcon fontSize="small" />,
}: AddFileInputProps) {
  const inputRef = useRef<HTMLInputElement | null>(null);

  return (
    <>
      <Button
        variant="outlined"
        size={size}
        disabled={disabled || loading}
        startIcon={startIcon}
        loading={!!loading && !progress}
        loadingPosition="start"
        aria-label={label}
        aria-busy={loading}
        sx={{
          position: "relative",
          overflow: "hidden",
          ...(progress && {"& .MuiButton-startIcon": {visibility: "hidden"}}),
        }}
        onClick={() => inputRef.current?.click()}
      >
        <span style={{visibility: progress ? "hidden" : undefined}}>{label}</span>
        {progress && <FileUploadProgress {...progress} />}
      </Button>
      <input
        ref={inputRef}
        type="file"
        hidden
        accept={accept}
        multiple={multiple}
        onChange={(e) => {
          const files = Array.from(e.target.files ?? []);
          // reset so picking the same file twice in a row still fires change
          e.target.value = "";
          if (files.length > 0) onChange(files);
        }}
      />
    </>
  );
}
