import {useEffect, useState} from "react";
import {
  Alert,
  Autocomplete,
  Box,
  Button,
  Chip,
  IconButton,
  Link,
  Stack,
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableRow,
  TextField,
  Tooltip,
  Typography,
} from "@mui/material";
import AddIcon from "@mui/icons-material/Add";
import ChevronRightIcon from "@mui/icons-material/ChevronRight";
import DeleteIcon from "@mui/icons-material/Delete";
import EditOutlinedIcon from "@mui/icons-material/EditOutlined";
import LanOutlinedIcon from "@mui/icons-material/LanOutlined";
import RefreshIcon from "@mui/icons-material/Refresh";
import RouterOutlinedIcon from "@mui/icons-material/RouterOutlined";
import SearchIcon from "@mui/icons-material/Search";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {Link as RouterLink} from "react-router";
import {
  printerConnectionsRefreshMutation,
  printersDeleteMutation,
  printersGetAllOptions,
  printersGetByIdOptions,
  printersGetStatusesOptions,
  printersGetWarehousesOptions,
} from "@/api/@tanstack/react-query.gen";
import type {PrinterConnectionStatus, PrinterDto, PrinterStatusDto} from "@/api/types.gen";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import ConfirmDialog from "@/components/ConfirmDialog";
import FiltersBar from "@/components/FiltersBar";
import PageGenericHeader from "@/components/PageGenericHeader";
import DataTableContainer from "@/components/DataTableContainer";
import TableRowEmpty from "@/components/TableRowEmpty";
import TableRowLoader from "@/components/TableRowLoader";
import {
  printPlanningManage,
  printPlanningManageAssigned,
} from "@/features/printPlanning/permissions";
import {printerTypeLabels} from "@/features/printPlanning/printerTypes";
import {useHasPermission, useHasWarehousePermission} from "@/hooks/usePermission";
import {usePaginatedParams} from "@/hooks/usePaginatedParams";
import {useSyncedWithQueryState} from "@/hooks/useSyncedWithQueryState";
import {errorCodeMessages, extractErrorMessage} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";
import PrinterDialog, {type PrinterFormTarget} from "./PrinterDialog";
import PrinterDiscoveryDialog, {type PrinterDiscoveryTarget} from "./PrinterDiscoveryDialog";
import {formatStatusTime} from "./statusTime";
import {useRealtimeStatusRefresh} from "./useRealtimeStatusRefresh";
import WarehouseGatewaysDrawer from "./WarehouseGatewaysDrawer";

const COLUMN_COUNT = 5;

const connectionLabels: Record<PrinterConnectionStatus, string> = {
  unmanaged: "Без телеметрии",
  notConfigured: "Не подключён",
  gatewayOffline: "Шлюз недоступен",
  printerUnavailable: "Принтер недоступен",
  online: "На связи",
};

const connectionColors = {
  unmanaged: "default",
  notConfigured: "default",
  gatewayOffline: "warning",
  printerUnavailable: "warning",
  online: "success",
} as const satisfies Record<PrinterConnectionStatus, "default" | "warning" | "success">;

const activityLabels: ReadonlyMap<string, string> = new Map([
  ["ready", "Готов к печати"],
  ["busy", "Занят"],
  ["calibrate_doing", "Калибруется"],
  ["error", "Ошибка принтера"],
  ["heating", "Нагревается"],
  ["preparing", "Готовится к печати"],
  ["printing", "Печатает"],
  ["pausing", "Переходит на паузу"],
  ["pause", "На паузе"],
  ["canceling", "Отменяет печать"],
  ["cancel", "Печать отменена"],
  ["completed", "Печать завершена"],
  ["downloading", "Получает файл"],
  ["cloud_slicing", "Нарезает модель"],
  ["sending", "Передаёт данные"],
  ["unzipping", "Распаковывает файл"],
]);

const activeJobStates = new Set(["preparing", "printing", "pausing", "pause", "canceling"]);

function parseId(value: string | null) {
  return value && /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i.test(value)
    ? value.toLowerCase()
    : null;
}

