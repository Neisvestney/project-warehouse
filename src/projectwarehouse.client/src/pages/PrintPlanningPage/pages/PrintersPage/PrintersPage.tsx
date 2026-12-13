import {useState} from "react";
import {
  Alert,
  Autocomplete,
  Box,
  Button,
  Chip,
  IconButton,
  Stack,
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableRow,
  TextField,
  Typography,
} from "@mui/material";
import AddIcon from "@mui/icons-material/Add";
import DeleteIcon from "@mui/icons-material/Delete";
import EditOutlinedIcon from "@mui/icons-material/EditOutlined";
import LanOutlinedIcon from "@mui/icons-material/LanOutlined";
import RefreshIcon from "@mui/icons-material/Refresh";
import RouterOutlinedIcon from "@mui/icons-material/RouterOutlined";
import SearchIcon from "@mui/icons-material/Search";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {
  printerConnectionsRefreshMutation,
  printersDeleteMutation,
  printersGetAllOptions,
  printersGetWarehousesOptions,
} from "@/api/@tanstack/react-query.gen";
import type {PrinterDto} from "@/api/types.gen";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import ConfirmDialog from "@/components/ConfirmDialog";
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
import WarehouseGatewaysDrawer from "./WarehouseGatewaysDrawer";

const COLUMN_COUNT = 5;

function PrintersPage() {
  const [dialog, setDialog] = useState<PrinterFormTarget | null>(null);
  const [gatewayTarget, setGatewayTarget] = useState<{warehouseId: string | null} | null>(null);
  const [discovery, setDiscovery] = useState<PrinterDiscoveryTarget | null>(null);
  const [deleting, setDeleting] = useState<PrinterDto | null>(null);
  const [warehouseId, setWarehouseId] = useSyncedWithQueryState(
    "warehouseId",
    (value) =>
      value && /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i.test(value) ? value.toLowerCase() : null,
    (value) => value,
  );
  const {fetchParams, page, setPage, pageSize, setPageSize} = usePaginatedParams(
    {},
    [],
    {warehouseId: warehouseId ?? undefined},
    [warehouseId],
  );
  const printers = useQuery(printersGetAllOptions({query: fetchParams}));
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
  const queryClient = useQueryClient();
  const remove = useMutation({
    ...printersDeleteMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: async () => {
      setDeleting(null);
      await Promise.all([
        queryClient.invalidateQueries({queryKey: byOperation("printersGetAll")}),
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
      await Promise.all([
        queryClient.invalidateQueries({queryKey: byOperation("printersGetAll")}),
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
          <IconButton aria-label="Обновить список" onClick={() => void printers.refetch()}>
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
      >
        <Autocomplete
          options={unavailableWarehouse ? [unavailableWarehouse, ...warehouses] : warehouses}
          value={knownWarehouse ?? unavailableWarehouse}
          loading={warehouseQuery.isPending}
          getOptionLabel={(warehouse) => warehouse.name}
          getOptionKey={(warehouse) => warehouse.id}
          onChange={(_, warehouse) => setWarehouseId(warehouse?.id ?? null)}
          renderInput={(params) => (
            <TextField {...params} size="small" label="Склад" placeholder="Все склады" />
          )}
          noOptionsText="Нет доступных складов"
          loadingText="Загрузка складов…"
        />
      </PageGenericHeader>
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
      {printers.isError ? (
        <Alert severity="error">Не удалось загрузить список принтеров</Alert>
      ) : (
        <DataTableContainer
          isFetching={printers.isFetching}
          count={printers.data?.total ?? 0}
          page={page}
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
                <TableCell>Статус</TableCell>
                <TableCell padding="none" />
              </TableRow>
            </TableHead>
            <TableBody>
              {printers.isPending ? (
                <TableRowLoader colSpan={COLUMN_COUNT} />
              ) : printers.data?.items.length ? (
                printers.data.items.map((printer) => (
                  <PrinterRow
                    key={printer.id}
                    printer={printer}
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
  onEdit,
  onDelete,
  onConnect,
}: {
  printer: PrinterDto;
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
    <TableRow hover>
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
        <Chip
          size="small"
          variant="outlined"
          color={printer.isActive ? "success" : "default"}
          label={printer.isActive ? "Активен" : "Отключён"}
        />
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

export default PrintersPage;
