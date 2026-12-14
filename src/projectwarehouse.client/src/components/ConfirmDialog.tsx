import React from "react";
import type {ButtonProps, DialogProps} from "@mui/material";
import {useBackClosable} from "@/hooks/useBackClosable";
import {
  Button,
  CircularProgress,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
} from "@mui/material";

interface ConfirmDialogProps {
  open: boolean;
  onClose: () => void;
  onExited?: () => void;
  title: string;
  children?: React.ReactNode;
  onConfirm: () => void;
  isPending?: boolean;
  confirmText?: string;
  confirmColor?: ButtonProps["color"];
  confirmDisabled?: boolean;
  maxWidth?: DialogProps["maxWidth"];
}

function ConfirmDialog({
  open,
  onClose,
  onExited,
  title,
  children,
  onConfirm,
  isPending = false,
  confirmText = "Подтвердить",
  confirmColor = "primary",
  confirmDisabled = false,
  maxWidth = "xs",
}: ConfirmDialogProps) {
  useBackClosable(open, onClose, {blockBack: isPending});

  return (
    <Dialog
      open={open}
      onClose={isPending ? undefined : onClose}
      maxWidth={maxWidth}
      fullWidth
      slotProps={{
        transition: {onExited},
        paper: {sx: {pointerEvents: open ? undefined : "none"}},
      }}
    >
      <DialogTitle>{title}</DialogTitle>
      {children && <DialogContent>{children}</DialogContent>}
      <DialogActions>
        <Button onClick={onClose} disabled={isPending}>
          Отмена
        </Button>
        <Button
          color={confirmColor}
          variant="contained"
          onClick={onConfirm}
          disabled={isPending || confirmDisabled}
        >
          {isPending ? <CircularProgress size={20} color="inherit" /> : confirmText}
        </Button>
      </DialogActions>
    </Dialog>
  );
}

export default ConfirmDialog;