function PrintersPage() {
  const queryClient = useQueryClient();
  const [dialog, setDialog] = useState<PrinterFormTarget | null>(null);
  const [gatewayTarget, setGatewayTarget] = useState<{warehouseId: string | null} | null>(null);
  const [discovery, setDiscovery] = useState<PrinterDiscoveryTarget | null>(null);
  const [deleting, setDeleting] = useState<PrinterDto | null>(null);
  const [warehouseId, setWarehouseId] = useSyncedWithQueryState(
    "warehouseId",
    parseId,
    (value) => value,
  );
  const [printerId, setPrinterId] = useSyncedWithQueryState("printerId", parseId, (value) => value);
  const {fetchParams, page, setPage, pageSize, setPageSize} = usePaginatedParams(
    {},
    [],
    {warehouseId: warehouseId ?? undefined},
    [warehouseId],
  );
  const printers = useQuery({...printersGetAllOptions({query: fetchParams}), enabled: !printerId});
  const focusedPrinter = useQuery({
    ...printersGetByIdOptions({path: {id: printerId ?? ""}}),
    enabled: !!printerId,
    meta: {suppressGlobalError: true, suppressGlobalNotFound: true},
  });
  const listQuery = printerId ? focusedPrinter : printers;
  const rows = printerId
    ? focusedPrinter.data
      ? [focusedPrinter.data]
      : []
    : (printers.data?.items ?? []);
  const printerIds = rows.map((printer) => printer.id).sort();
  const hasManagedPrinters = rows.some((printer) => printer.gatewayId);
  const {isWatching} = useRealtimeStatusRefresh(
    "printer",
    printerIds,
    byOperation("printersGetStatuses"),
  );
  const statuses = useQuery({
    ...printersGetStatusesOptions({query: {id: printerIds}}),
    enabled: printerIds.length > 0,
    refetchInterval: (query) =>
      isWatching && query.state.status !== "error" ? (hasManagedPrinters ? 15_000 : false) : 30_000,
    retry: false,
    meta: {suppressGlobalError: true, suppressGlobalNotFound: true},
  });
  const statusesByPrinter = new Map(statuses.data?.map((status) => [status.id, status] as const));
  const [now, setNow] = useState(Date.now);
  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 5_000);
    return () => window.clearInterval(timer);
  }, []);
  const warehouseQuery = useQuery(printersGetWarehousesOptions());
  const warehouses = warehouseQuery.data ?? [];
  const knownWarehouse = warehouses.find((warehouse) => warehouse.id === warehouseId);
  const unavailableWarehouse =
    !knownWarehouse && warehouseId
      ? {id: warehouseId, name: warehouseQuery.isPending ? "Загрузка склада…" : "Склад недоступен"}
      : null;
  const canManage = useHasPermission([printPlanningManage, printPlanningManageAssigned]);
  const canRefresh = useHasWarehousePermission(
    printPlanningManage,
    printPlanningManageAssigned,
    knownWarehouse?.id,
  );
  const remove = useMutation({
    ...printersDeleteMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: async () => {
      setDeleting(null);
      await Promise.all([
        queryClient.invalidateQueries({queryKey: byOperation("printersGetAll")}),
        queryClient.invalidateQueries({queryKey: byOperation("printersGetById")}),
        queryClient.invalidateQueries({queryKey: byOperation("printSchedulesGet")}),
        queryClient.invalidateQueries({queryKey: byOperation("printDemandsGetPlan")}),
        queryClient.invalidateQueries({queryKey: byOperation("printDemandsGetEligible")}),
      ]);
    },
  });
  const refresh = useMutation({
    ...printerConnectionsRefreshMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: async () => {
      void queryClient.invalidateQueries({queryKey: byOperation("printersGetStatuses")});
      await Promise.all([
        queryClient.invalidateQueries({queryKey: byOperation("printersGetAll")}),
        queryClient.invalidateQueries({queryKey: byOperation("printersGetById")}),
        queryClient.invalidateQueries({queryKey: byOperation("printSchedulesGet")}),
        queryClient.invalidateQueries({queryKey: byOperation("printRunsGetAll")}),
      ]);
    },
  });

  return (
    <Stack spacing={2}>
      <AppBreadcrumbs path={[{name: "3D-печать", link: "/print-planning"}, {name: "Принтеры"}]} />
      <PageGenericHeader
        title="Принтеры"
        refresh={
          <IconButton
            aria-label="Обновить список"
            onClick={() => {
              void listQuery.refetch();
              if (printerIds.length) void statuses.refetch();
            }}
          >
            <RefreshIcon />
          </IconButton>
        }
        actions={
          canManage && (
            <>
              <Button
                variant="outlined"
                size="small"
                startIcon={<RouterOutlinedIcon />}
                onClick={() => setGatewayTarget({warehouseId})}
              >
                Шлюзы
              </Button>
              <Button
                variant="outlined"
                size="small"
                startIcon={<SearchIcon />}
                onClick={() => setDiscovery({warehouseId})}
              >
                Найти принтеры
              </Button>
              <Button
                variant="outlined"
                size="small"
                startIcon={<RefreshIcon />}
                loading={refresh.isPending}
                disabled={!canRefresh}
                onClick={() => {
                  if (knownWarehouse) refresh.mutate({path: {warehouseId: knownWarehouse.id}});
                }}
              >
                Обновить данные принтеров
              </Button>
              <Button
                variant="outlined"
                size="small"
                endIcon={<AddIcon />}
                onClick={() => setDialog({printer: null, warehouseId})}
              >
                Добавить принтер
              </Button>
            </>
          )
        }
      />
      <FiltersBar
        activeCount={Number(!!warehouseId) + Number(!!printerId)}
        onReset={() => {
          setWarehouseId(null);
          setPrinterId(null);
        }}
        actions={
          printerId && (
            <Chip
              label={focusedPrinter.data?.name ?? "Выбранный принтер"}
              size="small"
              color="primary"
              variant="outlined"
              onDelete={() => setPrinterId(null)}
            />
          )
        }
      >
        <Autocomplete
          sx={{minWidth: 200}}
          options={unavailableWarehouse ? [unavailableWarehouse, ...warehouses] : warehouses}
          value={knownWarehouse ?? unavailableWarehouse}
          loading={warehouseQuery.isPending}
          getOptionLabel={(warehouse) => warehouse.name}
          getOptionKey={(warehouse) => warehouse.id}
          onChange={(_, warehouse) => {
            setWarehouseId(warehouse?.id ?? null);
            setPrinterId(null);
          }}
          renderInput={(params) => (
            <TextField {...params} size="small" label="Склад" placeholder="Все склады" />
          )}
          noOptionsText="Нет доступных складов"
          loadingText="Загрузка складов…"
        />
      </FiltersBar>
      {refresh.variables?.path.warehouseId === warehouseId && refresh.error && (
        <Alert severity="error" onClose={() => refresh.reset()}>
          {extractErrorMessage(refresh.error)}
        </Alert>
      )}
      {refresh.variables?.path.warehouseId === warehouseId && refresh.data && (
        <Alert
          severity={refresh.data.some((item) => item.error) ? "warning" : "success"}
          onClose={() => refresh.reset()}
        >
          {refresh.data.length ? (
            <Stack spacing={0.25}>
              {refresh.data.map((item) => (
                <Typography key={item.id} variant="body2">
                  {item.name} — {item.error ? errorCodeMessages[item.error] : "данные получены"}
                </Typography>
              ))}
            </Stack>
          ) : (
            "На складе нет подключённых принтеров"
          )}
        </Alert>
      )}
      {listQuery.isError ? (
        <Alert severity="error">
          {printerId
            ? extractErrorMessage(focusedPrinter.error)
            : "Не удалось загрузить список принтеров"}
        </Alert>
      ) : (
        <DataTableContainer
          isFetching={listQuery.isFetching}
          count={printerId ? rows.length : (printers.data?.total ?? 0)}
          page={printerId ? 1 : page}
          onPageChange={setPage}
          rowsPerPage={pageSize}
          onRowsPerPageChange={setPageSize}
        >
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell>Принтер</TableCell>
                <TableCell sx={{display: {xs: "none", sm: "table-cell"}}}>Тип и модель</TableCell>
                <TableCell sx={{display: {xs: "none", sm: "table-cell"}}}>Склад</TableCell>
                <TableCell>Состояние</TableCell>
                <TableCell padding="none" />
              </TableRow>
            </TableHead>
            <TableBody>
              {listQuery.isPending ? (
                <TableRowLoader colSpan={COLUMN_COUNT} />
              ) : rows.length ? (
                rows.map((printer) => (
                  <PrinterRow
                    key={printer.id}
                    printer={printer}
                    status={statusesByPrinter.get(printer.id)}
                    statusPending={statuses.isPending}
                    now={now}
                    onConnect={() => setDiscovery({warehouseId: printer.warehouseId, printer})}
                    onEdit={() => setDialog({printer, warehouseId: printer.warehouseId})}
                    onDelete={() => {
                      remove.reset();
                      setDeleting(printer);
                    }}
                  />
                ))
              ) : (
                <TableRowEmpty colSpan={COLUMN_COUNT} message="Принтеров пока нет" />
              )}
            </TableBody>
          </Table>
        </DataTableContainer>
      )}
      <PrinterDialog target={dialog} onClose={() => setDialog(null)} />
      <PrinterDiscoveryDialog target={discovery} onClose={() => setDiscovery(null)} />
      <WarehouseGatewaysDrawer target={gatewayTarget} onClose={() => setGatewayTarget(null)} />
      <ConfirmDialog
        open={deleting !== null}
        title="Удалить принтер?"
        confirmText="Удалить"
        confirmColor="error"
        isPending={remove.isPending}
        onClose={() => setDeleting(null)}
        onConfirm={() => {
          if (deleting) remove.mutate({path: {id: deleting.id}});
        }}
      >
        {deleting && (
          <Typography>
            Принтер «{deleting.name}» будет удалён из справочника склада «{deleting.warehouseName}».
          </Typography>
        )}
        {remove.error && (
          <Alert severity="error" sx={{mt: 1}}>
            {extractErrorMessage(remove.error)}
          </Alert>
        )}
      </ConfirmDialog>
    </Stack>
  );
}

