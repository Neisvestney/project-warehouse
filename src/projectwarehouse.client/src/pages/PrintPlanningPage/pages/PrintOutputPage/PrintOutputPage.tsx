import {useState} from "react";
import {
  Alert,
  Autocomplete,
  Button,
  Chip,
  Link as MuiLink,
  Stack,
  Tab,
  Tabs,
  TextField,
  Typography,
} from "@mui/material";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {Link} from "react-router";
import {
  printOutputAssembleMutation,
  printOutputGetAssemblyOptionsOptions,
  printOutputGetPartsOptions,
  printOutputGetReleasesOptions,
  printOutputSetPartMutation,
  printOutputTransferMutation,
  printersGetWarehousesOptions,
} from "@/api/@tanstack/react-query.gen";
import type {
  PrintAssemblyOptionDto,
  PrintAssemblyReleaseDto,
  PrintPartBalanceDto,
} from "@/api/types.gen";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import PageGenericHeader from "@/components/PageGenericHeader";
import {formatReceiptNumber} from "@/components/receipts/receiptUtils";
import PrintFormDialog from "@/features/printPlanning/PrintFormDialog";
import PrintList from "@/features/printPlanning/PrintList";
import {
  printPlanningConfirm,
  printPlanningConfirmAssigned,
} from "@/features/printPlanning/permissions";
import {useHasWarehousePermission} from "@/hooks/usePermission";
import {usePaginatedParams} from "@/hooks/usePaginatedParams";
import {useSyncedWithQueryState} from "@/hooks/useSyncedWithQueryState";
import {formatDateOnly} from "@/utils/dateOnly";
import {extractErrorMessage} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";
import {QuantityForm, TransferForm} from "./PrintOutputForms";

type Props = {warehouseId: string; canConfirm: boolean};
type OutputTab = "parts" | "assembly" | "releases";

export default function PrintOutputPage() {
  const [warehouseId, setWarehouseId] = useSyncedWithQueryState(
    "warehouseId",
    (value) =>
      value && /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i.test(value) ? value.toLowerCase() : null,
    (value) => value,
  );
  const [tab, setTab] = useSyncedWithQueryState<OutputTab>(
    "tab",
    (value) => (value === "assembly" || value === "releases" ? value : "parts"),
    (value) => (value === "parts" ? null : value),
  );
  const warehouses = useQuery({
    ...printersGetWarehousesOptions(),
    meta: {suppressGlobalError: true},
  });
  const options = warehouses.data ?? [];
  const selected = warehouseId
    ? options.find((warehouse) => warehouse.id === warehouseId)
    : options[0];
  const canConfirm = useHasWarehousePermission(
    printPlanningConfirm,
    printPlanningConfirmAssigned,
    selected?.id,
  );
  return (
    <Stack spacing={2}>
      <AppBreadcrumbs path={[{name: "3D-печать", link: "/print-planning"}, {name: "Выпуск"}]} />
      <PageGenericHeader title="Выпуск">
        <Autocomplete
          options={options}
          value={selected ?? null}
          loading={warehouses.isPending}
          getOptionLabel={(warehouse) => warehouse.name}
          getOptionKey={(warehouse) => warehouse.id}
          onChange={(_, selected) => setWarehouseId(selected?.id ?? null)}
          renderInput={(params) => <TextField {...params} size="small" label="Склад" />}
          noOptionsText="Нет доступных складов"
          loadingText="Загрузка складов…"
        />
      </PageGenericHeader>
      {warehouses.isError && <Alert severity="error">Не удалось загрузить список складов</Alert>}
      {!warehouses.isPending && !warehouses.isError && !selected && (
        <Alert severity="info">
          {warehouseId && options.length ? "Выберите доступный склад" : "Нет доступных складов"}
        </Alert>
      )}
      {selected && (
        <>
          <Tabs value={tab} onChange={(_, value: OutputTab) => setTab(value)} variant="scrollable">
            <Tab value="parts" label="Детали у принтеров" />
            <Tab value="assembly" label="Сборка" />
            <Tab value="releases" label="Выпуск и приёмка" />
          </Tabs>
          {tab === "parts" && (
            <PartsTab key={selected.id} warehouseId={selected.id} canConfirm={canConfirm} />
          )}
          {tab === "assembly" && (
            <AssemblyTab key={selected.id} warehouseId={selected.id} canConfirm={canConfirm} />
          )}
          {tab === "releases" && (
            <ReleasesTab key={selected.id} warehouseId={selected.id} canConfirm={canConfirm} />
          )}
        </>
      )}
    </Stack>
  );
}

