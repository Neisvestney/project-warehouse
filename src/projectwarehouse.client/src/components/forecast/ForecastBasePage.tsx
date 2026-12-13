import {Fragment, useState} from "react";
import {
  Box,
  Button,
  IconButton,
  Stack,
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableRow,
  TableSortLabel,
  ToggleButton,
  ToggleButtonGroup,
  Tooltip,
  Checkbox,
  FormControlLabel,
} from "@mui/material";
import ArchiveIcon from "@mui/icons-material/Archive";
import Inventory2Icon from "@mui/icons-material/Inventory2";
import LayersIcon from "@mui/icons-material/Layers";
import InfoOutlinedIcon from "@mui/icons-material/InfoOutlined";
import StarIcon from "@mui/icons-material/Star";
import RefreshIcon from "@mui/icons-material/Refresh";
import SettingsIcon from "@mui/icons-material/Settings";
import WarningAmberIcon from "@mui/icons-material/WarningAmber";
import {useQueries, useQuery} from "@tanstack/react-query";
import {
  printDemandsGetEligibleOptions,
  stockForecastGetListOptions,
} from "@/api/@tanstack/react-query.gen";
import type {CatalogItemType, StockForecastRowDto, StockForecastSortBy} from "@/api/types.gen";
import PageGenericHeader from "@/components/PageGenericHeader";
import DataTableContainer from "@/components/DataTableContainer";
import FiltersBar from "@/components/FiltersBar";
import SearchInput from "@/components/SearchInput";
import TableRowEmpty from "@/components/TableRowEmpty";
import TableRowLoader from "@/components/TableRowLoader";
import WarehousesSelect from "@/components/WarehousesSelect";
import CatalogTagsFilter from "@/components/catalog/CatalogTagsFilter";
import CatalogTypesFilter from "@/components/catalog/CatalogTypesFilter";
import {CatalogItemDrawer} from "@/components/catalog/CatalogItemDrawer";
import {Printer3dNozzleOutlinedIcon} from "@/components/icons/Printer3dNozzleOutlinedIcon";
import {NO_ITEM_TYPES, PHYSICAL_CATALOG_ITEMS} from "@/features/catalog";
import {
  printPlanningManage,
  printPlanningManageAssigned,
} from "@/features/printPlanning/permissions";
import {useAuth} from "@/hooks/useAuth";
import {useDebouncedLocalState} from "@/hooks/useDebouncedLocalState";
import {useDrawerSearchParamsState} from "@/hooks/useDrawerSearchParamsState";
import {usePaginatedParams} from "@/hooks/usePaginatedParams";
import {useHasPermission, useHasWarehousePermission} from "@/hooks/usePermission";
import {useSyncedWithQueryAndStorageState} from "@/hooks/useSyncedWithQueryAndStorageState";
import {useTableSort} from "@/hooks/useTableSort";
import ForecastTableRow from "./ForecastTableRow";
import StockForecastSettingsDialog from "./StockForecastSettingsDialog";
import StockWarningOverrideDialog, {
  type StockWarningOverrideTarget,
} from "./StockWarningOverrideDialog";
import {
  EMPTY_TAG_FILTER,
  isTagFilterActive,
  parseTagFilter,
  serializeTagFilter,
} from "@/features/tags";

const COLUMN_COUNT = 10;

const SORTABLE_COLUMNS: {
  key: StockForecastSortBy;
  label: string;
  align?: "right";
  tooltip?: string;
}[] = [
  {key: "type", label: "Тип"},
  {key: "name", label: "Название"},
  {key: "article", label: "Артикул"},
  {key: "stock", label: "Остаток", align: "right"},
  {
    key: "inTransit",
    label: "В пути",
    align: "right",
    tooltip:
      "Ожидается по приёмкам склада: запланированные — плановое количество, в работе — ещё не размещённое",
  },
  {key: "dailyConsumption", label: "Расход/день", align: "right"},
  {key: "daysLeft", label: "Осталось дней", align: "right"},
];

interface ForecastBasePageProps {
  title: string;
  warehouseId?: string;
}

