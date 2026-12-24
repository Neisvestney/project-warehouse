import {useMemo, useState} from "react";
import {
  Accordion,
  AccordionDetails,
  AccordionSummary,
  Alert,
  Box,
  Button,
  Chip,
  CircularProgress,
  IconButton,
  Stack,
  Tooltip,
  Typography,
} from "@mui/material";
import ExpandMoreIcon from "@mui/icons-material/ExpandMore";
import PrintIcon from "@mui/icons-material/Print";
import AddIcon from "@mui/icons-material/Add";
import SaveIcon from "@mui/icons-material/Save";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {useSnackbar} from "notistack";
import {
  stocktakesGetNodeStockOptions,
  stocktakesGetNodeStockQueryKey,
  stocktakesSyncNodeItemsMutation,
} from "@/api/@tanstack/react-query.gen";
import {extractErrorMessage} from "@/utils/errorUtils";
import {openStocktakeNodePrintPage} from "@/utils/printUtils";
import PrintQuantityMenu from "@/components/print/PrintQuantityMenu";
import {formatStoragePlaceNodeName} from "@/components/shared/nodePathUtils";
import StocktakeAddItemModal from "@/components/stocktakes/StocktakeAddItemModal";
import StocktakeCountRows from "@/components/stocktakes/StocktakeCountRows";
import SearchInput from "@/components/SearchInput";
import {matchesStocktakeItem} from "@/components/stocktakes/stocktakeUtils";
import {toSearchTokens} from "@/utils/searchUtils";
import type {DraftRow} from "@/components/stocktakes/stocktakeDraft";
import {
  buildDraftRows,
  compareDraftRows,
  draftToRequest,
  hasDifferences,
  rowKey,
} from "@/components/stocktakes/stocktakeDraft";
import type {StocktakeDto, StocktakeNodeDto} from "@/api/types.gen";

type RowEdit = Partial<Pick<DraftRow, "counted" | "notes">>;

interface StocktakeNodeAccordionProps {
  stocktake: StocktakeDto;
  node: StocktakeNodeDto;
  canEdit: boolean;
  onUpdated: (updated: StocktakeDto) => void;
  onOpenCatalogItem: (id: string) => void;
}

