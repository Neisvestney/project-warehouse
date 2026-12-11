import {useState} from "react";
import {
  Alert,
  Button,
  Checkbox,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  Divider,
  FormControl,
  FormControlLabel,
  FormHelperText,
  FormLabel,
  Radio,
  RadioGroup,
} from "@mui/material";
import {ClampedIntegerField} from "@/components/form/ClampedIntegerField";
import {useBackClosable} from "@/hooks/useBackClosable";
import type {OrderLabelsGrouping} from "@/api/types.gen";

const GROUPING_KEY = "orders-labels-grouping";
const GROUPINGS: OrderLabelsGrouping[] = ["none", "article", "accountArticle"];

function loadGrouping(): OrderLabelsGrouping {
  const stored = localStorage.getItem(GROUPING_KEY);
  return GROUPINGS.find((g) => g === stored) ?? "none";
}

export interface LabelsPrintOptions {
  grouping: OrderLabelsGrouping;
  forceRegenerate: boolean;
  printAccountName: boolean;
  printArticle: boolean;
  smallArticle: boolean;
  copies: number;
}

interface DownloadLabelsDialogProps {
  open: boolean;
  isPending: boolean;
  hasMixedMarketplaces?: boolean;
  onClose: () => void;
  onConfirm: (options: LabelsPrintOptions) => void;
}

function DownloadLabelsDialog({
  open,
  isPending,
  hasMixedMarketplaces = false,
  onClose,
  onConfirm,
}: DownloadLabelsDialogProps) {
  const [grouping, setGrouping] = useState<OrderLabelsGrouping>(loadGrouping);
  // deliberately not remembered: a stuck flag would refetch from the marketplace on every print
  const [forceRegenerate, setForceRegenerate] = useState(false);
  const [printArticle, setPrintArticle] = useState(true);
  const [smallArticle, setSmallArticle] = useState(false);
  const [copies, setCopies] = useState(1);
  // follows the grouping rather than being remembered: account stacks are where the name matters
  const [printAccountName, setPrintAccountName] = useState(grouping === "accountArticle");

  function changeGrouping(value: OrderLabelsGrouping) {
    setGrouping(value);
    setPrintAccountName(value === "accountArticle");
    localStorage.setItem(GROUPING_KEY, value);
  }

  function resetFlags() {
    setForceRegenerate(false);
    setPrintArticle(true);
    setSmallArticle(false);
    setCopies(1);
    setPrintAccountName(grouping === "accountArticle");
  }

  useBackClosable(open, onClose, {blockBack: isPending});

  return (
    <Dialog
      open={open}
      onClose={isPending ? undefined : onClose}
      fullWidth
      maxWidth="xs"
      // resetting on close rather than on confirm keeps the checkbox intact while the request runs
      slotProps={{transition: {onExited: resetFlags}}}
    >
      <DialogTitle>Скачать этикетки</DialogTitle>
      <Divider />
      {hasMixedMarketplaces && (
        <Alert severity="info" sx={{borderRadius: 0}}>
          Выбраны заказы разных маркетплейсов. Этикетки могут отличаться по размеру и формату.
        </Alert>
      )}
      <DialogContent dividers sx={{display: "flex", flexDirection: "column", borderTop: 0}}>
        <ClampedIntegerField
          label="Количество копий"
          size="small"
          value={copies}
          max={200}
          onCommit={setCopies}
          disabled={isPending}
          sx={{mb: 2}}
        />
        <FormControlLabel
          disabled={isPending}
          control={
            <Checkbox checked={printArticle} onChange={(e) => setPrintArticle(e.target.checked)} />
          }
          label="Печатать артикул"
        />
        <FormControl sx={{mb: 2}}>
          <FormControlLabel
            disabled={!printArticle || isPending}
            control={
              <Checkbox
                checked={printArticle && smallArticle}
                onChange={(e) => setSmallArticle(e.target.checked)}
              />
            }
            label="Маленький артикул"
          />
          <FormHelperText>Только для этикеток Ozon ScanIt.</FormHelperText>
        </FormControl>
        <FormControl disabled={isPending}>
          <FormLabel id="labels-grouping-label">Группировать по</FormLabel>
          <RadioGroup
            aria-labelledby="labels-grouping-label"
            value={grouping}
            onChange={(e) => changeGrouping(e.target.value as OrderLabelsGrouping)}
          >
            <FormControlLabel value="none" control={<Radio />} label="Не группировать" />
            <FormControlLabel value="article" control={<Radio />} label="По артикулам" />
            <FormControlLabel
              value="accountArticle"
              control={<Radio />}
              label="По магазинам, затем по артикулам"
            />
          </RadioGroup>
        </FormControl>
        <FormControl disabled={isPending} sx={{mt: 2}}>
          <FormControlLabel
            control={
              <Checkbox
                checked={printAccountName}
                onChange={(e) => setPrintAccountName(e.target.checked)}
              />
            }
            label="Печатать название аккаунта"
          />
          <FormHelperText>
            Короткое название магазина, а если оно не задано — полное.
          </FormHelperText>
        </FormControl>
        <FormControl disabled={isPending} sx={{mt: 2}}>
          <FormControlLabel
            control={
              <Checkbox
                checked={forceRegenerate}
                onChange={(e) => setForceRegenerate(e.target.checked)}
              />
            }
            label="Перегенерировать этикетки"
          />
          <FormHelperText>
            Этикетки скачиваются с площадки заново и заменяют сохранённые. Работает только для
            заказов в статусе «Ожидает отгрузки».
          </FormHelperText>
        </FormControl>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={isPending}>
          Отмена
        </Button>
        <Button
          variant="contained"
          loading={isPending}
          onClick={() =>
            onConfirm({
              grouping,
              forceRegenerate,
              printAccountName,
              printArticle,
              smallArticle: printArticle && smallArticle,
              copies,
            })
          }
        >
          Скачать
        </Button>
      </DialogActions>
    </Dialog>
  );
}

export default DownloadLabelsDialog;
