import {useState} from "react";
import {
  Button,
  Chip,
  MenuItem,
  Select,
  Stack,
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableRow,
  TableSortLabel,
  ToggleButton,
  ToggleButtonGroup,
  Typography,
} from "@mui/material";
import ArchiveIcon from "@mui/icons-material/Archive";
import AddIcon from "@mui/icons-material/Add";
import AutoFixHighIcon from "@mui/icons-material/AutoFixHigh";
import StarIcon from "@mui/icons-material/Star";
import SyncAltIcon from "@mui/icons-material/SyncAlt";
import {useQuery, useQueryClient} from "@tanstack/react-query";
import {
  marketplacesGetAccountQueryKey,
  marketplacesGetCardsOptions,
} from "@/api/@tanstack/react-query.gen";
import {usePaginatedParams} from "@/hooks/usePaginatedParams";
import {useSelectedItems} from "@/hooks/useSelectedItems";
import {useSettledValue} from "@/hooks/useSettledValue";
import {byOperation} from "@/utils/queryKeys";
import BulkBar from "@/components/BulkBar";
import SelectionTableCell from "@/components/SelectionTableCell";
import CreateCardItemsDialog from "./CreateCardItemsDialog";
import {useSyncedWithQueryState} from "@/hooks/useSyncedWithQueryState";
import {useTableSort} from "@/hooks/useTableSort";
import {useHasPermission} from "@/hooks/usePermission";
import FiltersBar from "@/components/FiltersBar";
import CopyableText from "@/components/CopyableText";
import DataTableContainer from "@/components/DataTableContainer";
import TableRowLoader from "@/components/TableRowLoader";
import TableRowEmpty from "@/components/TableRowEmpty";
import {CatalogItemLink} from "@/components/catalog/CatalogItemLink";
import SearchWithItemsInput from "@/components/catalog/SearchWithItemsInput";
import {useOpenCatalogItem} from "@/components/catalog/CatalogItemDrawerContext";
import CardImage from "@/components/marketplace/CardImage.tsx";
import CardMappingChip from "../../components/CardMappingChip";
import AutoMapCardsDialog from "../../components/AutoMapCardsDialog";
import RebindExternalOrdersDialog from "../../components/RebindExternalOrdersDialog";
import CardMappingDialog from "./CardMappingDialog";
import {
  ALL_MAPPING_STATES,
  MAPPING_STATE_LABELS,
  formatPrice,
} from "@/components/marketplace/marketplaceUtils.ts";
import type {
  MarketplaceCardDto,
  MarketplaceCardMappingState,
  MarketplaceCardSortBy,
} from "@/api/types.gen";

const SORT_COLUMNS: {key: MarketplaceCardSortBy; label: string}[] = [
  {key: "name", label: "Название"},
  {key: "offerId", label: "Артикул"},
  {key: "price", label: "Цена"},
  {key: "syncedAt", label: "Обновлена"},
];

interface AccountCardsTabProps {
  accountId: string;
}

