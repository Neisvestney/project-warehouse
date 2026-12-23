import {useRef, useState} from "react";
import {
  Alert,
  Box,
  Button,
  Dialog,
  DialogTitle,
  DialogContent,
  DialogActions,
  Tab,
  Tabs,
  Typography,
} from "@mui/material";
import ScannerBlock from "@/components/ScannerBlock/ScannerBlock";
import {useHardwareScanner} from "@/hooks/useHardwareScanner";
import {useBackClosable} from "@/hooks/useBackClosable";
import type {resolveAssemblyScan} from "./resolveAssemblyScan";

interface Props {
  open: boolean;
  onClose: () => void;
  resolveCode: (barcode: string) => ReturnType<typeof resolveAssemblyScan>;
  onSelect: (id: string) => void;
}

export default function AssemblyScanDialog({open, onClose, resolveCode, onSelect}: Props) {
  useBackClosable(open, onClose);
  const pending = useRef<string | null>(null);
  const [hardware, setHardware] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const dialog = useRef<HTMLDivElement>(null);

  function scan(barcode: string) {
    if (
      !open ||
      pending.current ||
      !dialog.current ||
      dialog.current.closest('[aria-hidden="true"]')
    )
      return;
    const result = resolveCode(barcode);
    if ("error" in result) {
      setError(result.error);
      return;
    }
    pending.current = result.order.id;
    onClose();
  }

  function exited() {
    // Apply URL filters after the overlay's history entry closes.
    if (pending.current) onSelect(pending.current);
    pending.current = null;
    setError(null);
    setHardware(false);
  }

  return (
    <Dialog
      ref={dialog}
      open={open}
      onClose={onClose}
      fullWidth
      maxWidth="sm"
      slotProps={{transition: {onExited: exited}}}
    >
      <DialogTitle>Поиск заказа</DialogTitle>
      <DialogContent>
        {open && <HardwareListener onScan={scan} />}
        <Tabs
          value={hardware ? 1 : 0}
          onChange={(_, value) => {
            setHardware(value === 1);
            setError(null);
          }}
          sx={{mb: 2}}
        >
          <Tab label="Камера" />
          <Tab label="Сканер" />
        </Tabs>
        {error && (
          <Alert severity="error" sx={{mb: 2}} onClose={() => setError(null)}>
            {error}
          </Alert>
        )}
        {hardware ? (
          <>
            <Typography sx={{py: 3, textAlign: "center"}}>
              Наведите аппаратный сканер на код заказа или этикетку отправления
            </Typography>
            <Alert severity="info">
              Аппаратный сканер работает и в списке заданий на сборку, если ни одно задание не
              выбрано и все диалоги закрыты.
            </Alert>
          </>
        ) : (
          <Box sx={{height: 300}}>
            <ScannerBlock onScanned={scan} />
          </Box>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Закрыть</Button>
      </DialogActions>
    </Dialog>
  );
}

function HardwareListener({onScan}: {onScan: (barcode: string) => void}) {
  useHardwareScanner(({barcode}) => onScan(barcode));
  return null;
}