function StocktakeNodeAccordion({
  stocktake,
  node,
  canEdit,
  onUpdated,
  onOpenCatalogItem,
}: StocktakeNodeAccordionProps) {
  const queryClient = useQueryClient();
  const {enqueueSnackbar} = useSnackbar();
  const [expanded, setExpanded] = useState(false);
  const [search, setSearch] = useState("");
  const [addOpen, setAddOpen] = useState(false);
  const [printAnchor, setPrintAnchor] = useState<HTMLElement | null>(null);

  // Unsaved work is kept apart from server data, so a refetch refreshes the baseline
  // without wiping what the operator typed
  const [edits, setEdits] = useState<Record<string, RowEdit>>({});
  const [added, setAdded] = useState<DraftRow[]>([]);
  const [removed, setRemoved] = useState<string[]>([]);

  const stockQuery = useQuery({
    ...stocktakesGetNodeStockOptions({path: {id: stocktake.id, nodeId: node.storagePlaceNodeId}}),
    enabled: expanded,
  });

  const stock = stockQuery.data;

  const baseline = useMemo(() => (stock ? buildDraftRows(node, stock) : null), [stock, node]);

  const rows = useMemo(() => {
    if (!baseline) return null;
    return [...baseline, ...added]
      .filter((row) => !removed.includes(row.key))
      .map((row) => ({...row, ...edits[row.key]}))
      .sort(compareDraftRows);
  }, [baseline, added, removed, edits]);

  const dirty = Object.keys(edits).length > 0 || added.length > 0 || removed.length > 0;

  const resetDraft = () => {
    setEdits({});
    setAdded([]);
    setRemoved([]);
  };

  const mutation = useMutation({
    ...stocktakesSyncNodeItemsMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (data) => {
      onUpdated(data);
      resetDraft();
      void queryClient.invalidateQueries({
        queryKey: stocktakesGetNodeStockQueryKey({
          path: {id: stocktake.id, nodeId: node.storagePlaceNodeId},
        }),
      });
      enqueueSnackbar("Ячейка сохранена", {variant: "success"});
    },
    onError: (err) =>
      enqueueSnackbar(extractErrorMessage(err) || "Не удалось сохранить подсчёт", {
        variant: "error",
      }),
  });

  const patchRow = (key: string, patch: RowEdit) => {
    setEdits((prev) => ({...prev, [key]: {...prev[key], ...patch}}));
  };

  const removeRow = (key: string) => {
    setAdded((prev) => prev.filter((r) => r.key !== key));
    setRemoved((prev) => (prev.includes(key) ? prev : [...prev, key]));
  };

  const handleAdd = (row: Omit<DraftRow, "key" | "expected" | "notes" | "isArchived">) => {
    const key = rowKey(row.kind, row.catalogItemId, row.inventoryNumber);
    setAddOpen(false);
    if (rows?.some((r) => r.key === key)) {
      enqueueSnackbar("Такая позиция уже есть в списке", {variant: "info"});
      return;
    }
    setRemoved((prev) => prev.filter((k) => k !== key));

    // Re-adding a row that exists in the baseline must restore it, not push a second copy
    if (baseline?.some((r) => r.key === key)) {
      patchRow(key, {counted: row.counted});
      return;
    }
    setAdded((prev) => [...prev, {...row, key, isArchived: false, expected: 0, notes: ""}]);
  };

  const differencesCount = rows?.filter((r) => r.counted !== r.expected).length ?? 0;
  const searchTokens = toSearchTokens(search);
  const visibleRows =
    rows && searchTokens.length > 0
      ? rows.filter((row) => matchesStocktakeItem(row, searchTokens))
      : rows;

  return (
    <Accordion expanded={expanded} onChange={(_, v) => setExpanded(v)} disableGutters>
      <AccordionSummary expandIcon={<ExpandMoreIcon />}>
        <Stack
          direction="row"
          sx={{alignItems: "center", flexGrow: 1, flexWrap: "wrap", gap: 1, pr: {xs: 1, sm: 2}}}
        >
          <Typography sx={{flexGrow: 1, minWidth: 0, overflowWrap: "anywhere"}}>
            {formatStoragePlaceNodeName(node.nodePath)}
          </Typography>
          {rows && differencesCount > 0 && (
            <Chip label={`Расхождений: ${differencesCount}`} size="small" color="warning" />
          )}
          {node.items.length > 0 && <Chip label={`${node.items.length} поз.`} size="small" />}
          {dirty && <Chip label="Не сохранено" size="small" color="info" variant="outlined" />}
          {stocktake.status === "inProgress" && (
            <Tooltip title="Печать бланка">
              <IconButton
                size="small"
                onClick={(e) => {
                  // The summary toggles the accordion on click
                  e.stopPropagation();
                  setPrintAnchor(e.currentTarget);
                }}
                onFocus={(e) => e.stopPropagation()}
              >
                <PrintIcon fontSize="small" />
              </IconButton>
            </Tooltip>
          )}
        </Stack>
      </AccordionSummary>
      <PrintQuantityMenu
        anchorEl={printAnchor}
        onClose={() => setPrintAnchor(null)}
        onPrint={(withQuantity) =>
          openStocktakeNodePrintPage(stocktake.id, node.storagePlaceNodeId, withQuantity)
        }
        quantityLabel="Учёт"
      />
      <AccordionDetails sx={{px: {xs: 1, sm: 2}}}>
        {stockQuery.isLoading || !rows ? (
          <Box sx={{display: "flex", justifyContent: "center", py: 3}}>
            <CircularProgress size={28} />
          </Box>
        ) : (
          <Stack spacing={2}>
            {(rows.length > 0 || search) && (
              <SearchInput
                label="Поиск позиции в ячейке"
                placeholder="Название или инвентарный номер"
                value={search}
                onChange={setSearch}
              />
            )}
            {rows.length === 0 ? (
              <Alert severity="info">
                В ячейке ничего не числится. Если товар всё же найден — добавьте его как излишек.
              </Alert>
            ) : visibleRows?.length ? (
              <StocktakeCountRows
                rows={visibleRows}
                canEdit={canEdit}
                disabled={mutation.isPending}
                onPatch={patchRow}
                onRemove={removeRow}
                onOpenCatalogItem={onOpenCatalogItem}
              />
            ) : (
              <Typography variant="body2" color="text.secondary">
                Позиции не найдены.
              </Typography>
            )}

            {hasDifferences(rows) && (
              <Alert severity="warning">
                Позиции с расхождением будут скорректированы при завершении инвентаризации.
              </Alert>
            )}

            {canEdit && (
              <Stack
                direction={{xs: "column-reverse", sm: "row"}}
                spacing={1}
                sx={{
                  justifyContent: "flex-end",
                  position: "sticky",
                  bottom: 0,
                  // Above outlined input labels, which carry their own z-index
                  zIndex: 2,
                  mx: {xs: -1, sm: -2},
                  px: {xs: 1, sm: 2},
                  pt: 1,
                  pb: "calc(8px + env(safe-area-inset-bottom))",
                  bgcolor: "background.paper",
                  borderTop: 1,
                  borderColor: "divider",
                }}
              >
                <Button
                  size="small"
                  startIcon={<AddIcon />}
                  onClick={() => setAddOpen(true)}
                  disabled={mutation.isPending}
                >
                  Добавить товар (излишек)
                </Button>
                <Button
                  size="small"
                  variant="contained"
                  startIcon={<SaveIcon />}
                  disabled={!dirty || mutation.isPending}
                  loading={mutation.isPending}
                  onClick={() =>
                    mutation.mutate({
                      path: {id: stocktake.id, nodeId: node.storagePlaceNodeId},
                      body: draftToRequest(rows),
                    })
                  }
                >
                  Сохранить
                </Button>
              </Stack>
            )}
          </Stack>
        )}
      </AccordionDetails>

      <StocktakeAddItemModal open={addOpen} onClose={() => setAddOpen(false)} onAdd={handleAdd} />
    </Accordion>
  );
}

export default StocktakeNodeAccordion;