function AccountCardsTab({accountId}: AccountCardsTabProps) {
  const queryClient = useQueryClient();
  const canMap = useHasPermission("integrations.map");
  const canCreate = useHasPermission(["integrations.map", "catalog.edit"], "all");
  const [creating, setCreating] = useState<MarketplaceCardDto[] | null>(null);
  const columnCount = canCreate ? 9 : 8;
  const openCatalogItem = useOpenCatalogItem();

  const [editingCard, setEditingCard] = useState<MarketplaceCardDto | null>(null);
  const [isAutoMapOpen, setAutoMapOpen] = useState(false);
  const [isRebindOpen, setRebindOpen] = useState(false);

  const [searchString, setSearchString] = useSyncedWithQueryState(
    "search",
    (q) => (typeof q === "string" ? q : ""),
    (v) => v || null,
  );

  const [mappingState, setMappingState] = useSyncedWithQueryState<MarketplaceCardMappingState>(
    "mappingState",
    (q) =>
      ALL_MAPPING_STATES.includes(q as MarketplaceCardMappingState)
        ? (q as MarketplaceCardMappingState)
        : "all",
    (v) => (v === "all" ? null : v),
  );

  const [isArchived, setIsArchived] = useSyncedWithQueryState<boolean | null>(
    "archived",
    (q) => (q === "only" ? true : q === "true" ? null : false),
    (v) => (v === true ? "only" : v === null ? "true" : null),
  );

  const [catalogItemIds, setCatalogItemIds] = useSyncedWithQueryState<string[]>(
    "item",
    (q) => (typeof q === "string" && q ? q.split(",").filter(Boolean) : []),
    (v) => v.join(",") || null,
  );

  const {sortBy, sortOrder, handleSortClick} = useTableSort(SORT_COLUMNS, "name");

  // searchString is already debounced by the search field, so it goes with the immediate params
  const {fetchParams, page, setPage, pageSize, setPageSize} = usePaginatedParams(
    {},
    [],
    {
      searchString: searchString || undefined,
      catalogItemIds: catalogItemIds.length > 0 ? catalogItemIds : undefined,
      mappingState,
      isArchived: isArchived ?? undefined,
      includeArchived: isArchived === null,
      sortBy,
      sortOrder,
    },
    [searchString, catalogItemIds, mappingState, isArchived, sortBy, sortOrder],
    {defaultPageSize: 50},
  );

  const listQueryOptions = marketplacesGetCardsOptions({
    path: {id: accountId},
    query: fetchParams,
  });
  const {data, isLoading, isFetching, dataUpdatedAt} = useQuery(listQueryOptions);
  const settled = useSettledValue(data, isFetching);
  const selection = useSelectedItems((card: MarketplaceCardDto) => card.id, data?.items);
  const unmapped = selection.selectedItems.filter((card) => !card.catalogItemId);
  const total = settled?.total ?? 0;
  const unmappedCount = settled?.meta.unmapped ?? 0;

  const invalidate = async () => {
    await queryClient.invalidateQueries({
      queryKey: byOperation("marketplacesGetCards", {path: {id: accountId}}),
    });
    await queryClient.invalidateQueries({
      queryKey: marketplacesGetAccountQueryKey({path: {id: accountId}}),
    });
  };

  return (
    <Stack spacing={2}>
      <FiltersBar
        activeCount={
          [
            searchString,
            catalogItemIds.length > 0,
            mappingState !== "all",
            isArchived !== false,
          ].filter(Boolean).length
        }
        onReset={() => {
          setSearchString("");
          setCatalogItemIds([]);
          setMappingState("all");
          setIsArchived(false);
        }}
        actions={
          canMap ? (
            <>
              <Button
                variant="outlined"
                size="small"
                startIcon={<AutoFixHighIcon />}
                onClick={() => setAutoMapOpen(true)}
              >
                Сопоставить автоматически
              </Button>
              <Button
                variant="outlined"
                size="small"
                startIcon={<SyncAltIcon />}
                onClick={() => setRebindOpen(true)}
              >
                Перепривязать внешние заказы
              </Button>
            </>
          ) : null
        }
      >
        <SearchWithItemsInput
          text={searchString}
          onTextChange={setSearchString}
          itemIds={catalogItemIds}
          onItemIdsChange={setCatalogItemIds}
          sx={{minWidth: 280, flexGrow: 1}}
        />
        <Select
          value={mappingState}
          onChange={(e) => setMappingState(e.target.value as MarketplaceCardMappingState)}
          size="small"
          sx={{minWidth: 220}}
        >
          {ALL_MAPPING_STATES.map((s) => (
            <MenuItem key={s} value={s}>
              {MAPPING_STATE_LABELS[s]}
            </MenuItem>
          ))}
        </Select>
        <ToggleButtonGroup
          exclusive
          size="small"
          value={isArchived}
          aria-label="Архив карточек"
          onChange={(_, value: boolean | null) => setIsArchived(value)}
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
      </FiltersBar>
      <BulkBar
        count={canCreate ? selection.selectedItems.length : 0}
        countLabel={{one: "карточка выбрана", few: "карточки выбрано", many: "карточек выбрано"}}
        onClear={selection.clear}
        info={[
          {key: "total", label: "Всего:", value: total.toLocaleString("ru-RU")},
          {
            key: "mapped",
            label: "Привязано:",
            value: (total - unmappedCount).toLocaleString("ru-RU"),
          },
          {key: "unmapped", label: "Без привязки:", value: unmappedCount.toLocaleString("ru-RU")},
        ]}
        infoLoading={isFetching}
        actions={
          canCreate
            ? [
                {
                  key: "create",
                  label: "Создать позиции каталога",
                  icon: <AddIcon />,
                  count: unmapped.length,
                  disabled: unmapped.length === 0,
                  primary: true,
                  onClick: () => setCreating(unmapped),
                },
              ]
            : []
        }
      />
      <DataTableContainer
        isFetching={isFetching}
        count={data?.total ?? 0}
        page={page}
        onPageChange={setPage}
        rowsPerPage={pageSize}
        onRowsPerPageChange={setPageSize}
      >
        <Table size="small">
          <TableHead>
            <TableRow>
              {canCreate && (
                <SelectionTableCell
                  checked={selection.allPageSelected}
                  indeterminate={!selection.allPageSelected && selection.somePageSelected}
                  onCheck={selection.toggleAll}
                  checkboxLabel="Выбрать все карточки на странице"
                />
              )}
              <TableCell />
              {SORT_COLUMNS.map(({key, label}) => (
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
              <TableCell>SKU</TableCell>
              <TableCell>Позиция каталога</TableCell>
              <TableCell>Привязка</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {isLoading ? (
              <TableRowLoader colSpan={columnCount} />
            ) : data?.items.length === 0 ? (
              <TableRowEmpty colSpan={columnCount} message="Карточки не найдены" />
            ) : (
              data?.items.map((card) => (
                <TableRow
                  key={card.id}
                  selected={canCreate && selection.isSelected(card.id)}
                  hover
                  sx={{
                    cursor: canMap ? "pointer" : "default",
                    opacity: isFetching && !isLoading ? 0.5 : 1,
                    transition: "opacity 0.2s",
                  }}
                  onClick={() => canMap && setEditingCard(card)}
                >
                  {canCreate && (
                    <SelectionTableCell
                      checked={selection.isSelected(card.id)}
                      onCheck={(extendRange) => selection.toggle(card, extendRange)}
                      checkboxLabel={`Выбрать карточку ${card.offerId}`}
                    />
                  )}
                  <TableCell sx={{width: 56}}>
                    <CardImage src={card.primaryImageUrl} name={card.name} />
                  </TableCell>
                  <TableCell>
                    <Stack direction="row" spacing={1} sx={{alignItems: "center"}}>
                      <span>{card.name}</span>
                      {card.isArchived && <Chip label="Архивная" size="small" variant="outlined" />}
                      {card.isMarkedArchived && (
                        <Chip
                          label="Не используется"
                          size="small"
                          variant="outlined"
                          color="warning"
                        />
                      )}
                    </Stack>
                  </TableCell>
                  <TableCell sx={{fontFamily: "monospace"}}>
                    <CopyableText value={card.offerId} />
                  </TableCell>
                  <TableCell>{formatPrice(card.price, card.currencyCode)}</TableCell>
                  <TableCell>{new Date(card.syncedAt).toLocaleDateString("ru-RU")}</TableCell>
                  <TableCell sx={{fontFamily: "monospace"}}>{card.sku ?? "—"}</TableCell>
                  <TableCell>
                    {card.catalogItemId ? (
                      <CatalogItemLink catalogItemId={card.catalogItemId} onOpen={openCatalogItem}>
                        <Stack>
                          <Typography variant="body2">{card.catalogItemFullName}</Typography>
                          <Typography variant="caption" color="text.secondary">
                            {card.catalogItemArticle}
                          </Typography>
                        </Stack>
                      </CatalogItemLink>
                    ) : (
                      "—"
                    )}
                  </TableCell>
                  <TableCell>
                    <CardMappingChip card={card} />
                  </TableCell>
                </TableRow>
              ))
            )}
          </TableBody>
        </Table>
      </DataTableContainer>

      {canCreate && (
        <CreateCardItemsDialog
          cards={creating}
          accountId={accountId}
          onClose={() => setCreating(null)}
          onCreated={() => {
            selection.clear();
            void invalidate();
            for (const id of [
              "catalogGetAll",
              "marketplacesGetAccounts",
              "marketplacesGetUnmappedCount",
            ])
              void queryClient.invalidateQueries({queryKey: byOperation(id)});
          }}
        />
      )}

      <CardMappingDialog
        card={editingCard}
        onClose={() => setEditingCard(null)}
        onSaved={(updated) => {
          selection.updateSelected(updated);
          return invalidate();
        }}
        dataUpdatedAt={dataUpdatedAt}
      />

      <AutoMapCardsDialog
        open={isAutoMapOpen}
        onClose={() => setAutoMapOpen(false)}
        onApplied={selection.removeIds}
        accountId={accountId}
      />

      <RebindExternalOrdersDialog
        open={isRebindOpen}
        onClose={() => setRebindOpen(false)}
        accountId={accountId}
      />
    </Stack>
  );
}

export default AccountCardsTab;