function PartsTab({warehouseId, canConfirm}: Props) {
  const [search, setSearch] = useState("");
  const [target, setTarget] = useState<PrintPartBalanceDto | null>(null);
  const pagination = usePaginatedParams({search: search.trim() || undefined}, [search]);
  const path = {warehouseId};
  const parts = useQuery({
    ...printOutputGetPartsOptions({path, query: pagination.fetchParams}),
    meta: {suppressGlobalError: true},
  });
  const queryClient = useQueryClient();
  const save = useMutation({
    ...printOutputSetPartMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => setTarget(null),
    onSettled: () => {
      void queryClient.invalidateQueries({queryKey: byOperation("printOutputGetParts", {path})});
      void queryClient.invalidateQueries({
        queryKey: byOperation("printOutputGetAssemblyOptions", {path}),
      });
    },
  });
  function close() {
    save.reset();
    setTarget(null);
  }
  return (
    <Stack spacing={1.5}>
      <TextField
        size="small"
        label="Поиск детали"
        value={search}
        onChange={(event) => setSearch(event.target.value)}
        sx={{maxWidth: 360}}
      />
      <PrintList query={parts} {...pagination} empty="Детали не найдены">
        {(part) => (
          <Stack direction="row" spacing={1} sx={{alignItems: "center", flexWrap: "wrap"}}>
            <Typography sx={{mr: "auto", overflowWrap: "anywhere"}}>{part.partName}</Typography>
            <Chip size="small" label={`${part.quantity} шт.`} />
            {canConfirm && <Button onClick={() => setTarget(part)}>Изменить остаток</Button>}
          </Stack>
        )}
      </PrintList>
      <PrintFormDialog
        target={target}
        title="Изменить остаток"
        busy={save.isPending}
        onClose={close}
      >
        {(part) => (
          <QuantityForm
            key={part.id}
            label={part.partName}
            quantityLabel="Фактический остаток"
            initial={part.quantity}
            minimum={0}
            busy={save.isPending}
            error={save.error ? extractErrorMessage(save.error) : undefined}
            onClose={close}
            onSave={(quantity) =>
              save.mutate({
                path: {...path, partId: part.id},
                body: {previousQuantity: part.quantity, quantity},
              })
            }
          />
        )}
      </PrintFormDialog>
    </Stack>
  );
}

type AssemblyTarget = {product: PrintAssemblyOptionDto; requestId: string};

function AssemblyTab({warehouseId, canConfirm}: Props) {
  const [search, setSearch] = useState("");
  const [target, setTarget] = useState<AssemblyTarget | null>(null);
  const pagination = usePaginatedParams({search: search.trim() || undefined}, [search]);
  const path = {warehouseId};
  const products = useQuery({
    ...printOutputGetAssemblyOptionsOptions({path, query: pagination.fetchParams}),
    meta: {suppressGlobalError: true},
  });
  const queryClient = useQueryClient();
  const assemble = useMutation({
    ...printOutputAssembleMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      setTarget(null);
      void queryClient.invalidateQueries({queryKey: byOperation("printOutputGetParts", {path})});
      void queryClient.invalidateQueries({
        queryKey: byOperation("printOutputGetAssemblyOptions", {path}),
      });
      void queryClient.invalidateQueries({queryKey: byOperation("printOutputGetReleases", {path})});
      void queryClient.invalidateQueries({queryKey: byOperation("receiptsGetAll")});
      void queryClient.invalidateQueries({queryKey: byOperation("receiptsGetById")});
    },
  });
  function close() {
    assemble.reset();
    setTarget(null);
  }
  return (
    <Stack spacing={1.5}>
      <TextField
        size="small"
        label="Поиск товара"
        value={search}
        onChange={(event) => setSearch(event.target.value)}
        sx={{maxWidth: 360}}
      />
      <PrintList query={products} {...pagination} empty="Составы товаров не найдены">
        {(product) => (
          <Stack
            direction={{xs: "column", sm: "row"}}
            spacing={1}
            sx={{alignItems: {sm: "center"}}}
          >
            <Stack sx={{mr: "auto", overflowWrap: "anywhere"}}>
              <Typography>{product.catalogItemName}</Typography>
              <Typography variant="body2" color="text.secondary">
                Доступно к сборке: {product.availableCount} шт.
              </Typography>
              <Typography variant="body2" color="text.secondary">
                {product.components.map((part) => `${part.partName} × ${part.quantity}`).join(", ")}
              </Typography>
            </Stack>
            {canConfirm && (
              <Button
                disabled={!product.availableCount}
                onClick={() => setTarget({product, requestId: crypto.randomUUID()})}
              >
                Подтвердить сборку
              </Button>
            )}
          </Stack>
        )}
      </PrintList>
      <PrintFormDialog
        target={target}
        title="Подтвердить сборку"
        busy={assemble.isPending}
        onClose={close}
      >
        {({product, requestId}) => (
          <QuantityForm
            key={requestId}
            label={product.catalogItemName}
            quantityLabel="Фактически собрано"
            initial={product.availableCount}
            minimum={1}
            maximum={product.availableCount}
            busy={assemble.isPending}
            error={assemble.error ? extractErrorMessage(assemble.error) : undefined}
            onClose={close}
            onSave={(quantity) =>
              assemble.mutate({
                path,
                body: {catalogItemId: product.id, requestId, quantity},
              })
            }
          />
        )}
      </PrintFormDialog>
    </Stack>
  );
}