function PrinterRow({
  printer,
  status,
  statusPending,
  now,
  onEdit,
  onDelete,
  onConnect,
}: {
  printer: PrinterDto;
  status: PrinterStatusDto | undefined;
  statusPending: boolean;
  now: number;
  onEdit: () => void;
  onDelete: () => void;
  onConnect: () => void;
}) {
  const canEdit = useHasWarehousePermission(
    printPlanningManage,
    printPlanningManageAssigned,
    printer.warehouseId,
  );
  const typeAndModel =
    printer.type === "unmanaged" && printer.model
      ? `${printerTypeLabels[printer.type]} · ${printer.model}`
      : printerTypeLabels[printer.type];

  return (
    <TableRow hover sx={{height: 60}}>
      <TableCell sx={{overflowWrap: "anywhere"}}>
        <Typography variant="body2" sx={{fontWeight: 600}}>
          {printer.name}
        </Typography>
        {printer.serialNumber && (
          <Typography variant="caption" color="text.secondary" sx={{display: "block"}}>
            {printer.serialNumber}
            {printer.gatewayId && printer.ip ? ` · ${printer.ip}` : " · шлюз не привязан"}
          </Typography>
        )}
        <Box sx={{display: {xs: "block", sm: "none"}}}>
          <Typography variant="caption" color="text.secondary">
            {typeAndModel} · {printer.warehouseName}
          </Typography>
        </Box>
      </TableCell>
      <TableCell sx={{display: {xs: "none", sm: "table-cell"}, overflowWrap: "anywhere"}}>
        {typeAndModel}
      </TableCell>
      <TableCell sx={{display: {xs: "none", sm: "table-cell"}}}>{printer.warehouseName}</TableCell>
      <TableCell>
        <PrinterStatus printer={printer} status={status} pending={statusPending} now={now} />
      </TableCell>
      <TableCell align="right" padding="none">
        {canEdit && (
          <Stack direction="row" sx={{justifyContent: "flex-end"}}>
            {printer.type === "flashForgeAdventurer5M" && (
              <IconButton
                size="small"
                onClick={onConnect}
                aria-label={`Подключение ${printer.name}`}
              >
                <LanOutlinedIcon fontSize="small" />
              </IconButton>
            )}
            <IconButton size="small" onClick={onEdit} aria-label={`Редактировать ${printer.name}`}>
              <EditOutlinedIcon fontSize="small" />
            </IconButton>
            <IconButton
              size="small"
              onClick={onDelete}
              aria-label={`Удалить принтер ${printer.name}`}
            >
              <DeleteIcon fontSize="small" />
            </IconButton>
          </Stack>
        )}
      </TableCell>
    </TableRow>
  );
}