function ForecastBasePage({title, warehouseId}: ForecastBasePageProps) {
  const showWarehouseFilter = !warehouseId;
  const canEditWarehouse = useHasPermission(["warehouses.edit", "warehouses.edit_assigned"]);

  const [searchString, setSearchString] = useSyncedWithQueryAndStorageState(
    "search",
    "stockForecast.search",
    (q) => (typeof q === "string" ? q : ""),
    (v) => v,
  );
  const [inputValue, setInputValue] = useDebouncedLocalState(searchString, setSearchString);

  // The composite `default` rule is the table's starting state, so it is not one of the clickable
  // columns; `clearable` gives it back on a third click, since nothing else can express it.
  const {sortBy, sortOrder, handleSortClick} = useTableSort<StockForecastSortBy>(
    SORTABLE_COLUMNS,
    "default",
    {clearable: true},
  );

  const [itemTypes, setItemTypes] = useSyncedWithQueryAndStorageState<CatalogItemType[]>(
    "types",
    "stockForecast.types",
    (q) => {
      if (q === NO_ITEM_TYPES) return [];
      const parsed = q
        ?.split(",")
        .filter((type) => PHYSICAL_CATALOG_ITEMS.includes(type as CatalogItemType));
      return parsed?.length ? (parsed as CatalogItemType[]) : PHYSICAL_CATALOG_ITEMS;
    },
    (v) => (v.length > 0 ? v.join(",") : NO_ITEM_TYPES),
  );

  const [tagFilter, setTagFilter] = useSyncedWithQueryAndStorageState(
    "tags",
    "stockForecast.tags",
    parseTagFilter,
    (v) => serializeTagFilter(v) ?? "",
  );

  const [isArchived, setIsArchived] = useSyncedWithQueryAndStorageState<boolean | null>(
    "archived",
    "stockForecast.archived",
    (q) => (q === "true" ? true : q === "null" ? null : false),
    (v) => String(v),
  );

  const [isVariation, setIsVariation] = useSyncedWithQueryAndStorageState<boolean | null>(
    "variations",
    "stockForecast.variations",
    (q) => (q === "true" ? true : q === "false" ? false : null),
    (v) => String(v),
  );

  const [onlyWarnings, setOnlyWarnings] = useSyncedWithQueryAndStorageState<boolean>(
    "warnings",
    "stockForecast.warnings",
    (q) => q === "true",
    (v) => String(v),
  );

  const [onlyPrintable, setOnlyPrintable] = useSyncedWithQueryAndStorageState<boolean>(
    "printable",
    "stockForecast.printable",
    (q) => q === "true",
    (v) => String(v),
  );

  const [filterWarehouseId, setFilterWarehouseId] = useSyncedWithQueryAndStorageState<
    string | null
  >(
    "warehouse",
    "stockForecast.warehouse",
    (q) => q || null,
    (v) => v ?? "",
  );

  const [accountForAssembly, setAccountForAssembly] = useSyncedWithQueryAndStorageState<boolean>(
    "accountForAssembly",
    "stockForecast.accountForAssembly",
    (q) => (typeof q === "string" ? q == "true" : false),
    (v) => String(v),
  );

  const [accountForAllOrders, setAccountForAllOrders] = useSyncedWithQueryAndStorageState<boolean>(
    "accountForAllOrders",
    "stockForecast.accountForAllOrders",
    (q) => q === "true",
    (v) => String(v),
  );

  const [accountForInTransit, setAccountForInTransit] = useSyncedWithQueryAndStorageState<boolean>(
    "accountForInTransit",
    "stockForecast.accountForInTransit",
    (q) => q === "true",
    (v) => String(v),
  );

  const effectiveWarehouseId = warehouseId ?? filterWarehouseId;
  const {features} = useAuth();
  const canPlanPrint = useHasWarehousePermission(
    printPlanningManage,
    printPlanningManageAssigned,
    effectiveWarehouseId,
  );
  const canReadForecastStatistics = useHasWarehousePermission(
    "statistics.view",
    "statistics.view_assigned",
    effectiveWarehouseId,
  );
  const showPrintableFilter =
    !!features?.printPlanning &&
    canPlanPrint &&
    canReadForecastStatistics &&
    !!effectiveWarehouseId;
  const effectiveOnlyPrintable = showPrintableFilter && onlyPrintable;

  const [consumptionFromVariations, setConsumptionFromVariations] =
    useSyncedWithQueryAndStorageState<boolean>(
      "consumptionFromVariations",
      "stockForecast.consumptionFromVariations",
      (q) => q === "true",
      (v) => String(v),
    );
  const effectiveConsumptionFromVariations = isVariation === false && consumptionFromVariations;

  // The type filter narrows physical rows only, so an empty selection leaves just the variations.
  const effectiveIsVariation = itemTypes.length === 0 && isVariation === null ? true : isVariation;

  const {fetchParams, page, setPage, pageSize, setPageSize} = usePaginatedParams(
    {},
    [],
    {
      WarehouseId: effectiveWarehouseId ?? undefined,
      SearchString: searchString || undefined,
      CatalogItemTypes: itemTypes.length < PHYSICAL_CATALOG_ITEMS.length ? itemTypes : undefined,
      TagIds: tagFilter.include.length > 0 ? tagFilter.include : undefined,
      ExcludedTagIds: tagFilter.exclude.length > 0 ? tagFilter.exclude : undefined,
      IsArchived: isArchived ?? undefined,
      IsVariation: effectiveIsVariation ?? undefined,
      OnlyWarnings: onlyWarnings || undefined,
      OnlyPrintable: effectiveOnlyPrintable || undefined,
      AccountForAssembly: accountForAssembly,
      AccountForAllOrders: accountForAllOrders,
      AccountForInTransit: accountForInTransit,
      ConsumptionFromVariations: effectiveConsumptionFromVariations,
      SortBy: sortBy,
      SortOrder: sortOrder,
    },
    [
      effectiveWarehouseId,
      searchString,
      itemTypes,
      tagFilter,
      isArchived,
      effectiveIsVariation,
      onlyWarnings,
      effectiveOnlyPrintable,
      accountForAssembly,
      accountForAllOrders,
      accountForInTransit,
      effectiveConsumptionFromVariations,
      sortBy,
      sortOrder,
    ],
  );

  // Empty type selection can't be expressed server-side (no types == no filter), so match nothing here
  const noItemTypes = itemTypes.length === 0 && isVariation === false;

  const {
    data: queryData,
    isLoading,
    isFetching,
    refetch,
  } = useQuery({
    ...stockForecastGetListOptions({query: fetchParams}),
    enabled: effectiveWarehouseId !== null && !noItemTypes,
  });

  const data = noItemTypes ? undefined : queryData;
  const hasVariationRows = data?.items.items.some((row) => row.members) ?? false;
  const printItemIds =
    showPrintableFilter && !effectiveOnlyPrintable
      ? [
          ...new Set(
            (data?.items.items ?? [])
              .flatMap((row) => row.members ?? [row])
              .filter((row) => !row.catalogItem.isArchived)
              .map((row) => row.catalogItemId),
          ),
        ]
      : [];
  const eligible = useQueries({
    queries: Array.from({length: Math.ceil(printItemIds.length / 100)}, (_, index) => ({
      ...printDemandsGetEligibleOptions({
        path: {warehouseId: effectiveWarehouseId ?? ""},
        query: {catalogItemIds: printItemIds.slice(index * 100, index * 100 + 100)},
      }),
      meta: {suppressGlobalError: true},
    })),
  });
  const printable = new Set(eligible.flatMap((response) => response.data ?? []));
  const printLink = (row: StockForecastRowDto) =>
    effectiveWarehouseId && (effectiveOnlyPrintable || printable.has(row.catalogItemId))
      ? `/print-planning/demands?warehouseId=${effectiveWarehouseId}&catalogItemId=${row.catalogItemId}`
      : undefined;

  const [catalogItemId, openCatalogDrawer, closeCatalogDrawer] =
    useDrawerSearchParamsState("catalogItem");

  const [settingsOpen, setSettingsOpen] = useState(false);
  const [overrideTarget, setOverrideTarget] = useState<StockWarningOverrideTarget | null>(null);
  const [expandedIds, setExpandedIds] = useState<ReadonlySet<string>>(new Set());

  const toggleExpanded = (id: string) =>
    setExpandedIds((prev) => {
      const next = new Set(prev);
      if (!next.delete(id)) next.add(id);
      return next;
    });

  const editThreshold = (row: StockForecastRowDto) =>
    setOverrideTarget({
      catalogItemId: row.catalogItemId,
      itemName: row.catalogItem.fullName,
      warningDays: row.warningDays,
      isWarningOverridden: row.isWarningOverridden,
    });

  // Settings applied to the numbers. They live in a tooltip on a permanently rendered icon: as a line
  // of their own they came and went with every query key and made the whole page jump.
  const appliedSettings = data && [
    `Расход за ${data.windowDays} дн.${data.useWeightedConsumption ? ", взвешенный" : ""}`,
    `Сутки по ${data.timeZoneId}`,
    `Порог склада ${data.warehouseWarningDays} дн.`,
  ];

  const emptyMessage =
    effectiveWarehouseId === null
      ? "Выберите склад"
      : noItemTypes
        ? "Типы не выбраны"
        : "Позиции не найдены";

  const renderSortableHeader = ({
    key,
    label,
    align,
    tooltip,
  }: (typeof SORTABLE_COLUMNS)[number]) => (
    <TableCell key={key} align={align ?? "left"}>
      <TableSortLabel
        active={sortBy === key}
        direction={sortBy === key ? sortOrder : "asc"}
        onClick={() => handleSortClick(key)}
      >
        {tooltip ? (
          <Tooltip title={tooltip}>
            <span>{label}</span>
          </Tooltip>
        ) : (
          label
        )}
      </TableSortLabel>
    </TableCell>
  );

  return (
    <>
      <Stack spacing={2}>
        <PageGenericHeader
          title={
            <>
              {title}
              <Tooltip
                title={
                  appliedSettings && appliedSettings.map((line) => <Box key={line}>{line}</Box>)
                }
              >
                <InfoOutlinedIcon
                  sx={{
                    // em keeps the icon scaled to whatever the header's own font size is.
                    fontSize: "0.7em",
                    verticalAlign: "middle",
                    ml: 0.5,
                    color: "primary.main",
                    opacity: appliedSettings ? 1 : 0,
                    pointerEvents: appliedSettings ? "auto" : "none",
                  }}
                />
              </Tooltip>
            </>
          }
          refresh={
            <Tooltip title="Обновить">
              <IconButton color="inherit" onClick={() => refetch()}>
                <RefreshIcon />
              </IconButton>
            </Tooltip>
          }
          actions={
            canEditWarehouse && (
              // A disabled button swallows its own events, so the tooltip needs a live wrapper.
              <Tooltip title={effectiveWarehouseId === null ? "Сначала выберите склад" : ""}>
                <span>
                  <Button
                    variant="outlined"
                    startIcon={<SettingsIcon />}
                    disabled={effectiveWarehouseId === null}
                    onClick={() => setSettingsOpen(true)}
                  >
                    Настройки склада
                  </Button>
                </span>
              </Tooltip>
            )
          }
        >
          <SearchInput value={inputValue} onChange={setInputValue} />
        </PageGenericHeader>

        <FiltersBar
          activeCount={
            [
              itemTypes.length < PHYSICAL_CATALOG_ITEMS.length,
              isTagFilterActive(tagFilter),
              isArchived !== false,
              isVariation !== null,
              onlyWarnings,
              effectiveOnlyPrintable,
            ].filter(Boolean).length
          }
          // The warehouse stays: the forecast needs one, so it is not counted as a filter
          onReset={() => {
            setItemTypes(PHYSICAL_CATALOG_ITEMS);
            setTagFilter(EMPTY_TAG_FILTER);
            setIsArchived(false);
            setIsVariation(null);
            setOnlyWarnings(false);
            if (showPrintableFilter) setOnlyPrintable(false);
          }}
          actions={
            <Tooltip title="Только предупреждения">
              <ToggleButton
                size="small"
                value="onlyWarnings"
                aria-label="Только предупреждения"
                selected={onlyWarnings}
                onChange={() => setOnlyWarnings(!onlyWarnings)}
                sx={{width: 40, p: 0}}
              >
                <WarningAmberIcon fontSize="small" />
              </ToggleButton>
            </Tooltip>
          }
        >
          {showWarehouseFilter && (
            <WarehousesSelect
              value={filterWarehouseId}
              onChange={setFilterWarehouseId}
              canAutoSelect
              size="small"
              sx={{minWidth: 220}}
            />
          )}

          <CatalogTypesFilter
            value={itemTypes}
            onChange={setItemTypes}
            options={PHYSICAL_CATALOG_ITEMS}
          />

          <CatalogTagsFilter
            value={tagFilter}
            onChange={setTagFilter}
            sx={{minWidth: 220, flexGrow: 1}}
          />

          <ToggleButtonGroup
            exclusive
            size="small"
            value={isArchived ?? null}
            onChange={(_, v: boolean | null) => setIsArchived(v)}
          >
            <ToggleButton value={false} sx={{gap: 0.5}}>
              <StarIcon fontSize="small" />
              Активные
            </ToggleButton>
            <ToggleButton value={true} sx={{gap: 0.5}}>
              <ArchiveIcon fontSize="small" />
              Архивные
            </ToggleButton>
          </ToggleButtonGroup>

          <ToggleButtonGroup
            exclusive
            size="small"
            value={effectiveIsVariation}
            onChange={(_, v: boolean | null) => setIsVariation(v)}
          >
            <ToggleButton value={false} sx={{gap: 0.5}}>
              <Inventory2Icon fontSize="small" />
              Товары
            </ToggleButton>
            <ToggleButton value={true} sx={{gap: 0.5}}>
              <LayersIcon fontSize="small" />
              Вариации
            </ToggleButton>
          </ToggleButtonGroup>

          {showPrintableFilter && (
            <Tooltip describeChild title="Только товары, которые можно напечатать на этом складе">
              <ToggleButton
                size="small"
                value="onlyPrintable"
                selected={effectiveOnlyPrintable}
                onChange={() => setOnlyPrintable(!onlyPrintable)}
                sx={{gap: 0.5}}
              >
                <Printer3dNozzleOutlinedIcon fontSize="small" />
                3D-печать
              </ToggleButton>
            </Tooltip>
          )}
        </FiltersBar>

        <Stack direction="row" sx={{alignItems: "center", flexWrap: "wrap"}} spacing={1}>
          {isVariation === false && (
            <Tooltip title="Расход всех товаров из вариаций позиции; общие участники учитываются один раз. Остаток остаётся собственным">
              <span>
                <FormControlLabel
                  control={
                    <Checkbox
                      checked={consumptionFromVariations}
                      onChange={(e) => setConsumptionFromVariations(e.target.checked)}
                    />
                  }
                  label="Расход из расхода вариаций"
                />
              </span>
            </Tooltip>
          )}
          <Tooltip title="Вариация резервируется под участника, собранного в прошлый раз на этом складе; если такой сборки нет — только в строке самой вариации">
            <span>
              <FormControlLabel
                control={
                  <Checkbox
                    checked={accountForAssembly || accountForAllOrders}
                    disabled={accountForAllOrders}
                    onChange={(e) => setAccountForAssembly(e.target.checked)}
                  />
                }
                label="Учитывать заказы на сборке"
              />
            </span>
          </Tooltip>
          <Tooltip title="Кроме заказов на сборке резервирует черновики и подтверждённые заказы склада целиком">
            <span>
              <FormControlLabel
                control={
                  <Checkbox
                    checked={accountForAllOrders}
                    onChange={(e) => setAccountForAllOrders(e.target.checked)}
                  />
                }
                label="Учитывать все заказы"
              />
            </span>
          </Tooltip>
          <Tooltip title="Товар в пути прибавляется к остатку при расчёте дней и статуса">
            <span>
              <FormControlLabel
                control={
                  <Checkbox
                    checked={accountForInTransit}
                    onChange={(e) => setAccountForInTransit(e.target.checked)}
                  />
                }
                label="Учитывать в пути"
              />
            </span>
          </Tooltip>
        </Stack>

        <DataTableContainer
          isFetching={isFetching}
          count={data?.items.total ?? 0}
          page={page}
          onPageChange={setPage}
          rowsPerPage={pageSize}
          onRowsPerPageChange={setPageSize}
        >
          <Table size="small">
            <TableHead sx={{"& .MuiTableCell-root": {whiteSpace: "nowrap"}}}>
              <TableRow>
                {SORTABLE_COLUMNS.slice(0, 3).map(renderSortableHeader)}
                <TableCell>
                  <Tooltip
                    title={`Классы по расходу склада${data ? ` за ${data.classWindowDays} дн.` : ""}: ABC — доля в расходе, XYZ — его стабильность. Комплекты считаются по компонентам`}
                  >
                    <span>ABC / XYZ</span>
                  </Tooltip>
                </TableCell>
                {SORTABLE_COLUMNS.slice(3).map(renderSortableHeader)}
                <TableCell align="right">
                  <Tooltip
                    title={
                      effectiveConsumptionFromVariations
                        ? "Сколько дней окна расчёта самой позиции не было на складе; расход вариаций исключает дни без суммарного остатка их участников"
                        : "Сколько дней окна расчёта товара не было на складе — эти дни не входят в расход/день"
                    }
                  >
                    <span>Без остатка</span>
                  </Tooltip>
                </TableCell>
                <TableCell align="right">
                  <Tooltip title="Порог предупреждения в днях">
                    <span>Порог</span>
                  </Tooltip>
                </TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {isLoading ? (
                <TableRowLoader colSpan={COLUMN_COUNT} />
              ) : (data?.items.items.length ?? 0) === 0 ? (
                <TableRowEmpty colSpan={COLUMN_COUNT} message={emptyMessage} />
              ) : (
                data?.items.items.map((row) => {
                  const expanded = expandedIds.has(row.catalogItemId);
                  const rowProps = {
                    dimmed: isFetching && !isLoading,
                    canEditThreshold: canEditWarehouse,
                    onOpenItem: openCatalogDrawer,
                    onEditThreshold: editThreshold,
                    withExpandSlot: hasVariationRows,
                  };
                  return (
                    <Fragment key={row.catalogItemId}>
                      <ForecastTableRow
                        row={row}
                        printLink={printLink(row)}
                        {...rowProps}
                        expanded={expanded}
                        onToggleExpanded={
                          row.members ? () => toggleExpanded(row.catalogItemId) : undefined
                        }
                      />
                      {expanded &&
                        row.members?.map((member) => (
                          <ForecastTableRow
                            key={member.catalogItemId}
                            row={member}
                            printLink={printLink(member)}
                            {...rowProps}
                            isMember
                          />
                        ))}
                    </Fragment>
                  );
                })
              )}
            </TableBody>
          </Table>
        </DataTableContainer>
      </Stack>

      <CatalogItemDrawer
        itemId={catalogItemId}
        onClose={closeCatalogDrawer}
        onOpenItem={openCatalogDrawer}
      />

      {effectiveWarehouseId !== null && (
        <>
          <StockForecastSettingsDialog
            open={settingsOpen}
            warehouseId={effectiveWarehouseId}
            onClose={() => setSettingsOpen(false)}
          />
          <StockWarningOverrideDialog
            target={overrideTarget}
            warehouseId={effectiveWarehouseId}
            warehouseWarningDays={data?.warehouseWarningDays ?? null}
            onClose={() => setOverrideTarget(null)}
          />
        </>
      )}
    </>
  );
}

export default ForecastBasePage;
