import {useCallback, useRef, useState} from "react";
import {Capacitor} from "@capacitor/core";
import {
  Alert,
  Button,
  CircularProgress,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  LinearProgress,
  Stack,
  Typography,
  useMediaQuery,
  useTheme,
} from "@mui/material";
import {useMutation, useQueryClient} from "@tanstack/react-query";
import {
  ordersAddFulfillmentMutation,
  ordersBatchFulfillMutation,
  ordersGetByIdQueryKey,
} from "@/api/@tanstack/react-query.gen";
import type {
  AddFulfillmentBundleComponentRequest,
  AddFulfillmentRequest,
  AssemblyTaskBoxComponentDto,
  BatchFulfillFailedItem,
  UnitInventoryItemDto,
} from "@/api/types.gen";
import {ClampedIntegerField} from "@/components/form/ClampedIntegerField";
import {countFulfilledQty} from "@/components/orders/orderAssemblyUtils";
import {formatStoragePlaceNodeName} from "@/components/shared/nodePathUtils";
import {useStorageNodeBarcode} from "@/components/shared/useStorageNodeBarcode";
import {useBackClosable} from "@/hooks/useBackClosable";
import {useDefaultStorageNode} from "@/hooks/useDefaultStorageNode";
import {useHardwareScanner} from "@/hooks/useHardwareScanner";
import {useNodeItemCount} from "@/hooks/useNodeItemCount";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {extractErrorMessage, resolveErrorMessage} from "@/utils/errorUtils";
import {
  ComponentRow,
  TodoRegistryProvider,
  UnfilledCounter,
} from "@/components/orders/assembly/ComponentRow";
import {NO_PICKS, type CompositionPicks} from "@/components/orders/assembly/compositionPicks";
import {
  CellScanTargetsContext,
  type CellScanTargets,
} from "@/components/orders/assembly/cellScanTargets";
import {
  EMPTY_STATUS,
  isComplete,
  isShort,
  type SlotStatus,
} from "@/components/orders/assembly/fulfillmentStatus";
import {useTodoRegistry} from "@/components/orders/assembly/todoRegistry";
import {
  NodeControl,
  UnitPicker,
  type NodePick,
} from "@/components/orders/assembly/FulfillmentControls";
import {BundleTree} from "@/components/orders/assembly/FulfillmentTree";
import {LAST_PICKS_QUERY_KEY} from "@/components/orders/assembly/lastPicks";
import {VariationChain} from "@/components/orders/assembly/VariationChain";
import {chainLeaf, type VariantStep} from "@/components/orders/assembly/variationOptions";
import {useAssemblyOrderRefresh} from "./assemblyOrderRefresh";

interface AddFulfillmentDialogProps {
  open: boolean;
  onClose: () => void;
  orderId: string;
  warehouseId: string;
  taskId: string;
  taskBoxId: string;
  component: AssemblyTaskBoxComponentDto;
  boxLabel?: string;
}

function AddFulfillmentDialog({open, ...props}: AddFulfillmentDialogProps) {
  const theme = useTheme();
  const fullScreen = useMediaQuery(theme.breakpoints.down("sm"));
  // The content is unmounted only after the exit animation; that is what resets the built fulfillment.
  const [shownOpen, releaseShown] = useRetainedValue(open || null);

  useBackClosable(open, props.onClose);

  return (
    <Dialog
      open={open}
      onClose={props.onClose}
      maxWidth="sm"
      fullWidth
      fullScreen={fullScreen}
      slotProps={{
        transition: {onExited: releaseShown},
        paper: {sx: {pointerEvents: open ? undefined : "none"}},
      }}
    >
      {shownOpen && <AddFulfillmentContent {...props} open={open} />}
    </Dialog>
  );
}