function PrinterStatus({
  printer,
  status,
  pending,
  now,
}: {
  printer: PrinterDto;
  status: PrinterStatusDto | undefined;
  pending: boolean;
  now: number;
}) {
  const connection = status
    ? status.connection
    : printer.type === "unmanaged"
      ? "unmanaged"
      : !printer.gatewayId
        ? "notConfigured"
        : null;
  const run = status?.wmsRun;
  const observedAt = status?.observedAt;
  const staleAfter = run?.tracksPrinterTelemetry && run.status === "printing" ? 30_000 : 90_000;
  const stale =
    (connection === "online" || connection === "printerUnavailable") &&
    (status?.previouslyObserved || (observedAt && now - Date.parse(observedAt) > staleAfter));
  const gatewayUploading = status?.gatewayUploading && connection !== "gatewayOffline";
  const waitingForStatus = gatewayUploading && (stale || !observedAt);
  const connectionLabel = connection
    ? connectionLabels[connection]
    : pending
      ? "Загрузка статуса…"
      : "Нет данных";
  const statusTime = observedAt
    ? `${connection === "gatewayOffline" ? "Связь потеряна" : "Статус получен"} ${formatStatusTime(observedAt)}`
    : connection === "unmanaged" || connection === "notConfigured"
      ? "Статус по настройкам принтера"
      : "Время получения статуса неизвестно";
  const activity = status?.activity;
  const activityLabel =
    connection === "online"
      ? (activityLabels.get(activity ?? "") ?? "Неизвестное состояние")
      : null;
  const fileName = connection === "online" && !status?.matchesWmsRun ? status?.fileName : null;
  const bedOccupied = status?.bedOccupied;
  const runLabel =
    run?.status === "awaitingRemoval"
      ? "Ожидает снятия"
      : run?.status === "awaitingCleanup"
        ? "Ожидает очистки"
        : run?.remoteNeedsReview
          ? "Нужна сверка"
          : run?.remoteStartUnconfirmed
            ? "Ожидает подтверждения запуска"
            : run?.tracksPrinterTelemetry
              ? "Прогон WMS в работе"
              : "Ручной прогон · в работе";

  const taskSubtitle = [
    run && runLabel,
    !fileName && bedOccupied && activityLabel,
    !printer.isActive && "Выведен из планирования",
  ]
    .filter(Boolean)
    .join(" · ");
  const fileTask = fileName && (
    <Box sx={{pt: bedOccupied ? 0.5 : 0}}>
      <Typography variant="body2" sx={{fontWeight: bedOccupied ? 400 : 600}}>
        {fileName}
      </Typography>
      <Typography variant="caption" color="text.secondary">
        {activityLabel}
        {activity && activeJobStates.has(activity) && " · без привязки к WMS"}
      </Typography>
    </Box>
  );

  return (
    <Stack spacing={0.25} sx={{alignItems: "flex-start", overflowWrap: "anywhere"}}>
      {run ? (
        <Link
          component={RouterLink}
          to={`/print-planning/runs?runId=${run.id}`}
          variant="body2"
          color="text.primary"
          underline="hover"
          sx={{display: "inline-flex", alignItems: "center", gap: 0.25, fontWeight: 600}}
        >
          <Box component="span" sx={{minWidth: 0}}>
            {run.plateName}
          </Box>
          <ChevronRightIcon
            aria-hidden
            sx={{fontSize: 16, flexShrink: 0, color: "text.secondary"}}
          />
        </Link>
      ) : (
        bedOccupied && (
          <Typography variant="body2" sx={{fontWeight: 600}}>
            Стол занят · WMS
          </Typography>
        )
      )}
      {!bedOccupied &&
        (fileTask || (activityLabel && <Typography variant="body2">{activityLabel}</Typography>))}
      <Stack direction="row" sx={{alignItems: "baseline", flexWrap: "wrap", columnGap: 1.5}}>
        {taskSubtitle && (
          <Typography variant="caption" color="text.secondary">
            {taskSubtitle}
          </Typography>
        )}
        <Tooltip title={statusTime} describeChild>
          <Chip
            size="small"
            color={
              waitingForStatus || stale
                ? "warning"
                : connection
                  ? connectionColors[connection]
                  : "default"
            }
            label={
              waitingForStatus
                ? "Шлюз занят загрузкой G-code"
                : stale
                  ? `${connectionLabel} · устарело`
                  : connectionLabel
            }
            tabIndex={0}
          />
        </Tooltip>
      </Stack>
      {bedOccupied && fileTask}
    </Stack>
  );
}

export default PrintersPage;
