import {useEffect, useRef, useState, type ReactNode, type RefObject} from "react";
import {
  Alert,
  Button,
  Chip,
  IconButton,
  Stack,
  Table,
  TableBody,
  TableCell,
  type TableCellProps,
  TableHead,
  TableRow,
  TableSortLabel,
  ToggleButton,
  Tooltip,
  Typography,
} from "@mui/material";
import AltRouteIcon from "@mui/icons-material/AltRoute";
import AddIcon from "@mui/icons-material/Add";
import RefreshIcon from "@mui/icons-material/Refresh";
import AssignmentIndIcon from "@mui/icons-material/AssignmentInd";
import {useQuery, useQueryClient} from "@tanstack/react-query";
import {useWindowVirtualizer} from "@tanstack/react-virtual";
import {Link as RouterLink} from "react-router";
import {
  ordersBatchSelfAssignMutation,
  ordersBatchTransitionStatusMutation,
  ordersGetAllOptions,
  ordersGetAllQueryKey,
} from "@/api/@tanstack/react-query.gen";
import {usePaginatedParams} from "@/hooks/usePaginatedParams";
import {useSyncedWithQueryState} from "@/hooks/useSyncedWithQueryState";
import {useTableColumns, type TableColumnOption} from "@/hooks/useTableColumns";
import {useTableSort} from "@/hooks/useTableSort";
import {useSelectedItems} from "@/hooks/useSelectedItems";
import {useHasPermission} from "@/hooks/usePermission";
import {useSettledValue} from "@/hooks/useSettledValue";
import {useOperationMutation} from "@/hooks/useOperationMutation";
import PageGenericHeader from "@/components/PageGenericHeader";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import FiltersBar from "@/components/FiltersBar";
import DataTableContainer from "@/components/DataTableContainer";
import TableColumnsButton from "@/components/TableColumnsButton";
import SelectionTableCell from "@/components/SelectionTableCell";
import BulkBar, {type BulkAction} from "@/components/BulkBar";
import type {TableInfoStat} from "@/components/TableInfoBar";
import ConfirmDialog from "@/components/ConfirmDialog";
import TableRowLoader from "@/components/TableRowLoader";
import TableRowEmpty from "@/components/TableRowEmpty";
import LinkTableRow from "@/components/LinkTableRow";
import NotesTableCell from "@/components/NotesTableCell";
import DateTimeTableCell from "@/components/DateTimeTableCell";
import WarehousesSelect from "@/components/WarehousesSelect";
import SearchWithItemsInput from "@/components/catalog/SearchWithItemsInput";
import StatusTabs from "@/components/StatusTabs";
import DocumentTagsFilter from "@/components/tags/DocumentTagsFilter";
import TagChips from "@/components/tags/TagChips";
import OrderStatusChip from "./OrderStatusChip";
import OrderCompositionPreview from "./OrderCompositionPreview";
import MarketplaceOrderFilters from "./marketplace/MarketplaceOrderFilters";
import {useOrderExtraFilters} from "./useOrderExtraFilters";
import {
  dateFilterLabel,
  commonFields,
  fbsFields,
  encodeOrderDates,
  orderDateQuery,
  parseOrderDates,
} from "./orderDateFilters";
import {todayDateOnly} from "@/utils/dateOnly";
import {useSelectedSupply, useSupplyFilterState} from "./marketplace/useSupplyFilterState";
import {supplyName, formatSupplyDate} from "./marketplace/marketplaceSupplyUtils";
import {
  ALL_MARKETPLACE_ORDER_STATUSES,
  ALL_MARKETPLACE_TYPES,
} from "./marketplace/marketplaceOrderUtils";
import {ORDER_STATUS_LABELS, formatOrderNumber} from "./orderUtils";
import {getOrderBulkTransitions, type OrderBulkTransition} from "./orderBulkTransitions";
import {useOrderTagsBulkAction} from "./useOrderTagsBulkAction";
import {useOrderCompositionSummaryAction} from "./useOrderCompositionSummaryAction";
import {useAssemblyCheckAction} from "./useAssemblyCheckAction";
import {useOrderAssignBulkAction} from "./useOrderAssignBulkAction";
import {NOUNS, pluralCount} from "@/utils/pluralUtils";
import type {
  BatchSelfAssignFailedItem,
  BatchTransitionStatusFailedItem,
  MarketplaceOrderStatus,
  MarketplaceType,
  OrderOverdueKind,
  OrderSortBy,
  OrderStatus,
  OrderSummaryDto,
  OrderType,
} from "@/api/types.gen";
import {extractErrorMessage, resolveErrorMessage} from "@/utils/errorUtils";
import {EMPTY_TAG_FILTER, isTagFilterActive, useTagFilterState} from "@/features/tags";
import {
  MARKETPLACE_TYPE_COLORS,
  MARKETPLACE_TYPE_LABELS,
} from "@/components/marketplace/marketplaceUtils";

const SORT_COLUMNS: {key: OrderSortBy; label: string}[] = [
  {key: "number", label: "#"},
  {key: "status", label: "Статус"},
  {key: "warehouseName", label: "Склад"},
  {key: "plannedShipmentAt", label: "Плановая отгрузка"},
  {key: "createdAt", label: "Создан"},
];

/** Filtering by a status that stamps a timestamp adds that timestamp as a sortable column. */
const STATUS_DATE_COLUMNS: Partial<
  Record<
    OrderStatus,
    {key: OrderSortBy; label: string; get: (order: OrderSummaryDto) => string | null | undefined}
  >
