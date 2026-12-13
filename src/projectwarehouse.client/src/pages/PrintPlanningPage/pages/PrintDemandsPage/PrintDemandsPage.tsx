import {useState} from "react";
import {
  Alert,
  Autocomplete,
  Button,
  Chip,
  DialogContent,
  Paper,
  Stack,
  TextField,
  Typography,
} from "@mui/material";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {Link} from "react-router";
import {
  printDemandsAcceptMutation,
  printDemandsCloseMutation,
  printDemandsCreateMutation,
  printDemandsGetDefaultsOptions,
  printDemandsGetPlanOptions,
  printDemandsUpdateMutation,
  printersGetWarehousesOptions,
} from "@/api/@tanstack/react-query.gen";
import type {
  PrintDemandCoverage,
  PrintDemandDto,
  PrintDemandPlan,
  PrintProposedBatch,
} from "@/api/types.gen";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import ConfirmDialog from "@/components/ConfirmDialog";
import PageGenericHeader from "@/components/PageGenericHeader";
import PageLoader from "@/components/PageLoader";
import PrintFormDialog from "@/features/printPlanning/PrintFormDialog";
import {
  printPlanningManage,
  printPlanningManageAssigned,
} from "@/features/printPlanning/permissions";
import {useHasWarehousePermission} from "@/hooks/usePermission";
import {useSyncedWithQueryState} from "@/hooks/useSyncedWithQueryState";
import {formatDateOnly} from "@/utils/dateOnly";
import {extractErrorMessage} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";
import PrintDemandForm from "./PrintDemandForm";

const uuid = /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i;
const parseId = (value: string | null) => (value && uuid.test(value) ? value.toLowerCase() : null);

export default function PrintDemandsPage() {
  const [warehouseId, setWarehouseId] = useSyncedWithQueryState(
    "warehouseId",
    parseId,
    (value) => value,
  );
  const [itemId, setItemId] = useSyncedWithQueryState("catalogItemId", parseId, (value) => value);
  const warehouses = useQuery({
    ...printersGetWarehousesOptions(),
    meta: {suppressGlobalError: true},
  });
  const options = warehouses.data ?? [];
  const selected = warehouseId
    ? options.find((warehouse) => warehouse.id === warehouseId)
    : options[0];
  const canEdit = useHasWarehousePermission(
    printPlanningManage,
    printPlanningManageAssigned,
    selected?.id,
  );

  return (
    <Stack spacing={2}>
      <AppBreadcrumbs
        path={[{name: "3D-печать", link: "/print-planning"}, {name: "Потребности"}]}
      />
      <PageGenericHeader title="Потребности">
        <Autocomplete
          options={options}
          value={selected ?? null}
          loading={warehouses.isPending}
          getOptionLabel={(warehouse) => warehouse.name}
          getOptionKey={(warehouse) => warehouse.id}
          onChange={(_, value) => {
            setItemId(null);
            setWarehouseId(value?.id ?? null);
          }}
          renderInput={(params) => <TextField {...params} size="small" label="Склад" />}
          noOptionsText="Нет доступных складов"
          loadingText="Загрузка складов…"
        />
      </PageGenericHeader>
      {warehouses.isError && (
        <Alert severity="error">{extractErrorMessage(warehouses.error)}</Alert>
      )}
      {!warehouses.isPending && !warehouses.isError && !selected && (
        <Alert severity="info">Выберите доступный склад</Alert>
      )}
      {selected && (
        <DemandWorkspace
          key={selected.id}
          warehouseId={selected.id}
          canEdit={canEdit}
          itemId={canEdit ? itemId : null}
          onCloseCreate={() => setItemId(null)}
        />
      )}
    </Stack>
  );
}