function AddFulfillmentContent({
  open,
  onClose,
  orderId,
  warehouseId,
  taskId,
  taskBoxId,
  component,
  boxLabel,
}: AddFulfillmentDialogProps) {
  const queryClient = useQueryClient();
  const {refreshOrder} = useAssemblyOrderRefresh();
  const {registry, scrollToFirst} = useTodoRegistry();

  const [chain, setChain] = useState<VariantStep[]>([]);
  const [override, setOverride] = useState<NodePick | null>(null);
  const [unitItem, setUnitItem] = useState<UnitInventoryItemDto | null>(null);
  const [bundleEntries, setBundleEntries] = useState<AddFulfillmentBundleComponentRequest[]>([]);
  const [bundleStatus, setBundleStatus] = useState<SlotStatus>(EMPTY_STATUS);
  const [bundlePicks, setBundlePicks] = useState<CompositionPicks>(NO_PICKS);
  const [error, setError] = useState<string | null>(null);
  const [scanError, setScanError] = useState<string | null>(null);
  const [failedItems, setFailedItems] = useState<BatchFulfillFailedItem[]>([]);
  const submittingRef = useRef(false);
  const contentRef = useRef<HTMLDivElement>(null);
  const [scanTargets] = useState<CellScanTargets>(() => new Map());
  const resolveStorageNode = useStorageNodeBarcode(
    warehouseId,
    open && Capacitor.isPluginAvailable("AtolScanner"),
  );

  const isVariation = component.catalogItemType === "variation";
  const leaf = chainLeaf(chain);
  const effectiveType = isVariation ? (leaf?.type ?? null) : component.catalogItemType;
  const effectiveItemId = isVariation ? (leaf?.id ?? null) : component.catalogItemId;

  const fulfilled = countFulfilledQty(component.fulfillments);
  const remaining = Math.max(1, component.quantity - fulfilled);
  const [quantity, setQuantity] = useState(remaining);

  const defaultNode = useDefaultStorageNode(warehouseId, effectiveType === "standard");
  const node =
    override ??
    (defaultNode
      ? {nodeId: defaultNode.nodeId, nodePath: formatStoragePlaceNodeName(defaultNode.nodePath)}
      : null);

  const available = useNodeItemCount(node?.nodeId, effectiveItemId);
  const nodeReady = !!node && !isShort(available, quantity);

  const handleBundleChange = useCallback(
    (entries: AddFulfillmentBundleComponentRequest[], status: SlotStatus) => {
      setBundleEntries(entries);
      setBundleStatus(status);
    },
    [],
  );

  const mutation = useMutation({
    ...ordersAddFulfillmentMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      void refreshOrder(orderId, taskId);
      queryClient.invalidateQueries({queryKey: ordersGetByIdQueryKey({path: {id: orderId}})});
      queryClient.invalidateQueries({queryKey: LAST_PICKS_QUERY_KEY});
      onClose();
    },
    onError: (e) => setError(extractErrorMessage(e)),
    onSettled: () => {
      submittingRef.current = false;
    },
  });

  const batchMutation = useMutation({
    ...ordersBatchFulfillMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (data) => {
      void refreshOrder(orderId, taskId);
      queryClient.invalidateQueries({queryKey: ordersGetByIdQueryKey({path: {id: orderId}})});
      queryClient.invalidateQueries({queryKey: LAST_PICKS_QUERY_KEY});
      if (data.failedItems.length === 0) onClose();
      else setFailedItems(data.failedItems);
    },
    onError: (e) => setError(extractErrorMessage(e)),
    onSettled: () => {
      submittingRef.current = false;
    },
  });

  // Bundle and Unit fulfillments count as one piece each, so quantity is the number of copies sent.
  const countsAsOne = effectiveType === "bundle" || effectiveType === "unit";
  const addingNow = effectiveType === "unit" ? 1 : quantity;

  const canSubmit =
    (!isVariation || !!leaf) &&
    (effectiveType === "standard"
      ? nodeReady && quantity > 0
      : effectiveType === "unit"
        ? !!unitItem
        : effectiveType === "bundle"
          ? isComplete(bundleStatus)
          : false);

  function buildRequest(): AddFulfillmentRequest {
    const resolved = isVariation ? {resolvedCatalogItemId: leaf?.id ?? null} : {};
    if (effectiveType === "unit" && unitItem) {
      return {
        sourceNodeId: unitItem.nodeId,
        quantity: 0,
        unitInventoryItemId: unitItem.id,
        ...resolved,
      };
    }
    if (effectiveType === "bundle") {
      return {sourceNodeId: null, quantity: 0, bundleComponents: bundleEntries, ...resolved};
    }
    return {sourceNodeId: node?.nodeId ?? null, quantity, ...resolved};
  }

  function handleSubmit() {
    if (submittingRef.current || !canSubmit) return;
    submittingRef.current = true;
    setError(null);
    setScanError(null);
    setFailedItems([]);

    const fulfillment = buildRequest();

    if (countsAsOne && addingNow > 1) {
      const items = Array.from({length: addingNow}, () => ({
        orderId,
        taskId,
        taskBoxId,
        componentId: component.id,
        fulfillment,
      }));
      batchMutation.mutate({
        body: {items, autoCompleteTasks: false, allowPartialSuccess: false},
      });
      return;
    }

    mutation.mutate({
      path: {id: orderId, taskId, tbid: taskBoxId, cid: component.id},
      body: fulfillment,
    });
  }

  const isPending = mutation.isPending || batchMutation.isPending;
  const leftAfter = component.quantity - fulfilled - addingNow;

  useHardwareScanner(({barcode}) => {
    const content = contentRef.current;
    if (!open || isPending || submittingRef.current || !content) return;
    if (content.closest('[aria-hidden="true"]')) return;

    const targets = [...scanTargets].filter(
      ([button]) => !button.disabled && button.getClientRects().length > 0,
    );
    if (targets.length !== 1) return;

    const {node, error} = resolveStorageNode(barcode);
    setScanError(error ?? null);
    if (node) targets[0][1](node);
  });

  return (
    <>
      <DialogTitle sx={{pb: 1}}>
        <Stack spacing={0.75}>
          <Typography variant="h6">{component.catalogItemName}</Typography>
          {boxLabel && (
            <Typography variant="caption" color="text.secondary">
              {boxLabel}
            </Typography>
          )}
          <Stack direction="row" spacing={1.5} sx={{alignItems: "center"}}>
            <Typography variant="caption" sx={{whiteSpace: "nowrap"}}>
              собрано {fulfilled} из {component.quantity}
            </Typography>
            {/* Intent, not validity: tying the buffer to canSubmit makes the bar flap while the
                composition tree and the cell stock are still loading. */}
            <LinearProgress
              variant="buffer"
              value={(fulfilled / component.quantity) * 100}
              valueBuffer={((fulfilled + addingNow) / component.quantity) * 100}
              sx={{
                flexGrow: 1,
                height: 6,
                borderRadius: 3,
                // The dashed tail animates and the bars ease between values; both read as flicker here.
                "& .MuiLinearProgress-dashed": {animation: "none", backgroundImage: "none"},
                "& .MuiLinearProgress-bar": {transition: "none"},
              }}
            />
            <Typography variant="caption" color="text.secondary" sx={{whiteSpace: "nowrap"}}>
              добавляем {addingNow}
            </Typography>
          </Stack>
        </Stack>
      </DialogTitle>

      <DialogContent ref={contentRef}>
        <TodoRegistryProvider registry={registry}>
          <Stack spacing={1.5} sx={{mt: 1}}>
            {isVariation && (
              <VariationChain
                rootCatalogItemId={component.catalogItemId}
                chain={chain}
                onChange={(next) => {
                  setChain(next);
                  setOverride(null);
                  setUnitItem(null);
                  setBundleEntries([]);
                  setBundleStatus(EMPTY_STATUS);
                  setBundlePicks(NO_PICKS);
                  setScanError(null);
                }}
              />
            )}

            {effectiveType === "standard" && effectiveItemId && (
              <ComponentRow
                name={component.catalogItemName}
                catalogItemType="standard"
                status={{filled: nodeReady ? 1 : 0, total: 1}}
                summary={
                  <CellScanTargetsContext value={scanTargets}>
                    <NodeControl
                      warehouseId={warehouseId}
                      catalogItemId={effectiveItemId}
                      node={node}
                      isDefault={!override && !!defaultNode}
                      available={available}
                      needQty={quantity}
                      onSelect={(picked) => {
                        setOverride(picked);
                        setScanError(null);
                      }}
                    />
                  </CellScanTargetsContext>
                }
              />
            )}

            {effectiveType === "unit" && effectiveItemId && (
              <ComponentRow
                name={component.catalogItemName}
                catalogItemType="unit"
                status={{filled: unitItem ? 1 : 0, total: 1}}
                active={!unitItem}
              >
                <UnitPicker
                  catalogItemId={effectiveItemId}
                  warehouseId={warehouseId}
                  value={unitItem}
                  onChange={setUnitItem}
                />
              </ComponentRow>
            )}

            {effectiveType === "bundle" && effectiveItemId && (
              <CellScanTargetsContext value={scanTargets}>
                <BundleTree
                  key={effectiveItemId}
                  catalogItemId={effectiveItemId}
                  warehouseId={warehouseId}
                  needTimes={addingNow}
                  picks={bundlePicks}
                  onPicksChange={(update) => {
                    setBundlePicks(update);
                    setScanError(null);
                  }}
                  onChange={handleBundleChange}
                />
              </CellScanTargetsContext>
            )}

            {effectiveType && effectiveType !== "unit" && (
              <QuantityField
                label={effectiveType === "bundle" ? "Комплектов сейчас" : "Количество"}
                value={quantity}
                max={remaining}
                onChange={setQuantity}
              />
            )}

            {scanError && <Alert severity="error">{scanError}</Alert>}
            {error && <Alert severity="error">{error}</Alert>}
            {failedItems.length > 0 && (
              <Alert severity="error">
                <Typography variant="body2" sx={{mb: 0.5}}>
                  Удалось собрать {addingNow - failedItems.length} из {addingNow}:
                </Typography>
                {failedItems.map((f, i) => (
                  <Typography key={i} variant="caption" sx={{display: "block"}}>
                    • {resolveErrorMessage(f.error)}
                  </Typography>
                ))}
              </Alert>
            )}
          </Stack>
        </TodoRegistryProvider>
      </DialogContent>

      <DialogActions sx={{gap: 1}}>
        {effectiveType === "bundle" && !isComplete(bundleStatus) ? (
          <UnfilledCounter status={bundleStatus} onJump={scrollToFirst} />
        ) : (
          canSubmit &&
          leftAfter > 0 && (
            <Typography variant="caption" color="text.secondary">
              останется {leftAfter}
            </Typography>
          )
        )}
        <Stack direction="row" spacing={1} sx={{ml: "auto"}}>
          <Button onClick={onClose} disabled={isPending}>
            Отмена
          </Button>
          <Button variant="contained" onClick={handleSubmit} disabled={isPending || !canSubmit}>
            {isPending ? (
              <CircularProgress size={20} color="inherit" />
            ) : remaining > 1 ? (
              `Добавить ${addingNow} из ${remaining}`
            ) : (
              "Добавить"
            )}
          </Button>
        </Stack>
      </DialogActions>
    </>
  );
}

interface QuantityFieldProps {
  label: string;
  value: number;
  max: number;
  onChange: (value: number) => void;
}

/** Partial assembly is normal: take what the cell holds now, come back for the rest. */
function QuantityField({label, value, max, onChange}: QuantityFieldProps) {
  return (
    <Stack spacing={0.5}>
      <Stack direction="row" spacing={1} sx={{alignItems: "center"}}>
        <ClampedIntegerField
          label={label}
          size="small"
          value={value}
          max={max}
          onCommit={onChange}
          sx={{width: 160}}
        />
        {max > 1 && value !== max && (
          <Button size="small" variant="outlined" onClick={() => onChange(max)}>
            Все {max}
          </Button>
        )}
      </Stack>
      {max > 1 && value < max && (
        <Typography variant="caption" color="text.secondary">
          Остальное можно добавить позже — другим заходом, из другой ячейки.
        </Typography>
      )}
    </Stack>
  );
}

export type {AddFulfillmentDialogProps};
export default AddFulfillmentDialog;