function ReleasesTab({warehouseId, canConfirm}: Props) {
  const [target, setTarget] = useState<PrintAssemblyReleaseDto | null>(null);
  const canProcess = useHasWarehousePermission(
    "receipts.edit",
    "receipts.process_assigned",
    warehouseId,
  );
  const pagination = usePaginatedParams({}, []);
  const path = {warehouseId};
  const releases = useQuery({
    ...printOutputGetReleasesOptions({path, query: pagination.fetchParams}),
    meta: {suppressGlobalError: true},
  });
  const queryClient = useQueryClient();
  const transfer = useMutation({
    ...printOutputTransferMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      setTarget(null);
      void queryClient.invalidateQueries({queryKey: byOperation("printOutputGetReleases", {path})});
      void queryClient.invalidateQueries({queryKey: byOperation("receiptsGetAll")});
      void queryClient.invalidateQueries({queryKey: byOperation("receiptsGetById")});
    },
  });
  function close() {
    transfer.reset();
    setTarget(null);
  }
  return (
    <>
      <PrintList query={releases} {...pagination} empty="Выпуска пока нет">
        {(release) => (
          <Stack
            direction={{xs: "column", sm: "row"}}
            spacing={1}
            sx={{alignItems: {sm: "center"}}}
          >
            <Stack spacing={0.5} sx={{mr: "auto", overflowWrap: "anywhere"}}>
              <Typography>
                {release.catalogItemName} · {formatDateOnly(release.localDate)}
              </Typography>
              <Typography variant="body2" color="text.secondary">
                Собрано: {release.quantity} · Передано: {release.transferredCount} · Размещено:{" "}
                {release.placedCount}
              </Typography>
              {release.receiptId && release.receiptNumber != null && (
                <MuiLink
                  component={Link}
                  to={`/operations/receipts/${release.receiptId}`}
                  variant="body2"
                >
                  {formatReceiptNumber(release.receiptNumber)}
                </MuiLink>
              )}
              {release.transferredCount === 0 && (
                <Chip
                  label="Ожидает передачи"
                  variant="outlined"
                  color="warning"
                  size="small"
                  sx={{alignSelf: "start"}}
                />
              )}
            </Stack>
            {canConfirm && canProcess && release.transferredCount === 0 && (
              <Button onClick={() => setTarget(release)}>Выбрать приёмку</Button>
            )}
          </Stack>
        )}
      </PrintList>
      <PrintFormDialog
        target={target}
        title="Передать выпуск в приёмку"
        busy={transfer.isPending}
        onClose={close}
      >
        {(release) => (
          <TransferForm
            key={release.id}
            warehouseId={warehouseId}
            busy={transfer.isPending}
            error={transfer.error ? extractErrorMessage(transfer.error) : undefined}
            onClose={close}
            onSave={(receiptId) =>
              transfer.mutate({path: {...path, id: release.id}, body: {receiptId}})
            }
          />
        )}
      </PrintFormDialog>
    </>
  );
}
