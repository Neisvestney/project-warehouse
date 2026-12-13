import {Dialog, DialogTitle} from "@mui/material";
import type {ReactNode} from "react";
import {useBackClosable} from "@/hooks/useBackClosable";
import {useRetainedValue} from "@/hooks/useRetainedValue";

type Props<T extends NonNullable<unknown>> = {
  target: T | null;
  title: string;
  busy: boolean;
  onClose: () => void;
  urlDriven?: boolean;
  children: (target: T) => ReactNode;
};

export default function PrintFormDialog<T extends NonNullable<unknown>>({
  target,
  title,
  busy,
  onClose,
  urlDriven = false,
  children,
}: Props<T>) {
  const [shown, release] = useRetainedValue(target);
  useBackClosable(target !== null && !urlDriven, onClose, {blockBack: busy});

  return (
    <Dialog
      open={target !== null}
      onClose={busy ? undefined : onClose}
      fullWidth
      maxWidth="sm"
      slotProps={{
        transition: {onExited: release},
        paper: {sx: {pointerEvents: target !== null ? undefined : "none"}},
      }}
    >
      <DialogTitle>{title}</DialogTitle>
      {shown !== null && children(shown)}
    </Dialog>
  );
}