> = {
  assembled: {key: "assembledAt", label: "Собран", get: (o) => o.assembledAt},
  shipped: {key: "shippedAt", label: "Отгружен", get: (o) => o.shippedAt},
};

const ALL_STATUSES: OrderStatus[] = [
  "draft",
  "confirmed",
  "assembly",
  "assembled",
  "shipped",
  "canceled",
];

const ALL_OVERDUE_KINDS: OrderOverdueKind[] = ["assembly", "shipment"];
const ACTIVE_STATUSES: OrderStatus[] = ["draft", "confirmed", "assembly", "assembled"];
type OrderStatusTab = OrderStatus | "active" | "";
const STATUS_TAB_LABELS = {...ORDER_STATUS_LABELS, active: "Активные"};

export interface OrdersListExtraColumn extends TableColumnOption {
  render: (order: OrderSummaryDto) => ReactNode;
  sortBy?: OrderSortBy;
  align?: TableCellProps["align"];
  /** Keeps the header and the cells on one line. */
  noWrap?: boolean;
}

interface OrdersListPageProps {
  type: OrderType;
  title: string;
  breadcrumbName: string;
  breadcrumbLink: string;
  createLink?: string;
  /** Rendered in the page header. Keeps marketplace specifics out of this shared component. */
  headerActions?: ReactNode;
  /** Extra selection toolbar actions. Receives every selected order, not just confirmed ones. */
  bulkActions?: (selectedOrders: OrderSummaryDto[]) => BulkAction[];
  extraColumns?: OrdersListExtraColumn[];
  /** Marketplace / account / posting-status filters. Meaningless on Direct orders. */
  marketplaceFilters?: boolean;
  /** Marketplace supply picker; a table cell can set the same filter through `useSupplyFilterState`. */
  supplyFilter?: boolean;
  /**
   * Стартовое положение тумблера «Внешние». Включено там, где внешними являются все заказы раздела —
   * иначе список открывался бы пустым.
   */
  defaultIncludeExternal?: boolean;
  /** Показывать тумблер «Внешние». */
  showExternalFilter?: boolean;
  /** Колонки, ненужные разделу, вместе со своими фильтрами в панели. */
  hiddenColumns?: OrderSortBy[];
  /** Статусы, чьи даты показываются всегда, а не только при фильтре по этому статусу. */
  alwaysShownStatusDates?: OrderStatus[];
  /** Заголовки статусных дат, если в разделе отметка означает не то же, что в складском заказе. */
  statusDateLabels?: Partial<Record<OrderStatus, string>>;
  /** FBO trades the notes column for the posting number. */
  showNotes?: boolean;
  defaultPageSize?: number;
}

const EMPTY_HIDDEN_COLUMNS: OrderSortBy[] = [];
const EMPTY_EXTRA_COLUMNS: OrdersListExtraColumn[] = [];
const EMPTY_STATUS_DATES: OrderStatus[] = [];
const EMPTY_STATUS_DATE_LABELS: Partial<Record<OrderStatus, string>> = {};

const MARKETPLACE_COLUMN: OrdersListExtraColumn = {
  key: "marketplaceType",
  label: "Площадка",
  sortBy: "marketplaceType",
  render: (order) =>
    order.marketplaceOrder ? (
      <Chip
        size="small"
        label={MARKETPLACE_TYPE_LABELS[order.marketplaceOrder.marketplaceType]}
        color={MARKETPLACE_TYPE_COLORS[order.marketplaceOrder.marketplaceType]}
      />
    ) : (
      "—"
    ),
};

const FBS_BASE_COLUMNS: TableColumnOption[] = [
  ...SORT_COLUMNS.filter((c) => c.key !== "number" && c.key !== "status").map((c) => ({
    ...c,
    defaultHidden: false,
  })),
  {key: "quantity", label: "Штук", defaultHidden: false},
  {key: "tags", label: "Метки", defaultHidden: false},
];

const getOrderId = (order: OrderSummaryDto) => order.id;

const VIRTUALIZATION_THRESHOLD = 50;
const ORDER_ROW_HEIGHT_ESTIMATE = 48;
const ROW_OVERSCAN = 6;

const ORDER_COLUMN_WIDTHS: Readonly<Record<string, number>> = {
  selection: 48,
  number: 124,
  status: 144,
  warehouseName: 104,
  plannedShipmentAt: 124,
  shipmentDateWithoutDelay: 148,
  assemblyStartedAt: 124,
  createdAt: 104,
  marketplaceStatus: 180,
  postingNumber: 168,
  supply: 108,
  notes: 188,
  quantity: 64,
  tags: 100,
};

interface OrderRowMeasurement {
  index: number;
  ref: (node: HTMLTableRowElement | null) => void;
}

interface VirtualOrdersTableBodyProps {
  orders: OrderSummaryDto[];
  pageRef: RefObject<HTMLDivElement | null>;
  columnCount: number;
  renderRow: (order: OrderSummaryDto, measurement: OrderRowMeasurement) => ReactNode;
}