function DemandWorkspace({
  warehouseId,
  canEdit,
  itemId,
  onCloseCreate,
}: {
  warehouseId: string;
  canEdit: boolean;
  itemId: string | null;
  onCloseCreate: () => void;
}) {
  const [edited, setEdited] = useState<PrintDemandDto | null>(null);
  const [closing, setClosing] = useState<PrintDemandDto | null>(null);
  const [accepting, setAccepting] = useState<PrintDemandPlan | null>(null);
  const [acceptedCount, setAcceptedCount] = useState<number | null>(null);
  const path = {warehouseId};
  const canReadForecastStatistics = useHasWarehousePermission(
    "statistics.view",
    "statistics.view_assigned",
    warehouseId,
  );
  const canViewWarehouse = useHasWarehousePermission(
    "warehouses.view",
    "warehouses.view_assigned",
    warehouseId,
  );
  const client = useQueryClient();
  const refresh = () =>
    client.invalidateQueries({queryKey: byOperation("printDemandsGetPlan", {path})});
  const plan = useQuery({...printDemandsGetPlanOptions({path}), meta: {suppressGlobalError: true}});
  const create = useMutation({
    ...printDemandsCreateMutation(),
    onSuccess: () => {
      onCloseCreate();
      void refresh();
    },
  });
  const update = useMutation({
    ...printDemandsUpdateMutation(),
    onSuccess: () => {
      setEdited(null);
      void refresh();
    },
  });
  const close = useMutation({
    ...printDemandsCloseMutation(),
    onSuccess: () => {
      setClosing(null);
      void refresh();
    },
  });
  const accept = useMutation({
    ...printDemandsAcceptMutation(),
    onSuccess: (value) => {
      setAccepting(null);
      setAcceptedCount(value.runIds.length);
      void refresh();
      void client.invalidateQueries({queryKey: byOperation("printRunsGetAll")});
    },
    onError: () => void refresh(),
  });
  const proposalSummary = new Map<string, PrintProposedBatch>();
  for (const batch of plan.data?.batches ?? []) {
    const key = `${batch.demandId}:${batch.plateVersionId}:${batch.printerId}`;
    const runCount = (proposalSummary.get(key)?.runCount ?? 0) + batch.runCount;
    proposalSummary.set(key, {...batch, runCount});
  }

  return (
    <>
      <Stack direction="row" spacing={1} sx={{flexWrap: "wrap"}}>
        {canEdit && canReadForecastStatistics && canViewWarehouse && (
          <Button component={Link} to={`/storage/forecast?warehouse=${warehouseId}`}>
            Открыть прогноз остатков
          </Button>
        )}
        <Button onClick={() => void plan.refetch()} disabled={plan.isFetching}>
          Пересчитать
        </Button>
      </Stack>
      {plan.isPending && <PageLoader />}
      {plan.isError && <Alert severity="error">{extractErrorMessage(plan.error)}</Alert>}
      {acceptedCount !== null && (
        <Alert
          severity="success"
          action={
            <Button
              component={Link}
              size="small"
              to={`/print-planning/runs?warehouseId=${warehouseId}`}
            >
              Открыть прогоны
            </Button>
          }
        >
          Добавлено прогонов: {acceptedCount}
        </Alert>
      )}
      {plan.data?.demands.length === 0 && <Alert severity="info">Открытых потребностей нет</Alert>}
      {plan.data?.demands.map((row) => (
        <DemandCard
          key={row.demand.id}
          row={row}
          onEdit={canEdit ? () => setEdited(row.demand) : undefined}
          onClose={
            canEdit
              ? () => {
                  close.reset();
                  setClosing(row.demand);
                }
              : undefined
          }
        />
      ))}
      {plan.data && proposalSummary.size > 0 && (
        <Paper variant="outlined" sx={{p: 2}}>
          <Stack spacing={1}>
            <Typography variant="h6">Предложенные прогоны</Typography>
            {Array.from(proposalSummary, ([key, batch]) => (
              <Typography key={key} variant="body2">
                {batch.plateName} · версия {batch.versionNumber} · {batch.printerName} ·{" "}
                {batch.runCount} × {batch.durationMinutes} мин
              </Typography>
            ))}
            {plan.data.batchLimitReached && (
              <Alert severity="info">
                Для остальной потребности пересчитайте план после добавления этой партии.
              </Alert>
            )}
            {canEdit && (
              <Button
                sx={{alignSelf: "flex-start"}}
                variant="contained"
                disabled={plan.isFetching}
                onClick={() => {
                  accept.reset();
                  setAccepting(plan.data);
                }}
              >
                Добавить в очередь
              </Button>
            )}
          </Stack>
        </Paper>
      )}
      <PrintFormDialog
        target={itemId}
        title="Создать потребность"
        busy={create.isPending}
        onClose={onCloseCreate}
        urlDriven
      >
        {(target) => (
          <CreateDemandContent
            key={target}
            warehouseId={warehouseId}
            itemId={target}
            busy={create.isPending}
            onCancel={onCloseCreate}
            submit={(body) => create.mutateAsync({path, body: {...body, catalogItemId: target}})}
          />
        )}
      </PrintFormDialog>
      <PrintFormDialog
        target={edited}
        title="Изменить потребность"
        busy={update.isPending}
        onClose={() => setEdited(null)}
      >
        {(target) => (
          <DialogContent>
            <Typography sx={{mb: 2}}>{target.catalogItemName}</Typography>
            <PrintDemandForm
              key={target.id}
              initial={target}
              busy={update.isPending}
              onCancel={() => setEdited(null)}
              submit={(body) => update.mutateAsync({path: {...path, id: target.id}, body})}
            />
          </DialogContent>
        )}
      </PrintFormDialog>
      <ConfirmDialog
        open={closing !== null}
        onClose={() => setClosing(null)}
        title="Закрыть потребность?"
        confirmText="Закрыть потребность"
        isPending={close.isPending}
        onConfirm={() => closing && close.mutate({path: {...path, id: closing.id}})}
      >
        {closing?.catalogItemName}
        {close.isError && <Alert severity="error">{extractErrorMessage(close.error)}</Alert>}
      </ConfirmDialog>
      <ConfirmDialog
        open={accepting !== null}
        onClose={() => setAccepting(null)}
        title="Добавить прогоны в очередь?"
        confirmText="Добавить"
        isPending={accept.isPending}
        confirmDisabled={accept.isError}
        onConfirm={() =>
          accepting && accept.mutate({path, body: {proposalToken: accepting.proposalToken}})
        }
      >
        <Typography>
          Прогонов к добавлению:{" "}
          {accepting?.batches.reduce((total, row) => total + row.runCount, 0)}
        </Typography>
        {accept.isError && <Alert severity="error">{extractErrorMessage(accept.error)}</Alert>}
      </ConfirmDialog>
    </>
  );
}

