import {useLayoutEffect, useRef, useState} from "react";
import {
  Alert,
  Button,
  Box,
  Checkbox,
  CircularProgress,
  IconButton,
  MenuItem,
  Stack,
  TextField,
  Typography,
} from "@mui/material";
import RefreshIcon from "@mui/icons-material/Refresh";
import QrCodeScannerIcon from "@mui/icons-material/QrCodeScanner";
import {formatOrderNumber} from "@/components/orders/orderUtils";
import {useHardwareScanner} from "@/hooks/useHardwareScanner";
import AssemblyScanDialog from "./AssemblyScanDialog";
import {resolveAssemblyScan} from "./resolveAssemblyScan";
import PlaylistAddCheckIcon from "@mui/icons-material/PlaylistAddCheck";
import BulkBar, {type BulkAction} from "@/components/BulkBar";
import type {TableInfoStat} from "@/components/TableInfoBar";
import {getTaskProgress} from "@/components/orders/orderAssemblyUtils";
import {useDownloadLabelsAction} from "@/components/orders/marketplace/useDownloadLabelsAction";
import {NOUNS, pluralCount} from "@/utils/pluralUtils";
import {useQuery, useQueryClient} from "@tanstack/react-query";
import {ordersGetAllAssemblyOptions} from "@/api/@tanstack/react-query.gen";
import type {OrderDetailsDto} from "@/api/types.gen";
import {useHasPermission} from "@/hooks/usePermission";
import {useEntityWatch} from "@/hooks/useEntityWatch";
import {useRealtimeEvent} from "@/hooks/useRealtimeEvent";
import {useSilentRefresh} from "@/hooks/useSilentRefresh";
import {useSettledValue} from "@/hooks/useSettledValue";
import LoadingOverlay from "@/components/LoadingOverlay";
import {byOperation} from "@/utils/queryKeys";
import {CatalogItemDrawerHost} from "@/components/catalog/CatalogItemDrawerHost";
import AssemblyOrderAccordion from "./AssemblyOrderAccordion";
import {
  checkBatchEligibility,
  getBatchDisabledReason,
} from "@/components/orders/assembly/batchEligibility";
import BatchAssemblyDialog from "@/components/orders/assembly/BatchAssemblyDialog";
import type {SelectedTaskInfo} from "@/components/orders/assembly/batchGroups";
import PageGenericHeader from "@/components/PageGenericHeader.tsx";
import AppBreadcrumbs from "@/components/AppBreadcrumbs.tsx";
import FiltersBar from "@/components/FiltersBar.tsx";
import {useSyncedWithQueryState} from "@/hooks/useSyncedWithQueryState.ts";
import {useSyncedWithQueryAndStorageState} from "@/hooks/useSyncedWithQueryAndStorageState.ts";
import WarehousesSelect from "@/components/WarehousesSelect.tsx";
import SearchWithItemsInput from "@/components/catalog/SearchWithItemsInput";
import DocumentTagsFilter from "@/components/tags/DocumentTagsFilter";
import AssemblyOrderGroup from "./AssemblyOrderGroup";
import {
  ASSEMBLY_GROUPING_LABELS,
  ASSEMBLY_GROUPING_STORAGE_KEY,
  type AssemblyGrouping,
  groupAssemblyOrders,
  parseAssemblyGrouping,
} from "./assemblyGrouping";
import {AssemblyOrderRefreshProvider, useAssemblyOrderRefreshState} from "./assemblyOrderRefresh";
import {filterAssemblyOrders} from "./assemblyFilters";
import {
  EMPTY_TAG_FILTER,
  isTagFilterActive,
  parseTagFilter,
  serializeTagFilter,
  type TagFilter,
} from "@/features/tags";

const ASSEMBLY_ENTITY_ID = "00000000-0000-0000-0000-000000000000";
const ASSEMBLY_TAGS_STORAGE_KEY = "ordersAssembly.tags";

