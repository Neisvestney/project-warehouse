import {useId, useState} from "react";
import {
  Alert,
  Box,
  Button,
  Chip,
  Divider,
  Drawer,
  IconButton,
  MenuItem,
  Paper,
  Stack,
  TextField,
  Typography,
} from "@mui/material";
import CloseIcon from "@mui/icons-material/Close";
import RefreshIcon from "@mui/icons-material/Refresh";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {useForm} from "react-hook-form";
import {useSnackbar} from "notistack";
import {
  printersGetWarehousesOptions,
  warehouseGatewaysDiscoverMutation,
  warehouseGatewaysGetAllOptions,
  warehouseGatewaysRevokeMutation,
} from "@/api/@tanstack/react-query.gen";
import {warehouseGatewaysRegister} from "@/api/sdk.gen";
import type {
  RegisteredWarehouseGateway,
  WarehouseGatewayDto,
  WarehouseGatewayOperation,
} from "@/api/types.gen";
import ConfirmDialog from "@/components/ConfirmDialog";
import CopyableText from "@/components/CopyableText";
import {FormTextField} from "@/components/form/FormTextField";
import {useBackClosable} from "@/hooks/useBackClosable";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";
import {copyToClipboard} from "@/utils/clipboardUtils";
import {extractErrorMessage} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";
import {formatStatusTime} from "./statusTime";
import {useRealtimeStatusRefresh} from "./useRealtimeStatusRefresh";

interface DrawerProps {
  target: {warehouseId: string | null} | null;
  onClose: () => void;
}

const inlineError = {suppressGlobalError: true, suppressGlobalNotFound: true};

const operationLabels: Record<WarehouseGatewayOperation, string> = {
  discoverPrinters: "Ищет принтеры",
  readPrinterStatus: "Проверяет статус принтера",
  uploadFile: "Загружает файл на принтер",
  startPrint: "Запускает печать",
  executeCommand: "Выполняет команду",
};

export default function WarehouseGatewaysDrawer({target, onClose}: DrawerProps) {
  const [shown, release] = useRetainedValue(target);

  return shown ? (
    <GatewayDrawerContent
      open={target !== null}
      initialWarehouseId={shown.warehouseId}
      onClose={onClose}
      onExited={release}
    />
  ) : null;
}

function GatewayDrawerContent({
  open,
  initialWarehouseId,
  onClose,
  onExited,
}: {
  open: boolean;
  initialWarehouseId: string | null;
  onClose: () => void;
  onExited: () => void;
}) {
  const titleId = useId();
  const [selectedId, setSelectedId] = useState(initialWarehouseId);
  const [registering, setRegistering] = useState(false);
  const [registered, setRegistered] = useState<RegisteredWarehouseGateway | null>(null);
  const warehouses = useQuery({
    ...printersGetWarehousesOptions({query: {forEdit: true}}),
    meta: inlineError,
  });
  const options = warehouses.data ?? [];
  const warehouseId =
    options.find(({id}) => id === selectedId)?.id ?? (options.length === 1 ? options[0].id : "");
  const closeBlocked = registering || registered !== null;
  useBackClosable(open, onClose, {blockBack: closeBlocked});

  return (
    <Drawer
      anchor="right"
      open={open}
      onClose={closeBlocked ? undefined : onClose}
      slotProps={{
        transition: {appear: true, onExited},
        paper: {
          "aria-labelledby": titleId,
          sx: {width: {xs: "100%", sm: 520}, pointerEvents: open ? undefined : "none"},
        },
      }}
    >
      <Stack direction="row" sx={{alignItems: "center", justifyContent: "space-between", p: 2}}>
        <Typography id={titleId} variant="h6">
          Шлюзы принтеров
        </Typography>
        <IconButton aria-label="Закрыть" onClick={onClose} disabled={closeBlocked}>
          <CloseIcon />
        </IconButton>
      </Stack>
      <Divider />
      <Stack spacing={2} sx={{p: 2}}>
        <TextField
          select
          fullWidth
          label="Склад"
          value={warehouseId}
          disabled={!options.length || closeBlocked}
          onChange={(event) => setSelectedId(event.target.value)}
        >
          <MenuItem value="" disabled>
            Выберите склад
          </MenuItem>
          {options.map(({id, name}) => (
            <MenuItem key={id} value={id}>
              {name}
            </MenuItem>
          ))}
        </TextField>
        {warehouses.isPending && <Typography color="text.secondary">Загрузка складов…</Typography>}
        {warehouses.isLoadingError && (
          <Alert
            severity="error"
            action={<Button onClick={() => void warehouses.refetch()}>Повторить</Button>}
          >
            Не удалось загрузить склады
          </Alert>
        )}
        {warehouses.isSuccess && !options.length && (
          <Alert severity="info">Нет складов, доступных для управления печатью</Alert>
        )}
        {registered && <GatewayToken registered={registered} onDone={() => setRegistered(null)} />}
        {warehouseId && (
          <GatewayList
            key={warehouseId}
            warehouseId={warehouseId}
            open={open}
            registrationLocked={closeBlocked}
            onRegistering={setRegistering}
            onRegistered={setRegistered}
          />
        )}
      </Stack>
    </Drawer>
  );
}