function VirtualOrdersTableBody({
  orders,
  pageRef,
  columnCount,
  renderRow,
}: VirtualOrdersTableBodyProps) {
  "use no memo";

  const bodyRef = useRef<HTMLTableSectionElement>(null);
  const [scrollMargin, setScrollMargin] = useState(0);

  useEffect(() => {
    const body = bodyRef.current;
    const page = pageRef.current;
    if (!body || !page) return;

    const measureBodyStart = () => {
      setScrollMargin(Math.round(body.getBoundingClientRect().top + window.scrollY));
    };
    const observer = new ResizeObserver(measureBodyStart);
    observer.observe(page);
    observer.observe(body);
    window.addEventListener("resize", measureBodyStart);
    return () => {
      observer.disconnect();
      window.removeEventListener("resize", measureBodyStart);
    };
  }, [pageRef]);

  const virtualizer = useWindowVirtualizer<HTMLTableRowElement>({
    count: orders.length,
    getItemKey: (index) => orders[index].id,
    estimateSize: () => ORDER_ROW_HEIGHT_ESTIMATE,
    overscan: ROW_OVERSCAN,
    scrollMargin,
  });
  const rows = virtualizer.getVirtualItems();
  const top = (rows[0]?.start ?? scrollMargin) - scrollMargin;
  const bottom = virtualizer.getTotalSize() - ((rows.at(-1)?.end ?? scrollMargin) - scrollMargin);

  return (
    <TableBody ref={bodyRef}>
      {top > 0 && (
        <TableRow aria-hidden style={{height: top}}>
          <TableCell colSpan={columnCount} sx={{p: 0, border: 0}} />
        </TableRow>
      )}
      {rows.map(({index}) => renderRow(orders[index], {index, ref: virtualizer.measureElement}))}
      {bottom > 0 && (
        <TableRow aria-hidden style={{height: bottom}}>
          <TableCell colSpan={columnCount} sx={{p: 0, border: 0}} />
        </TableRow>
      )}
    </TableBody>
  );
}

