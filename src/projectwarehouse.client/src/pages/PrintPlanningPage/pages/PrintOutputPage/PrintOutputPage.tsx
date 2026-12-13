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
  printSchedulesGetOptions,
  printersGetWarehousesOptions,
} from "@/api/@tanstack/react-query.gen";
import type {
  PrintAssemblyOptionDto,
  PrintAssemblyReleaseDto,
  PrintOperatorTask,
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
    parseGuid,
    (value) => value,
  );
  const [tab, setTab] = useSyncedWithQueryState<OutputTab>(
    "tab",
    (value) => (value === "assembly" || value === "releases" ? value : "parts"),
    (value) => (value === "parts" ? null : value),
  );
  const [catalogItemId, setCatalogItemId] = useSyncedWithQueryState(
    "catalogItemId",
    parseGuid,
    (value) => value,
  );
  const [assemblyTask, setAssemblyTask] = useSyncedWithQueryState(
    "assemblyTask",
    parseGuid,
    (value) => value,
  );
  function clearAssemblyTarget() {
    setCatalogItemId(null);
    setAssemblyTask(null);
  }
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
          onChange={(_, selected) => {
            setWarehouseId(selected?.id ?? null);
            clearAssemblyTarget();
          }}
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
            <AssemblyTab
              key={`${selected.id}:${catalogItemId}:${assemblyTask}`}
              warehouseId={selected.id}
              canConfirm={canConfirm}
              catalogItemId={catalogItemId}
              assemblyTask={catalogItemId ? assemblyTask : null}
              onClearTarget={clearAssemblyTarget}
            />
          )}
          {tab === "releases" && (
            <ReleasesTab key={selected.id} warehouseId={selected.id} canConfirm={canConfirm} />
          )}
        </>
      )}
    </Stack>
  );
}

function parseGuid(value: string | null) {
  return value && /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i.test(value)
    ? value.toLowerCase()
    : null;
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

type AssemblyTarget = {product: PrintAssemblyOptionDto; requestId: string; quantity: number};

function AssemblyTab({
  warehouseId,
  canConfirm,
  catalogItemId,
  assemblyTask,
  onClearTarget,
}: Props & {
  catalogItemId: string | null;
  assemblyTask: string | null;
  onClearTarget: () => void;
}) {
  const [search, setSearch] = useState("");
  const [target, setTarget] = useState<AssemblyTarget | null>(null);
  const [taskError, setTaskError] = useState<string>();
  const pagination = usePaginatedParams({search: search.trim() || undefined}, [search]);
  const path = {warehouseId};
  const products = useQuery({
    ...printOutputGetAssemblyOptionsOptions({
      path,
      query: catalogItemId ? {catalogItemId, page: 1} : pagination.fetchParams,
    }),
    meta: {suppressGlobalError: true},
  });
  const schedule = useQuery({
    ...printSchedulesGetOptions({path}),
    enabled: assemblyTask !== null,
    meta: {suppressGlobalError: true},
  });
  const matchesTask = (task: PrintOperatorTask) =>
    task.kind === "assemble" &&
    task.id === catalogItemId &&
    (task.demandId ?? task.id) === assemblyTask;
  const task = assemblyTask ? schedule.data?.tasks.find(matchesTask) : undefined;
  const checkingTask = assemblyTask !== null && schedule.isFetching;
  const queryClient = useQueryClient();
  const assemble = useMutation({
    ...printOutputAssembleMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: async () => {
      setTarget(null);
      void queryClient.invalidateQueries({queryKey: byOperation("printOutputGetParts", {path})});
      void queryClient.invalidateQueries({
        queryKey: byOperation("printOutputGetAssemblyOptions", {path}),
      });
      void queryClient.invalidateQueries({queryKey: byOperation("printOutputGetReleases", {path})});
      void queryClient.invalidateQueries({queryKey: byOperation("receiptsGetAll")});
      void queryClient.invalidateQueries({queryKey: byOperation("receiptsGetById")});
      await queryClient.invalidateQueries({queryKey: byOperation("printSchedulesGet", {path})});
    },
  });
  function close() {
    assemble.reset();
    setTaskError(undefined);
    setTarget(null);
  }
  async function saveAssembly({product, requestId}: AssemblyTarget, quantity: number) {
    if (assemblyTask) {
      setTaskError(undefined);
      const current = await schedule.refetch();
      const task = current.data?.tasks.find(matchesTask);
      if (current.isError) {
        setTaskError("Не удалось обновить задачу сборки");
        return;
      }
      if (!task?.isReady || !task.canAct || quantity > (task.quantity ?? 0)) {
        setTaskError("Количество по задаче изменилось. Откройте подтверждение заново.");
        return;
      }
    }
    assemble.mutate({path, body: {catalogItemId: product.id, requestId, quantity}});
  }
  return (
    <Stack spacing={1.5}>
      {catalogItemId ? (
        <Button onClick={onClearTarget} sx={{alignSelf: "flex-start"}}>
          Все товары
        </Button>
      ) : (
        <TextField
          size="small"
          label="Поиск товара"
          value={search}
          onChange={(event) => setSearch(event.target.value)}
          sx={{maxWidth: 360}}
        />
      )}
      {assemblyTask && schedule.isError && (
        <Alert severity="error">Не удалось обновить задачу сборки</Alert>
      )}
      <PrintList
        query={products}
        {...pagination}
        empty={catalogItemId ? "Состав товара не найден" : "Составы товаров не найдены"}
      >
        {(product) => {
          const quantity = assemblyTask
            ? Math.min(product.availableCount, task?.quantity ?? 0)
            : product.availableCount;
          return (
            <Stack
              direction={{xs: "column", sm: "row"}}
              spacing={1}
              sx={{alignItems: {sm: "center"}}}
            >
              <Stack sx={{mr: "auto", overflowWrap: "anywhere"}}>
                <Typography>{product.catalogItemName}</Typography>
                <Typography variant="body2" color="text.secondary">
                  {assemblyTask && schedule.isPending
                    ? "Проверяем задачу сборки…"
                    : assemblyTask && !task?.isReady
                      ? "Задача сейчас недоступна к выполнению"
                      : `Доступно к сборке: ${quantity} шт.`}
                </Typography>
                <Typography variant="body2" color="text.secondary">
                  {product.components
                    .map((part) => `${part.partName} × ${part.quantity}`)
                    .join(", ")}
                </Typography>
              </Stack>
              {canConfirm && (
                <Button
                  disabled={
                    !quantity ||
                    assemble.isPending ||
                    checkingTask ||
                    (assemblyTask !== null && (schedule.isError || !task?.canAct))
                  }
                  onClick={() => setTarget({product, requestId: crypto.randomUUID(), quantity})}
                >
                  Подтвердить сборку
                </Button>
              )}
            </Stack>
          );
        }}
      </PrintList>
      <PrintFormDialog
        target={target}
        title="Подтвердить сборку"
        busy={assemble.isPending || checkingTask}
        onClose={close}
      >
        {(target) => (
          <QuantityForm
            key={target.requestId}
            label={target.product.catalogItemName}
            quantityLabel="Фактически собрано"
            initial={target.quantity}
            minimum={1}
            maximum={target.quantity}
            busy={assemble.isPending || checkingTask}
            error={taskError ?? (assemble.error ? extractErrorMessage(assemble.error) : undefined)}
            onClose={close}
            onSave={(quantity) => saveAssembly(target, quantity)}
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