function GatewayList({
  warehouseId,
  open,
  registrationLocked,
  onRegistering,
  onRegistered,
}: {
  warehouseId: string;
  open: boolean;
  registrationLocked: boolean;
  onRegistering: (pending: boolean) => void;
  onRegistered: (registration: RegisteredWarehouseGateway) => void;
}) {
  const queryClient = useQueryClient();
  const [revoking, setRevoking] = useState<WarehouseGatewayDto | null>(null);
  const path = {warehouseId};
  const list = useQuery({
    ...warehouseGatewaysGetAllOptions({path}),
    enabled: open,
    refetchInterval: 30_000,
    meta: inlineError,
  });
  const refreshList = () =>
    queryClient.invalidateQueries({queryKey: byOperation("warehouseGatewaysGetAll", {path})});
  const gatewayIds = open ? (list.data?.map(({gateway}) => gateway.id) ?? []) : [];
  useRealtimeStatusRefresh(
    "warehouseGateway",
    gatewayIds,
    byOperation("warehouseGatewaysGetAll", {path}),
  );
  const form = useForm({defaultValues: {name: ""}});
  const {setApiError} = useRhfApiErrors(form);
  const register = useMutation({
    mutationFn: async (name: string) => {
      const {data} = await warehouseGatewaysRegister({path, body: {name}, throwOnError: true});
      onRegistered(data);
    },
    meta: inlineError,
    onSuccess: () => {
      form.reset();
      void refreshList();
    },
    onError: setApiError,
    onSettled: () => onRegistering(false),
  });
  const discover = useMutation({...warehouseGatewaysDiscoverMutation(), meta: inlineError});
  const revoke = useMutation({
    ...warehouseGatewaysRevokeMutation(),
    meta: inlineError,
    onSuccess: async (_, variables) => {
      if (discover.variables?.path.id === variables.path.id) discover.reset();
      void queryClient.invalidateQueries({queryKey: byOperation("printersGetAll")});
      void queryClient.invalidateQueries({queryKey: byOperation("printersGetById")});
      await refreshList();
      setRevoking(null);
    },
  });
  const actionsLocked = registrationLocked || discover.isPending || revoke.isPending;

  return (
    <>
      <Stack direction="row" sx={{alignItems: "center", justifyContent: "space-between"}}>
        <Typography variant="subtitle1">Устройства</Typography>
        <IconButton
          aria-label="Обновить статус шлюзов"
          disabled={list.isFetching}
          onClick={() => void list.refetch()}
        >
          <RefreshIcon />
        </IconButton>
      </Stack>
      {list.isError && <Alert severity="error">Не удалось обновить список шлюзов</Alert>}
      {list.isPending && <Typography color="text.secondary">Загрузка шлюзов…</Typography>}
      {list.isSuccess && !list.data.length && (
        <Typography color="text.secondary">На этом складе пока нет шлюзов</Typography>
      )}
      {list.data?.map(({gateway, isOnline, connectedAt, disconnectedAt, operation}) => {
        const searched = discover.variables?.path.id === gateway.id;
        const addresses = searched ? [...new Set(discover.data?.map(({ip}) => ip))] : [];
        const since = isOnline ? connectedAt : disconnectedAt;
        return (
          <Paper key={gateway.id} variant="outlined" sx={{p: 1.5}}>
            <Stack spacing={1}>
              <Stack
                direction="row"
                spacing={1}
                sx={{alignItems: "center", justifyContent: "space-between"}}
              >
                <Typography sx={{overflowWrap: "anywhere", minWidth: 0}}>{gateway.name}</Typography>
                <Chip
                  size="small"
                  color={isOnline ? "success" : "default"}
                  label={isOnline ? "В сети" : "Не в сети"}
                />
              </Stack>
              {(since || operation) && (
                <Stack spacing={0.25}>
                  {since && (
                    <Typography variant="caption" color="text.secondary">
                      {isOnline ? "Подключён" : "Связь прервана"} {formatStatusTime(since)}
                    </Typography>
                  )}
                  {operation && (
                    <Typography variant="body2">{operationLabels[operation]}</Typography>
                  )}
                </Stack>
              )}
              <Stack direction="row" spacing={1} useFlexGap sx={{flexWrap: "wrap"}}>
                <Button
                  size="small"
                  disabled={!isOnline || actionsLocked || list.isRefetchError}
                  loading={searched && discover.isPending}
                  onClick={() => discover.mutate({path: {warehouseId, id: gateway.id}})}
                >
                  Найти принтеры
                </Button>
                <Button
                  size="small"
                  color="error"
                  disabled={actionsLocked}
                  onClick={() => {
                    revoke.reset();
                    setRevoking(gateway);
                  }}
                >
                  Отозвать токен
                </Button>
              </Stack>
              {searched && discover.isError && (
                <Alert severity="error">{extractErrorMessage(discover.error)}</Alert>
              )}
              {searched &&
                discover.isSuccess &&
                (addresses.length ? (
                  <Stack spacing={0.5} role="status">
                    <Typography variant="body2">IP-адреса ответивших устройств</Typography>
                    {addresses.map((ip) => (
                      <CopyableText key={ip} value={ip} />
                    ))}
                  </Stack>
                ) : (
                  <Alert severity="info">Устройства не ответили</Alert>
                ))}
            </Stack>
          </Paper>
        );
      })}
      <Divider />
      <Stack
        component="form"
        spacing={1.5}
        onSubmit={form.handleSubmit(({name}) => {
          if (actionsLocked) return;
          onRegistering(true);
          register.mutate(name.trim());
        })}
      >
        <Typography variant="subtitle1">Регистрация шлюза</Typography>
        {form.formState.errors.root && (
          <Alert severity="error">{form.formState.errors.root.message}</Alert>
        )}
        <FormTextField
          control={form.control}
          name="name"
          label="Название шлюза"
          fullWidth
          disabled={actionsLocked}
          rules={{
            validate: (name) => Boolean(name.trim()) || "Укажите название",
            maxLength: {value: 100, message: "Не больше 100 символов"},
          }}
        />
        <Box>
          <Button
            type="submit"
            variant="contained"
            disabled={actionsLocked}
            loading={register.isPending}
          >
            Зарегистрировать
          </Button>
        </Box>
      </Stack>
      <ConfirmDialog
        open={revoking !== null}
        onClose={() => setRevoking(null)}
        title="Отозвать токен шлюза?"
        confirmText="Отозвать"
        confirmColor="error"
        isPending={revoke.isPending}
        onConfirm={() => {
          if (revoking) revoke.mutate({path: {warehouseId, id: revoking.id}});
        }}
      >
        <Typography>
          Шлюз «{revoking?.name}» отключится. Для повторного подключения зарегистрируйте его заново.
        </Typography>
        {revoke.isError && (
          <Alert severity="error" sx={{mt: 1}}>
            {extractErrorMessage(revoke.error)}
          </Alert>
        )}
      </ConfirmDialog>
    </>
  );
}

function GatewayToken({
  registered,
  onDone,
}: {
  registered: RegisteredWarehouseGateway;
  onDone: () => void;
}) {
  const {enqueueSnackbar} = useSnackbar();

  return (
    <Paper variant="outlined" sx={{p: 2}}>
      <Stack spacing={1.5}>
        <Alert severity="success">Шлюз «{registered.gateway.name}» зарегистрирован</Alert>
        <Typography variant="body2">
          Сохраните токен и введите его в команде setup в USB-консоли ESP32. Токен показывается один
          раз.
        </Typography>
        <TextField
          label="Токен шлюза"
          value={registered.token}
          autoFocus
          slotProps={{input: {readOnly: true}}}
          fullWidth
        />
        <Stack direction="row" spacing={1} useFlexGap sx={{flexWrap: "wrap"}}>
          <Button
            variant="outlined"
            onClick={async () => {
              const copied = await copyToClipboard(registered.token);
              enqueueSnackbar(copied ? "Токен скопирован" : "Не удалось скопировать токен", {
                variant: copied ? "success" : "error",
              });
            }}
          >
            Скопировать токен
          </Button>
          <Button onClick={onDone}>Готово</Button>
        </Stack>
      </Stack>
    </Paper>
  );
}