function CreateDemandContent({
  warehouseId,
  itemId,
  busy,
  onCancel,
  submit,
}: {
  warehouseId: string;
  itemId: string;
  busy: boolean;
  onCancel: () => void;
  submit: Parameters<typeof PrintDemandForm>[0]["submit"];
}) {
  const defaults = useQuery({
    ...printDemandsGetDefaultsOptions({path: {warehouseId, catalogItemId: itemId}}),
    meta: {suppressGlobalError: true},
  });
  return (
    <DialogContent>
      {defaults.isPending && <PageLoader />}
      {defaults.isError && <Alert severity="error">{extractErrorMessage(defaults.error)}</Alert>}
      {defaults.data && (
        <>
          <Typography sx={{mb: 2}}>{defaults.data.catalogItemName}</Typography>
          <PrintDemandForm
            initial={defaults.data}
            busy={busy}
            onCancel={onCancel}
            submit={submit}
          />
        </>
      )}
    </DialogContent>
  );
}

function DemandCard({
  row,
  onEdit,
  onClose,
}: {
  row: PrintDemandCoverage;
  onEdit?: () => void;
  onClose?: () => void;
}) {
  const {demand} = row;
  return (
    <Paper variant="outlined" sx={{p: 2}}>
      <Stack spacing={1}>
        <Stack direction="row" spacing={1} sx={{alignItems: "center", flexWrap: "wrap"}}>
          <Typography variant="h6">{demand.catalogItemName}</Typography>
          <Chip
            label={demand.priority === "urgent" ? "Срочный" : "Обычный"}
            color={demand.priority === "urgent" ? "warning" : "default"}
            size="small"
          />
        </Stack>
        <Typography variant="body2">
          Нужно {demand.quantity} к {formatDateOnly(demand.dueDate)}
        </Typography>
        <Typography variant="body2" color="text.secondary">
          На складе {row.stockQuantity} · в приёмке {row.inboundQuantity} · собрано{" "}
          {row.assembledQuantity} · из годных деталей {row.goodPartsQuantity} · назначено{" "}
          {row.assignedQuantity}
        </Typography>
        <Typography variant="body2">
          Не покрыто {row.remainingQuantity} · предложено {row.proposedQuantity}
        </Typography>
        {row.shortfallByDue > 0 && (
          <Typography variant="body2" color="warning.main">
            Не хватает к сроку {row.shortfallByDue}
            {row.lateAssignedQuantity > 0 ? ` · опаздывает ${row.lateAssignedQuantity}` : ""}
            {row.unscheduledAssignedQuantity > 0
              ? ` · назначено без слота ${row.unscheduledAssignedQuantity}`
              : ""}
          </Typography>
        )}
        {row.missingParts.length > 0 && (
          <Typography variant="body2" color="warning.main">
            Без подходящего предложения:{" "}
            {row.missingParts.map((part) => `${part.partName} — ${part.quantity}`).join(", ")}
          </Typography>
        )}
        {onEdit && onClose && (
          <Stack direction="row" spacing={1}>
            <Button size="small" onClick={onEdit}>
              Изменить
            </Button>
            <Button size="small" onClick={onClose}>
              Закрыть
            </Button>
          </Stack>
        )}
      </Stack>
    </Paper>
  );
}