function OrdersListPage({
  type,
  title,
  breadcrumbName,
  breadcrumbLink,
  createLink,
  headerActions,
  bulkActions,
  extraColumns = EMPTY_EXTRA_COLUMNS,
  marketplaceFilters,
  supplyFilter,
  defaultIncludeExternal = false,
  showExternalFilter = true,
  hiddenColumns = EMPTY_HIDDEN_COLUMNS,
  alwaysShownStatusDates = EMPTY_STATUS_DATES,
  statusDateLabels = EMPTY_STATUS_DATE_LABELS,
  showNotes = true,
  defaultPageSize,
}: OrdersListPageProps) {
  const queryClient = useQueryClient();
  const pageRef = useRef<HTMLDivElement>(null);
  const canCreate = useHasPermission(["orders.edit", "orders.edit_assigned"]);
  const canSelfAssign = useHasPermission("orders.self_assign");
  const statuses = ALL_STATUSES;

  const [failedItems, setFailedItems] = useState<BatchSelfAssignFailedItem[]>([]);
  const [selfAssignError, setSelfAssignError] = useState<string | null>(null);

  const [transitionFailed, setTransitionFailed] = useState<{
    verb: string;
    items: BatchTransitionStatusFailedItem[];
  } | null>(null);
  const [transitionError, setTransitionError] = useState<string | null>(null);
  const [activeTransition, setActiveTransition] = useState<OrderBulkTransition | null>(null);
  const [confirmTransition, setConfirmTransition] = useState<OrderBulkTransition | null>(null);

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

  const [status, setStatus] = useSyncedWithQueryState<OrderStatusTab>(
    "status",
    (q) => (q === "all" ? "" : statuses.includes(q as OrderStatus) ? (q as OrderStatus) : "active"),
    (v) => (v === "active" ? null : v || "all"),
  );
  const allExtraColumns = [
    {...MARKETPLACE_COLUMN, defaultHidden: type === "fboPosting" ? undefined : true},
    ...extraColumns,
  ];
  const {visibleColumns, optionalColumns, enabledColumns, setEnabledColumns} =
    useTableColumns<TableColumnOption>(
      type === "fbs"
        ? [
            ...FBS_BASE_COLUMNS,
            ...allExtraColumns.map((column) =>
              column.key === STATUS_DATE_COLUMNS[status as OrderStatus]?.key
                ? {...column, defaultHidden: false}
                : column,
            ),
          ]
        : allExtraColumns,
      {storageKey: `orders.${type}.columns`},
    );
  const isColumnVisible = (key: string) =>
    type !== "fbs" || visibleColumns.some((c) => c.key === key);
  const visibleExtraColumns = allExtraColumns.filter((column) =>
    visibleColumns.some((c) => c.key === column.key),
  );

  const [marketplaceType, setMarketplaceType] = useSyncedWithQueryState<MarketplaceType | "">(
    "marketplace",
    (q) => (ALL_MARKETPLACE_TYPES.includes(q as MarketplaceType) ? (q as MarketplaceType) : ""),
    (v) => v || null,
  );

  const [marketplaceAccountId, setMarketplaceAccountId] = useSyncedWithQueryState(
    "account",
    (q) => (typeof q === "string" ? q : null),
    (v) => v,
  );

  const [marketplaceStatus, setMarketplaceStatus] = useSyncedWithQueryState<
    MarketplaceOrderStatus | ""
  >(
    "mpStatus",
    (q) =>
      ALL_MARKETPLACE_ORDER_STATUSES.includes(q as MarketplaceOrderStatus)
        ? (q as MarketplaceOrderStatus)
        : "",
    (v) => v || null,
  );

  // внешние заказы разбавляют рабочий список тем, чего на складе никогда не было
  const [includeExternal, setIncludeExternal] = useSyncedWithQueryState<boolean>(
    "external",
    (q) => (q === null ? defaultIncludeExternal : q === "1"),
    (v) => (v === defaultIncludeExternal ? null : v ? "1" : "0"),
  );

  const [overdue, setOverdue] = useSyncedWithQueryState<OrderOverdueKind | "">(
    "overdue",
    (q) => (ALL_OVERDUE_KINDS.includes(q as OrderOverdueKind) ? (q as OrderOverdueKind) : ""),
    (v) => v || null,
  );

  const [unmapped, setUnmapped] = useSyncedWithQueryState<boolean>(
    "unmapped",
    (q) => q === "1",
    (v) => (v ? "1" : null),
  );

  const [tagFilter, setTagFilter] = useTagFilterState();

  const [supplyId, setSupplyId] = useSupplyFilterState();
  const activeSupply = supplyFilter ? supplyId : null;
  const [urlDates, setDates] = useSyncedWithQueryState("dates", parseOrderDates, encodeOrderDates);
  const fields = type === "fbs" ? fbsFields : commonFields;
  const dates = urlDates.filter(({field}) => fields.includes(field));
  const [today, setToday] = useState(todayDateOnly);
  const extra = useOrderExtraFilters({
    fields,
    supplyEnabled: !!supplyFilter,
    supplyId: activeSupply,
    marketplaceAccountId,
    dates,
    onApply: (id, nextDates) => {
      if (supplyFilter) setSupplyId(id);
      setToday(todayDateOnly());
      setDates(nextDates);
    },
  });
  // URL replacements would discard the overlay's history entry.
  const {data: supply} = useSelectedSupply(activeSupply, extra.visible ? undefined : setSupplyId);
  const relative = dates.some((date) => date.preset);
  useEffect(() => {
    if (!relative || extra.visible) return;
    const update = () => setToday(todayDateOnly());
    const now = new Date();
    const midnight = new Date(now.getFullYear(), now.getMonth(), now.getDate() + 1);
    const timer = window.setTimeout(
      update,
      today === todayDateOnly() ? midnight.getTime() - now.getTime() : 0,
    );
    window.addEventListener("focus", update);
    return () => {
      window.clearTimeout(timer);
      window.removeEventListener("focus", update);
    };
  }, [relative, today, extra.visible]);

  const isHidden = (key: OrderSortBy) => hiddenColumns.includes(key);
  const showStatusFilter = !isHidden("status");
  const showWarehouseFilter = !isHidden("warehouseName");
  const statusFilter = showStatusFilter && status !== "active" ? status : "";
  const statusesFilter = showStatusFilter && status === "active" ? ACTIVE_STATUSES : undefined;
  // only a draft is held back by an unmapped line, so the counter and its filter belong to the FBS drafts tab
  const showUnmapped = type === "fbs" && statusFilter === "draft";
  const unmappedFilter = showUnmapped && unmapped;

  const statusDateStatuses = [
    ...alwaysShownStatusDates,
    ...(statusFilter && !alwaysShownStatusDates.includes(statusFilter) ? [statusFilter] : []),
  ];
  const statusDateColumns = statusDateStatuses
    .map((s) => {
      const column = STATUS_DATE_COLUMNS[s];
      const label = statusDateLabels[s];
      return column && label ? {...column, label} : column;
    })
    .filter((c) => c !== undefined)
    .filter(
      (c) =>
        !(type === "fbs" ? allExtraColumns : visibleExtraColumns).some(
          (extra) => extra.key === c.key,
        ),
    );
  const sortColumns = [
    ...SORT_COLUMNS.filter(
      (c) =>
        !isHidden(c.key) && (c.key === "number" || c.key === "status" || isColumnVisible(c.key)),
    ),
    ...statusDateColumns,
  ];

  const extraSortColumns = visibleExtraColumns.flatMap((column) =>
    column.sortBy ? [{key: column.sortBy, label: column.label}] : [],
  );
  const {sortBy, sortOrder, handleSortClick} = useTableSort(
    [
      ...sortColumns,
      ...extraSortColumns,
      ...(type === "fbs" && isColumnVisible("quantity")
        ? [{key: "componentCount" as const, label: "Штук"}]
        : []),
    ],
    "number",
    {defaultSortOrder: "desc"},
  );

  // searchString is already debounced by the search field, so it goes with the immediate params
  const {fetchParams, page, setPage, pageSize, setPageSize} = usePaginatedParams(
    {},
    [],
    {
      searchString: searchString || undefined,
      type,
      warehouseId: (showWarehouseFilter ? warehouseId : null) ?? undefined,
      status: statusFilter || undefined,
      statuses: statusesFilter,
      catalogItemIds: catalogItemIds.length > 0 ? catalogItemIds : undefined,
      tagIds: tagFilter.include.length > 0 ? tagFilter.include : undefined,
      excludedTagIds: tagFilter.exclude.length > 0 ? tagFilter.exclude : undefined,
      overdue: overdue || undefined,
      unmapped: unmappedFilter || undefined,
      includeExternal: includeExternal || undefined,
      marketplaceType: marketplaceFilters
        ? (marketplaceType as MarketplaceType) || undefined
        : undefined,
      marketplaceAccountId: marketplaceFilters ? (marketplaceAccountId ?? undefined) : undefined,
      marketplaceStatus: marketplaceFilters
        ? (marketplaceStatus as MarketplaceOrderStatus) || undefined
        : undefined,
      supplyId: activeSupply ?? undefined,
      ...orderDateQuery(dates, today),
      sortBy,
      sortOrder,
    },
    [
      searchString,
      warehouseId,
      status,
      catalogItemIds,
      tagFilter,
      overdue,
      unmappedFilter,
      includeExternal,
      marketplaceType,
      marketplaceAccountId,
      marketplaceStatus,
      supplyId,
      urlDates,
      type,
      relative && today,
      sortBy,
      sortOrder,
    ],
    {
      defaultPageSize: defaultPageSize ?? 20,
    },
  );

  function handleMarketplaceSourceChange(type: MarketplaceType | "", accountId: string | null) {
    setMarketplaceType(type);
    setMarketplaceAccountId(accountId);
  }

  const {data, isLoading, isFetching, refetch} = useQuery(
    ordersGetAllOptions({query: fetchParams}),
  );

  const settled = useSettledValue(data, isFetching);
  const meta = settled?.meta;
  const warehouseCounts = meta
    ? Object.fromEntries(meta.warehouseCounts.map((c) => [c.warehouseId, c.count]))
    : undefined;

  const {
    selectedItems,
    isSelected,
    allPageSelected,
    somePageSelected,
    toggle,
    toggleAll,
    removeIds,
    clear,
  } = useSelectedItems(getOrderId, data?.items);

  const selfAssignMutation = useOperationMutation(
    "order.self_assign",
    {
      ...ordersBatchSelfAssignMutation(),
      meta: {suppressGlobalError: true},
      // Awaited so isPending covers the refetch and the button cannot re-send stale ids
      onSuccess: async (data) => {
        removeIds(data.assignedOrderIds);
        setFailedItems(data.failedItems);
        await queryClient.invalidateQueries({queryKey: ordersGetAllQueryKey()});
      },
      onError: (error) => setSelfAssignError(extractErrorMessage(error)),
    },
    (variables) => ({"order.count": variables.body?.orderIds.length ?? 0}),
  );

  const transitionMutation = useOperationMutation(
    "order.transition_status",
    {
      ...ordersBatchTransitionStatusMutation(),
      meta: {suppressGlobalError: true},
      // Awaited so isPending covers the refetch and the button cannot re-send stale ids
      onSuccess: async (data) => {
        removeIds(data.transitionedOrderIds);
        await queryClient.invalidateQueries({queryKey: ordersGetAllQueryKey()});
      },
      onError: (error) => setTransitionError(extractErrorMessage(error)),
    },
    (variables) => ({
      "order.count": variables.body?.orderIds.length ?? 0,
      "order.target_status": variables.body?.targetStatus ?? "",
    }),
  );

  const tagsAction = useOrderTagsBulkAction();
  const assignAction = useOrderAssignBulkAction(removeIds);
  const summaryAction = useOrderCompositionSummaryAction();
  const assemblyCheckAction = useAssemblyCheckAction();

  const listStats: TableInfoStat[] = [
    {key: "total", label: "Всего заказов:", value: (settled?.total ?? 0).toLocaleString("ru-RU")},
    {
      key: "components",
      label: "Штук:",
      value: (meta?.componentCount ?? 0).toLocaleString("ru-RU"),
    },
    {
      key: "unmapped",
      label: "С непривязанными товарами:",
      value: (meta?.unmappedOrderCount ?? 0).toLocaleString("ru-RU"),
      color: "warning.main",
      hidden: !showUnmapped || ((!!meta || !isFetching) && !meta?.unmappedOrderCount && !unmapped),
      onClick: () => setUnmapped(!unmapped),
      active: unmappedFilter,
    },
    {
      key: "overdueAssembly",
      label: "Просрочена сборка:",
      value: (meta?.overdueAssemblyCount ?? 0).toLocaleString("ru-RU"),
      color: "error.main",
      hidden: (!!meta || !isFetching) && !meta?.overdueAssemblyCount && overdue !== "assembly",
      onClick: () => setOverdue(overdue === "assembly" ? "" : "assembly"),
      active: overdue === "assembly",
    },
    {
      key: "overdueShipment",
      label: "Просрочена отгрузка:",
      value: (meta?.overdueShipmentCount ?? 0).toLocaleString("ru-RU"),
      color: "warning.main",
      hidden: (!!meta || !isFetching) && !meta?.overdueShipmentCount && overdue !== "shipment",
      onClick: () => setOverdue(overdue === "shipment" ? "" : "shipment"),
      active: overdue === "shipment",
    },
  ];

  const selectedConfirmed = selectedItems.filter((o) => o.status === "confirmed");
  const selectedConfirmedIds = selectedConfirmed.map((o) => o.id);

  const idsFor = (transition: OrderBulkTransition) =>
    selectedItems.filter((o) => transition.from.includes(o.status)).map((o) => o.id);

  // canCreate is really "can edit orders" (orders.edit / orders.edit_assigned) — status transitions need the same permission
  const availableTransitions = canCreate
    ? getOrderBulkTransitions(type)
        .map((transition) => ({transition, count: idsFor(transition).length}))
        .filter(({count}) => count > 0)
    : [];
  const selectionActions: BulkAction[] =
    selectedItems.length > 0
      ? [
          ...(bulkActions?.(selectedItems) ?? []),
          ...(canSelfAssign && selectedConfirmedIds.length > 0
            ? [
                {
                  key: "selfAssign",
                  label: "Взять на себя",
                  icon: <AssignmentIndIcon />,
                  count: selectedConfirmedIds.length,
                  primary: true,
                  pending: selfAssignMutation.isPending,
                  disabled: selfAssignMutation.isPending,
                  onClick: handleSelfAssignSelected,
                },
              ]
            : []),
          ...(canCreate && selectedConfirmedIds.length > 0
            ? [assignAction.getAction(selectedConfirmed)]
            : []),
          ...availableTransitions.map(({transition, count}) => ({
            key: transition.key,
            label: transition.label,
            icon: transition.icon,
            count,
            primary: transition.primary,
            danger: transition.danger,
            pending: transitionMutation.isPending && activeTransition?.key === transition.key,
            disabled: transitionMutation.isPending,
            onClick: () => handleTransitionClick(transition),
          })),
          ...(canCreate ? [tagsAction.getAction(selectedItems.map((o) => o.id))] : []),
          summaryAction.getAction(selectedItems.map((o) => o.id)),
          assemblyCheckAction.getAction(selectedItems.map((o) => o.id)),
        ].toSorted((left, right) => Number(left.key === "cancel") - Number(right.key === "cancel"))
      : [];
  const columnKeys = [
    "selection",
    ...sortColumns.map(({key}) => key),
    ...visibleExtraColumns.map(({key}) => key),
    ...(showNotes ? ["notes"] : []),
    ...(isColumnVisible("quantity") ? ["quantity"] : []),
    ...(isColumnVisible("tags") ? ["tags"] : []),
  ];
  const columnCount = columnKeys.length;
  const orders = data?.items;
  const useVirtualRows = !!orders && orders.length > VIRTUALIZATION_THRESHOLD;
  const columnWidths = columnKeys.map((key) => ORDER_COLUMN_WIDTHS[key] ?? 144);

  function handleSelfAssignSelected() {
    setFailedItems([]);
    setSelfAssignError(null);
    selfAssignMutation.mutate({body: {orderIds: selectedConfirmedIds}});
  }

  function runTransition(transition: OrderBulkTransition) {
    const orderIds = idsFor(transition);
    if (orderIds.length === 0) return;
    setTransitionFailed(null);
    setTransitionError(null);
    setActiveTransition(transition);
    transitionMutation.mutate(
      {body: {orderIds, targetStatus: transition.to}},
      {
        onSuccess: (data) =>
          setTransitionFailed(
            data.failedItems.length > 0
              ? {verb: transition.failedVerb, items: data.failedItems}
              : null,
          ),
        onSettled: () => {
          setConfirmTransition(null);
          setActiveTransition(null);
        },
      },
    );
  }

  function handleTransitionClick(transition: OrderBulkTransition) {
    if (transition.confirm) setConfirmTransition(transition);
    else runTransition(transition);
  }

  function renderRow(order: OrderSummaryDto, measurement?: OrderRowMeasurement) {
    const selected = isSelected(order.id);
    return (
      <LinkTableRow
        key={order.id}
        ref={measurement?.ref}
        data-index={measurement?.index}
        aria-rowindex={measurement ? measurement.index + 2 : undefined}
        to={`/operations/orders/${order.id}`}
        ariaLabel={`Заказ ${formatOrderNumber(order.number)}`}
        selected={selected}
        sx={{
          opacity: isFetching && !isLoading ? 0.5 : 1,
          transition: "opacity 0.2s",
        }}
      >
        <SelectionTableCell
          checked={selected}
          onCheck={(extendRange) => toggle(order, extendRange)}
        />
        {!isHidden("number") && (
          <TableCell sx={{fontFamily: "monospace"}}>{formatOrderNumber(order.number)}</TableCell>
        )}
        {!isHidden("status") && (
          <TableCell>
            <Stack
              direction="row"
              spacing={0.5}
              sx={{alignItems: "center", flexWrap: measurement ? "wrap" : undefined}}
              useFlexGap
            >
              <OrderStatusChip status={order.status} />
              {order.isExternal && (
                <Chip
                  size="small"
                  variant="outlined"
                  label="Внешний"
                  title="Заказ с площадки: через склад не проходил"
                />
              )}
            </Stack>
          </TableCell>
        )}
        {!isHidden("warehouseName") && isColumnVisible("warehouseName") && (
          <TableCell>{order.warehouseName ?? "—"}</TableCell>
        )}
        {!isHidden("plannedShipmentAt") && isColumnVisible("plannedShipmentAt") && (
          <DateTimeTableCell value={order.plannedShipmentAt} />
        )}
        {!isHidden("createdAt") && isColumnVisible("createdAt") && (
          <DateTimeTableCell value={order.createdAt} />
        )}
        {statusDateColumns.map((column) => (
          <DateTimeTableCell key={column.key} value={column.get(order)} />
        ))}
        {visibleExtraColumns.map(({key, render, align, noWrap}) => (
          <TableCell key={key} align={align} sx={noWrap ? {whiteSpace: "nowrap"} : undefined}>
            {render(order)}
          </TableCell>
        ))}
        {showNotes && (
          <NotesTableCell
            notes={order.notes}
            sx={{
              position: "relative",
              zIndex: 1,
              "& .MuiTypography-root": {maxWidth: measurement ? "min(200px, 100%)" : undefined},
            }}
          />
        )}
        {isColumnVisible("quantity") && (
          <TableCell>
            <OrderCompositionPreview order={order} />
          </TableCell>
        )}
        {isColumnVisible("tags") && (
          <TableCell>
            <TagChips tags={order.tags} />
          </TableCell>
        )}
      </LinkTableRow>
    );
  }

  return (
    <Stack ref={pageRef} spacing={2}>
      <AppBreadcrumbs path={[{name: "Заказы", link: breadcrumbLink}, {name: breadcrumbName}]} />
      <PageGenericHeader
        title={title}
        refresh={
          <IconButton color="inherit" onClick={() => refetch()}>
            <RefreshIcon />
          </IconButton>
        }
        actions={
          <>
            {headerActions}
            {createLink && canCreate && (
              <Button
                variant="outlined"
                endIcon={<AddIcon />}
                size="small"
                component={RouterLink}
                to={createLink}
              >
                Новый заказ
              </Button>
            )}
          </>
        }
      >
        <SearchWithItemsInput
          text={searchString}
          onTextChange={setSearchString}
          itemIds={catalogItemIds}
          onItemIdsChange={setCatalogItemIds}
          sx={{flexGrow: 1}}
        />
      </PageGenericHeader>
      {showStatusFilter && (
        <StatusTabs
          value={status}
          onChange={setStatus}
          statuses={statuses}
          labels={STATUS_TAB_LABELS}
          counts={meta?.statusCounts}
          leadingTabs={[
            {
              value: "active",
              label: STATUS_TAB_LABELS.active,
              count: meta?.statusCounts
                .filter((c) => ACTIVE_STATUSES.includes(c.status))
                .reduce((sum, c) => sum + c.count, 0),
            },
          ]}
          loading={isFetching}
        />
      )}
      <FiltersBar
        chips={
          (activeSupply || dates.length > 0) && (
            <>
              {activeSupply && (
                <Chip
                  size="small"
                  label={
                    supply
                      ? `Поставка · ${supplyName(supply)} · ${formatSupplyDate(supply)}`
                      : "Поставка"
                  }
                  onDelete={() => setSupplyId(null)}
                />
              )}
              {dates.map((date) => (
                <Chip
                  key={date.field}
                  size="small"
                  label={dateFilterLabel(date)}
                  onDelete={() => setDates(dates.filter((other) => other.field !== date.field))}
                />
              ))}
            </>
          )
        }
        activeCount={
          [
            showWarehouseFilter && warehouseId,
            isTagFilterActive(tagFilter),
            marketplaceFilters && (marketplaceType || marketplaceAccountId),
            marketplaceFilters && marketplaceStatus,
            activeSupply,
            marketplaceFilters && showExternalFilter && includeExternal !== defaultIncludeExternal,
          ].filter(Boolean).length + dates.length
        }
        onReset={() => {
          setWarehouseId(null);
          setTagFilter(EMPTY_TAG_FILTER);
          setMarketplaceType("");
          setMarketplaceAccountId(null);
          setMarketplaceStatus("");
          setSupplyId(null);
          setDates([]);
          setIncludeExternal(defaultIncludeExternal);
        }}
        actions={
          marketplaceFilters &&
          showExternalFilter && (
            <Tooltip
              title={
                includeExternal
                  ? "Скрыть внешние заказы"
                  : "Показать внешние заказы — с площадки, не проходившие через WMS"
              }
            >
              <ToggleButton
                value="includeExternal"
                selected={includeExternal}
                onChange={() => setIncludeExternal(!includeExternal)}
                aria-label="Внешние заказы"
                sx={{width: 40, p: 0}}
              >
                <AltRouteIcon fontSize="small" />
              </ToggleButton>
            </Tooltip>
          )
        }
      >
        {showWarehouseFilter && (
          <WarehousesSelect
            value={warehouseId}
            onChange={setWarehouseId}
            sx={{flexBasis: 200}}
            size="small"
            textFieldProps={{label: "Склад"}}
            counts={warehouseCounts}
            countsLoading={isFetching}
          />
        )}
        <DocumentTagsFilter
          kind="order"
          value={tagFilter}
          onChange={setTagFilter}
          sx={{minWidth: 220, maxWidth: 420, flexGrow: 1}}
        />
        {marketplaceFilters && (
          <MarketplaceOrderFilters
            type={marketplaceType}
            accountId={marketplaceAccountId}
            onSourceChange={handleMarketplaceSourceChange}
            status={marketplaceStatus}
            onStatusChange={setMarketplaceStatus}
            counts={
              meta
                ? {
                    types: meta.marketplaceTypeCounts,
                    accounts: meta.marketplaceAccountCounts,
                    statuses: meta.marketplaceStatusCounts,
                  }
                : undefined
            }
            countsLoading={isFetching}
          />
        )}
        {extra.trigger}
      </FiltersBar>
      {extra.panel}

      {type == "fboSupply" && (
        <Alert severity={"warning"}>Раздел "Поставки FBO" еще не реализован</Alert>
      )}

      <BulkBar
        count={selectedItems.length}
        countLabel={{one: "заказ выбран", few: "заказа выбрано", many: "заказов выбрано"}}
        onClear={clear}
        actions={selectionActions}
        info={listStats}
        infoLoading={isFetching}
        infoActions={
          <TableColumnsButton
            columns={optionalColumns}
            value={enabledColumns}
            onChange={setEnabledColumns}
          />
        }
      />
      {tagsAction.dialogs}
      {assignAction.dialogs}
      {summaryAction.dialogs}
      {assemblyCheckAction.dialogs}

      {confirmTransition?.confirm && (
        <ConfirmDialog
          open
          onClose={() => setConfirmTransition(null)}
          title={confirmTransition.confirm.title}
          onConfirm={() => runTransition(confirmTransition)}
          isPending={transitionMutation.isPending}
          confirmText={confirmTransition.confirm.confirmText}
          confirmColor={confirmTransition.danger ? "error" : "primary"}
        >
          <Typography variant="body2" sx={{mb: 1}}>
            Будет затронуто: {pluralCount(idsFor(confirmTransition).length, NOUNS.order)}.
          </Typography>
          <Typography variant="body2">{confirmTransition.confirm.text}</Typography>
        </ConfirmDialog>
      )}

      {failedItems.length > 0 && (
        <Alert severity="error" onClose={() => setFailedItems([])}>
          <Typography variant="body2" sx={{mb: 0.5}}>
            Часть заказов не удалось взять на себя:
          </Typography>
          {failedItems.map((f) => (
            <Typography key={f.orderId} variant="caption" sx={{display: "block"}}>
              • {f.orderNumber != null ? formatOrderNumber(f.orderNumber) : "Заказ"}:{" "}
              {resolveErrorMessage(f.error)}
            </Typography>
          ))}
        </Alert>
      )}

      {assignAction.alerts}

      {selfAssignError && (
        <Alert severity="error" onClose={() => setSelfAssignError(null)}>
          {selfAssignError}
        </Alert>
      )}

      {transitionFailed && (
        <Alert severity="error" onClose={() => setTransitionFailed(null)}>
          <Typography variant="body2" sx={{mb: 0.5}}>
            Часть заказов не удалось {transitionFailed.verb}:
          </Typography>
          {transitionFailed.items.map((f) => (
            <Typography key={f.orderId} variant="caption" sx={{display: "block"}}>
              • {f.orderNumber != null ? formatOrderNumber(f.orderNumber) : "Заказ"}:{" "}
              {resolveErrorMessage(f.error)}
            </Typography>
          ))}
        </Alert>
      )}

      {transitionError && (
        <Alert severity="error" onClose={() => setTransitionError(null)}>
          {transitionError}
        </Alert>
      )}

      <DataTableContainer
        isFetching={isFetching}
        count={data?.total ?? 0}
        page={page}
        onPageChange={setPage}
        rowsPerPage={pageSize}
        onRowsPerPageChange={setPageSize}
        rowsPerPageOptions={[10, 20, 50, 100, 200, 300, 500]}
        sx={useVirtualRows ? {overflowAnchor: "none"} : undefined}
      >
        <Table
          size="small"
          aria-rowcount={useVirtualRows ? orders.length + 1 : undefined}
          sx={
            useVirtualRows
              ? {
                  tableLayout: "fixed",
                  minWidth: columnWidths.reduce((totalWidth, width) => totalWidth + width, 0),
                  "& .MuiTableCell-root": {overflowWrap: "anywhere"},
                  "& .MuiChip-root": {maxWidth: "100%"},
                }
              : undefined
          }
        >
          {useVirtualRows && (
            <colgroup>
              {columnKeys.map((key, index) => (
                <col key={key} style={{width: columnWidths[index]}} />
              ))}
            </colgroup>
          )}
          <TableHead>
            <TableRow aria-rowindex={useVirtualRows ? 1 : undefined}>
              <SelectionTableCell
                checked={allPageSelected}
                indeterminate={!allPageSelected && somePageSelected}
                onCheck={() => toggleAll()}
              />
              {sortColumns.map(({key, label}) => (
                <TableCell key={key} sortDirection={sortBy === key ? sortOrder : false}>
                  <TableSortLabel
                    active={sortBy === key}
                    direction={sortBy === key ? sortOrder : "asc"}
                    onClick={() => handleSortClick(key)}
                  >
                    {label}
                  </TableSortLabel>
                </TableCell>
              ))}
              {visibleExtraColumns.map(({key, label, align, noWrap, sortBy: columnSortBy}) => (
                <TableCell
                  key={key}
                  align={align}
                  sx={noWrap ? {whiteSpace: "nowrap"} : undefined}
                  sortDirection={columnSortBy && sortBy === columnSortBy ? sortOrder : false}
                >
                  {columnSortBy ? (
                    <TableSortLabel
                      active={sortBy === columnSortBy}
                      direction={sortBy === columnSortBy ? sortOrder : "asc"}
                      onClick={() => handleSortClick(columnSortBy)}
                    >
                      {label}
                    </TableSortLabel>
                  ) : (
                    label
                  )}
                </TableCell>
              ))}
              {showNotes && <TableCell>Заметки</TableCell>}
              {isColumnVisible("quantity") && (
                <TableCell sortDirection={sortBy === "componentCount" ? sortOrder : false}>
                  {type === "fbs" ? (
                    <TableSortLabel
                      active={sortBy === "componentCount"}
                      direction={sortBy === "componentCount" ? sortOrder : "asc"}
                      onClick={() => handleSortClick("componentCount")}
                    >
                      Штук
                    </TableSortLabel>
                  ) : (
                    "Штук"
                  )}
                </TableCell>
              )}
              {isColumnVisible("tags") && <TableCell>Метки</TableCell>}
            </TableRow>
          </TableHead>
          {useVirtualRows ? (
            <VirtualOrdersTableBody
              key={columnKeys.join(",")}
              orders={orders}
              pageRef={pageRef}
              columnCount={columnCount}
              renderRow={renderRow}
            />
          ) : (
            <TableBody>
              {isLoading ? (
                <TableRowLoader colSpan={columnCount} />
              ) : orders?.length === 0 ? (
                <TableRowEmpty colSpan={columnCount} message="Заказы не найдены" />
              ) : (
                orders?.map((order) => renderRow(order))
              )}
            </TableBody>
          )}
        </Table>
      </DataTableContainer>
    </Stack>
  );
}

export default OrdersListPage;