function OrdersAssemblyPage() {
  const canFulfill = useHasPermission(
    ["orders.assemble_assigned", "orders.edit", "orders.edit_assigned"],
    "any",
  );

  const [searchString, setSearchString] = useSyncedWithQueryState(
    "search",
    (q) => (typeof q === "string" ? q : ""),
    (v) => v || null,
  );

  const [warehouseId, setWarehouseId] = useSyncedWithQueryState(
    "warehouse",
    (q) => (typeof q === "string" ? q : null),
    (v) => v,
  );

  const [catalogItemIds, setCatalogItemIds] = useSyncedWithQueryState<string[]>(
    "item",
    (q) => (typeof q === "string" && q ? q.split(",").filter(Boolean) : []),
    (v) => v.join(",") || null,
  );

  // An empty filter is stored as "" rather than dropped, so a cleared filter is not restored from storage
  const [tagFilter, setTagFilter] = useSyncedWithQueryAndStorageState<TagFilter>(
    "tags",
    ASSEMBLY_TAGS_STORAGE_KEY,
    parseTagFilter,
    (v) => serializeTagFilter(v) ?? "",
  );

  const [grouping, setGrouping] = useSyncedWithQueryAndStorageState<AssemblyGrouping>(
    "group",
    ASSEMBLY_GROUPING_STORAGE_KEY,
    parseAssemblyGrouping,
    (v) => v,
  );

  const ordersQuery = useQuery({...ordersGetAllAssemblyOptions(), gcTime: 0});

  const allOrders = ordersQuery.data ?? [];
  const [orderIds, setOrderIds] = useSyncedWithQueryState<string[]>(
    "order",
    (q) => Array.from(new Set(q?.split(",").filter(Boolean))),
    (v) => v.join(",") || null,
  );
  const [scanOpen, setScanOpen] = useState(false);
  const [scanError, setScanError] = useState<string | null>(null);
  const [scanNumber, setScanNumber] = useState(0);
  // Hardware scans can arrive before the router commits the previous chip.
  const pendingOrderIds = useRef(orderIds);
  useLayoutEffect(() => {
    pendingOrderIds.current = orderIds;
  }, [orderIds]);

  function changeOrderIds(ids: string[]) {
    pendingOrderIds.current = ids;
    setOrderIds(ids);
  }
  const filters = {searchString, warehouseId, catalogItemIds, tagFilter, orderIds};
  const orders = filterAssemblyOrders(allOrders, filters);
  const expandScan = orders.length === 1 && orderIds.length ? scanNumber + 1 : 0;
  const extraChips = orderIds.map((id) => {
    const order = allOrders.find((o) => o.id === id);
    return {id, label: order ? "Заказ " + formatOrderNumber(order.number) : "Заказ вне списка"};
  });

  // No edit lock here on purpose: several assemblers on one order is the normal case, and they need
  // to see each other's fulfillments instead of a "being edited" banner.
  const queryClient = useQueryClient();
  const groups = groupAssemblyOrders(orders, grouping);
  const orderRefresh = useAssemblyOrderRefreshState();
  const {markSilent, showLoadingOverlay} = useSilentRefresh(
    ordersQuery.isFetching,
    ordersQuery.isLoading,
  );

  function refreshList() {
    void queryClient.invalidateQueries({queryKey: byOperation("ordersGetAllAssembly")});
  }

  useEntityWatch("orderAssembly", ASSEMBLY_ENTITY_ID, () => {
    markSilent();
    refreshList();
  });

  useRealtimeEvent("assemblyChanged", (_event, payload) => {
    if (payload.scope === "list") refreshList();
    else if (allOrders.some((o) => o.id === payload.orderId))
      void orderRefresh.refreshOrder(payload.orderId, payload.taskId);
  });

  const showLoading = ordersQuery.isLoading;

  const eligibilityMap = new Map<string, boolean>();
  for (const order of allOrders) {
    for (const task of order.assemblyTasks) {
      eligibilityMap.set(task.id, checkBatchEligibility(task));
    }
  }

  const [selectedTaskIds, setSelectedTaskIds] = useState<Set<string>>(new Set());
  const [batchDialogOpen, setBatchDialogOpen] = useState(false);

  function handleTaskCheckChange(_orderId: string, taskId: string, checked: boolean) {
    setSelectedTaskIds((prev) => {
      const next = new Set(prev);
      if (checked) next.add(taskId);
      else next.delete(taskId);
      return next;
    });
  }

  const visibleTaskIds = orders.flatMap((o) => o.assemblyTasks.map((t) => t.id));
  const visibleSelectedCount = visibleTaskIds.filter((id) => selectedTaskIds.has(id)).length;
  const allVisibleSelected =
    visibleTaskIds.length > 0 && visibleSelectedCount === visibleTaskIds.length;

  function handleToggleAllVisible() {
    setSelectedTaskIds((prev) => {
      const next = new Set(prev);
      for (const id of visibleTaskIds) {
        if (allVisibleSelected) next.delete(id);
        else next.add(id);
      }
      return next;
    });
  }

  // Selection survives the filters, so actions take hidden orders too. Counts still come from the
  // loaded list, not from selectedTaskIds, which can hold tasks that have since left the worklist.
  const selectedOrders = allOrders.filter((o) =>
    o.assemblyTasks.some((t) => selectedTaskIds.has(t.id)),
  );
  const labelOrders = selectedOrders.filter((o) => o.marketplaceOrder);
  const visibleOrderIds = new Set(orders.map((o) => o.id));
  const hiddenScans = allOrders.some((o) => orderIds.includes(o.id) && !visibleOrderIds.has(o.id));

  function resolveCode(barcode: string) {
    if (!ordersQuery.data)
      return {
        error: ordersQuery.isError
          ? "Не удалось загрузить заказы"
          : "Заказы ещё загружаются. Повторите сканирование",
      };
    return resolveAssemblyScan(allOrders, barcode);
  }

  function addOrder(id: string) {
    setScanError(null);
    const ids = pendingOrderIds.current;
    if (!ids.includes(id)) changeOrderIds([...ids, id]);
    setScanNumber((n) => n + 1);
  }

  useHardwareScanner(({barcode}) => {
    if (
      selectedOrders.length ||
      scanOpen ||
      document.querySelector('.MuiModal-root:not([aria-hidden="true"])')
    )
      return;
    const result = resolveCode(barcode);
    if ("error" in result) setScanError(result.error);
    else addOrder(result.order.id);
  });
  const hiddenSelectedCount = selectedOrders.filter((o) => !visibleOrderIds.has(o.id)).length;

  const batchTaskInfos: SelectedTaskInfo[] = [];
  for (const order of allOrders) {
    for (const task of order.assemblyTasks) {
      const eligible = eligibilityMap.get(task.id) ?? checkBatchEligibility(task);
      if (selectedTaskIds.has(task.id) && getBatchDisabledReason(task, eligible) === "") {
        batchTaskInfos.push({
          orderId: order.id,
          taskId: task.id,
          task,
          // список сборки отдаёт только заказы в статусе Assembly, до которого внешние не доходят
          warehouseId: order.warehouseId!,
          orderNumber: `#${order.number}`,
          postingNumber: order.marketplaceOrder?.postingNumber,
        });
      }
    }
  }

  // silent refreshes skip the gate, so a realtime patch lands in the stats at once
  const statsLoading = showLoading || showLoadingOverlay;
  const settledAllOrders = useSettledValue(ordersQuery.data, statsLoading) ?? [];
  const settledOrders = filterAssemblyOrders(settledAllOrders, filters);
  const listStats: TableInfoStat[] = (() => {
    const progress = settledOrders
      .flatMap((o) => o.assemblyTasks)
      .reduce(
        (acc, task) => {
          const {fulfilled, total} = getTaskProgress(task);
          return {fulfilled: acc.fulfilled + fulfilled, total: acc.total + total};
        },
        {fulfilled: 0, total: 0},
      );

    return [
      {
        key: "orders",
        label: "Заказов на сборке:",
        value: settledOrders.length.toLocaleString("ru-RU"),
      },
      {
        key: "positions",
        label: "Позиций:",
        value: `${progress.fulfilled.toLocaleString("ru-RU")} из ${progress.total.toLocaleString("ru-RU")}`,
      },
    ];
  })();

  const downloadLabels = useDownloadLabelsAction();

  const selectionActions: BulkAction[] =
    selectedOrders.length > 0
      ? [
          ...(canFulfill && batchTaskInfos.length > 0
            ? [
                {
                  key: "batchAssembly",
                  label: "Собрать задания",
                  icon: <PlaylistAddCheckIcon />,
                  count: batchTaskInfos.length,
                  primary: true,
                  onClick: () => setBatchDialogOpen(true),
                },
              ]
            : []),
          ...(labelOrders.length > 0
            ? [{...downloadLabels.getAction(labelOrders), count: labelOrders.length}]
            : []),
        ]
      : [];

  function renderOrder(order: OrderDetailsDto) {
    return (
      <AssemblyOrderAccordion
        expandScan={expandScan}
        key={order.id}
        order={order}
        canFulfill={canFulfill}
        selectedTaskIds={selectedTaskIds}
        onTaskCheckChange={handleTaskCheckChange}
        eligibilityMap={eligibilityMap}
      />
    );
  }

  return (
    <CatalogItemDrawerHost>
      <AssemblyOrderRefreshProvider value={orderRefresh}>
        <Stack spacing={2}>
          <AppBreadcrumbs
            path={[{name: "Операции", link: "/operations"}, {name: "Сборка заказов"}]}
          />
          <PageGenericHeader
            title={"Сборка заказов"}
            actions={
              <Button
                variant="outlined"
                startIcon={<QrCodeScannerIcon />}
                onClick={() => {
                  setScanError(null);
                  setScanOpen(true);
                }}
              >
                Сканировать
              </Button>
            }
            refresh={
              <IconButton
                color="inherit"
                onClick={() => void ordersQuery.refetch()}
                disabled={ordersQuery.isFetching}
              >
                <RefreshIcon />
              </IconButton>
            }
          >
            <SearchWithItemsInput
              extraChips={extraChips}
              onExtraChipsChange={changeOrderIds}
              text={searchString}
              onTextChange={setSearchString}
              itemIds={catalogItemIds}
              onItemIdsChange={setCatalogItemIds}
              sx={{flexGrow: 1}}
            />
          </PageGenericHeader>
          {scanError && (
            <Alert severity="error" onClose={() => setScanError(null)}>
              {scanError}
            </Alert>
          )}
          {hiddenScans && (
            <Alert
              severity="warning"
              action={
                <Button
                  color="inherit"
                  onClick={() => {
                    setWarehouseId(null);
                    setTagFilter(EMPTY_TAG_FILTER);
                    setCatalogItemIds([]);
                    setSearchString("");
                  }}
                >
                  Сбросить фильтры
                </Button>
              }
            >
              Отсканированные заказы скрыты фильтрами
            </Alert>
          )}
          <FiltersBar
            activeCount={[warehouseId, isTagFilterActive(tagFilter)].filter(Boolean).length}
            onReset={() => {
              setWarehouseId(null);
              setTagFilter(EMPTY_TAG_FILTER);
            }}
          >
            <WarehousesSelect
              value={warehouseId}
              onChange={setWarehouseId}
              sx={{flexBasis: 200}}
              size="small"
              textFieldProps={{label: "Склад"}}
            />
            <DocumentTagsFilter
              kind="order"
              value={tagFilter}
              onChange={setTagFilter}
              sx={{minWidth: 220, maxWidth: 420, flexGrow: 1}}
            />
            <TextField
              select
              size="small"
              label="Группировка"
              value={grouping}
              onChange={(e) => setGrouping(parseAssemblyGrouping(e.target.value))}
              sx={{flexBasis: 200}}
            >
              {(Object.keys(ASSEMBLY_GROUPING_LABELS) as AssemblyGrouping[]).map((g) => (
                <MenuItem key={g} value={g}>
                  {ASSEMBLY_GROUPING_LABELS[g]}
                </MenuItem>
              ))}
            </TextField>
          </FiltersBar>

          <BulkBar
            count={selectedOrders.length}
            countLabel={{one: "заказ выбран", few: "заказа выбрано", many: "заказов выбрано"}}
            onClear={() => setSelectedTaskIds(new Set())}
            hiddenCount={hiddenSelectedCount}
            actions={selectionActions}
            info={listStats}
            infoLoading={statsLoading}
          />

          {ordersQuery.isError && (
            <Alert severity="error">Не удалось загрузить заказы на сборке</Alert>
          )}

          {showLoading && (
            <Box sx={{display: "flex", justifyContent: "center", p: 4}}>
              <CircularProgress />
            </Box>
          )}

          {orders.length === 0 && !showLoading && (
            <Box sx={{p: 4, textAlign: "center"}}>
              <Typography color="text.secondary">
                {allOrders.length > 0 ? "Ничего не найдено" : "Нет заказов на сборке"}
              </Typography>
            </Box>
          )}

          {!showLoading && orders.length > 0 && (
            <Stack direction="row" spacing={1} sx={{alignItems: "center", pl: 1}}>
              <Checkbox
                size="small"
                checked={allVisibleSelected}
                indeterminate={visibleSelectedCount > 0 && !allVisibleSelected}
                onChange={handleToggleAllVisible}
                slotProps={{input: {"aria-label": "Выбрать все"}}}
                sx={{p: 0.5}}
              />
              <Typography variant="subtitle2">Выбрать все</Typography>
              <Typography variant="body2" color="text.secondary" sx={{whiteSpace: "nowrap"}}>
                {pluralCount(orders.length, NOUNS.order)}
              </Typography>
            </Stack>
          )}

          {!showLoading && orders.length > 0 && (
            <Box sx={{position: "relative"}}>
              <LoadingOverlay open={showLoadingOverlay} />
              <Stack spacing={2}>
                {grouping === "none"
                  ? orders.map(renderOrder)
                  : groups.map((group) => (
                      // The mode prefix remounts groups on a mode switch, so they start collapsed again.
                      <AssemblyOrderGroup
                        expandScan={expandScan}
                        key={`${grouping}:${group.key}`}
                        label={group.label}
                        orders={group.orders}
                        selectedTaskIds={selectedTaskIds}
                        onTaskCheckChange={handleTaskCheckChange}
                      >
                        {group.orders.map(renderOrder)}
                      </AssemblyOrderGroup>
                    ))}
              </Stack>
            </Box>
          )}

          <BatchAssemblyDialog
            open={batchDialogOpen}
            onClose={() => setBatchDialogOpen(false)}
            onAssembled={() => setSelectedTaskIds(new Set())}
            onPartlyAssembled={(taskIds) =>
              setSelectedTaskIds((prev) => new Set([...prev].filter((id) => !taskIds.has(id))))
            }
            selectedTasks={batchTaskInfos}
          />
          <AssemblyScanDialog
            open={scanOpen}
            onClose={() => setScanOpen(false)}
            resolveCode={resolveCode}
            onSelect={addOrder}
          />
          {downloadLabels.dialogs}
        </Stack>
      </AssemblyOrderRefreshProvider>
    </CatalogItemDrawerHost>
  );
}

export default OrdersAssemblyPage;
