import {useState} from "react";
import {
  Alert,
  Button,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  MenuItem,
  Paper,
  Stack,
  TextField,
  Typography,
} from "@mui/material";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {useForm, useWatch} from "react-hook-form";
import {
  printerConnectionsConnectMutation,
  printerConnectionsDisconnectMutation,
  printerConnectionsDiscoverMutation,
  printersGetWarehousesOptions,
  warehouseGatewaysGetAllOptions,
} from "@/api/@tanstack/react-query.gen";
import type {ConnectPrinterRequest, PrinterDto, WarehouseGatewayStatus} from "@/api/types.gen";
import {FormTextField} from "@/components/form/FormTextField";
import {useBackClosable} from "@/hooks/useBackClosable";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";
import {extractErrorMessage} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";

export type PrinterDiscoveryTarget = {warehouseId: string | null; printer?: PrinterDto};

type Props = {target: PrinterDiscoveryTarget | null; onClose: () => void};

export default function PrinterDiscoveryDialog({target, onClose}: Props) {
  const [shown, release] = useRetainedValue(target);
  const queryClient = useQueryClient();
  const saved = () => {
    void queryClient.invalidateQueries({queryKey: byOperation("printersGetAll")});
    void queryClient.invalidateQueries({queryKey: byOperation("printersGetById")});
    void queryClient.invalidateQueries({queryKey: byOperation("printersGetStatuses")});
    void queryClient.invalidateQueries({queryKey: byOperation("printSchedulesGet")});
    void queryClient.invalidateQueries({queryKey: byOperation("printRunsGetAll")});
    onClose();
  };
  const connect = useMutation({
    ...printerConnectionsConnectMutation(),
    gcTime: 0,
    meta: {suppressGlobalError: true},
    onSuccess: saved,
  });
  const disconnect = useMutation({
    ...printerConnectionsDisconnectMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: saved,
  });
  const pending = connect.isPending || disconnect.isPending;
  useBackClosable(Boolean(target), onClose, {blockBack: pending});

  return (
    <Dialog
      open={Boolean(target)}
      onClose={pending ? undefined : onClose}
      maxWidth="sm"
      fullWidth
      slotProps={{
        transition: {
          onExited: () => {
            connect.reset();
            disconnect.reset();
            release();
          },
        },
        paper: {sx: {pointerEvents: target ? undefined : "none"}},
      }}
    >
      {shown && (
        <DiscoveryContent
          key={shown.printer?.id ?? shown.warehouseId ?? "all"}
          target={shown}
          pending={pending}
          onClose={onClose}
          onConnect={(warehouseId, body, onError) =>
            connect.mutate({path: {warehouseId}, body}, {onError})
          }
          onDisconnect={(warehouseId, printerId, onError) =>
            disconnect.mutate({path: {warehouseId, printerId}}, {onError})
          }
        />
      )}
    </Dialog>
  );
}

type ContentProps = {
  target: PrinterDiscoveryTarget;
  pending: boolean;
  onClose: () => void;
  onConnect: (
    warehouseId: string,
    body: ConnectPrinterRequest,
    onError: (error: unknown) => void,
  ) => void;
  onDisconnect: (warehouseId: string, printerId: string, onError: (error: unknown) => void) => void;
};

function DiscoveryContent({target, pending, onClose, onConnect, onDisconnect}: ContentProps) {
  const [selectedId, setSelectedId] = useState(target.warehouseId ?? "");
  const warehouses = useQuery({
    ...printersGetWarehousesOptions({query: {forEdit: true}}),
    meta: {suppressGlobalError: true},
  });
  const options = warehouses.data ?? [];
  const warehouseId =
    options.find((warehouse) => warehouse.id === selectedId)?.id ??
    (!target.printer && options.length === 1 ? options[0].id : "");
  const gateways = useQuery({
    ...warehouseGatewaysGetAllOptions({path: {warehouseId}}),
    enabled: Boolean(warehouseId),
    meta: {suppressGlobalError: true},
  });
  const {printer} = target;

  return (
    <>
      <DialogTitle>{printer ? `Подключение ${printer.name}` : "Найти принтеры"}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{pt: 1}}>
          {warehouses.isError && (
            <Alert severity="error">Не удалось загрузить список складов</Alert>
          )}
          {!printer && (
            <TextField
              select
              label="Склад"
              value={warehouseId}
              onChange={(event) => setSelectedId(event.target.value)}
              disabled={pending || warehouses.isPending || !options.length}
            >
              {options.map((warehouse) => (
                <MenuItem key={warehouse.id} value={warehouse.id}>
                  {warehouse.name}
                </MenuItem>
              ))}
            </TextField>
          )}
          {warehouseId && gateways.isError && (
            <Alert severity="error">Не удалось загрузить список шлюзов</Alert>
          )}
          {warehouseId && gateways.data && (
            <DiscoveryForm
              key={warehouseId}
              warehouseId={warehouseId}
              printer={printer}
              gateways={gateways.data}
              pending={pending}
              onConnect={onConnect}
              onDisconnect={onDisconnect}
            />
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={pending}>
          Закрыть
        </Button>
      </DialogActions>
    </>
  );
}

function DiscoveryForm({
  warehouseId,
  printer,
  gateways,
  pending,
  onConnect,
  onDisconnect,
}: Pick<ContentProps, "pending" | "onConnect" | "onDisconnect"> & {
  warehouseId: string;
  printer?: PrinterDto;
  gateways: WarehouseGatewayStatus[];
}) {
  const form = useForm<ConnectPrinterRequest>({
    defaultValues: {
      gatewayId:
        printer?.gatewayId ??
        gateways.find((item) => item.isOnline)?.gateway.id ??
        gateways[0]?.gateway.id ??
        "",
      printerId: printer?.id ?? null,
      ip: printer?.ip ?? "",
      serialNumber: printer?.serialNumber ?? "",
      checkCode: "",
    },
  });
  const gatewayId = useWatch({control: form.control, name: "gatewayId"});
  const {setApiError} = useRhfApiErrors(form);
  const discover = useMutation({
    ...printerConnectionsDiscoverMutation(),
    meta: {suppressGlobalError: true},
  });
  const searching = discover.isPending;

  return (
    <form onSubmit={form.handleSubmit((value) => onConnect(warehouseId, value, setApiError))}>
      <Stack spacing={2}>
        {form.formState.errors.root && (
          <Alert severity="error">{form.formState.errors.root.message}</Alert>
        )}
        {!gateways.length && <Alert severity="info">Сначала подключите шлюз на этом складе</Alert>}
        <Stack direction={{xs: "column", sm: "row"}} spacing={1}>
          <FormTextField
            control={form.control}
            name="gatewayId"
            label="Шлюз"
            select
            fullWidth
            disabled={pending || searching || !gateways.length}
            rules={{required: "Выберите шлюз"}}
          >
            {gateways.map(({gateway, isOnline}) => (
              <MenuItem key={gateway.id} value={gateway.id}>
                {gateway.name}
                {isOnline ? "" : " · не в сети"}
              </MenuItem>
            ))}
          </FormTextField>
          <Button
            variant="outlined"
            disabled={!gatewayId || pending}
            loading={searching}
            sx={{flexShrink: 0}}
            onClick={() => discover.mutate({path: {warehouseId}, body: {gatewayId}})}
          >
            Искать в сети
          </Button>
        </Stack>
        {discover.variables?.body.gatewayId === gatewayId && discover.error && (
          <Alert severity="error">{extractErrorMessage(discover.error)}</Alert>
        )}
        {discover.variables?.body.gatewayId === gatewayId && discover.data?.length === 0 && (
          <Alert severity="info">
            Принтеры не найдены. Повторите поиск или введите IP и серийный номер.
          </Alert>
        )}
        {discover.variables?.body.gatewayId === gatewayId &&
          discover.data?.map((device) => (
            <Paper key={device.serialNumber} variant="outlined" sx={{p: 1.5}}>
              <Stack
                direction={{xs: "column", sm: "row"}}
                sx={{gap: 1, alignItems: {sm: "center"}}}
              >
                <Stack sx={{flex: 1, minWidth: 0}}>
                  <Typography variant="body2" sx={{overflowWrap: "anywhere"}}>
                    {device.serialNumber}
                  </Typography>
                  <Typography variant="caption" color="text.secondary">
                    {device.ip}
                    {device.printerId ? ` · Зарегистрирован: ${device.registeredName}` : ""}
                  </Typography>
                </Stack>
                <Button
                  size="small"
                  disabled={
                    pending ||
                    Boolean(
                      printer?.serialNumber &&
                      printer.serialNumber.toUpperCase() !== device.serialNumber.toUpperCase(),
                    )
                  }
                  onClick={() => {
                    form.clearErrors();
                    form.setValue("printerId", printer?.id ?? device.printerId ?? null);
                    form.setValue("ip", device.ip);
                    form.setValue("serialNumber", device.serialNumber);
                    form.setValue("checkCode", "");
                    form.setFocus("checkCode");
                  }}
                >
                  Выбрать
                </Button>
              </Stack>
            </Paper>
          ))}
        <FormTextField
          control={form.control}
          name="ip"
          label="IP принтера"
          disabled={pending}
          rules={{required: "Введите IP", maxLength: 15}}
        />
        <FormTextField
          control={form.control}
          name="serialNumber"
          label="Серийный номер"
          disabled={pending}
          slotProps={{htmlInput: {readOnly: Boolean(printer?.serialNumber)}}}
          rules={{required: "Введите серийный номер", maxLength: 128}}
        />
        <FormTextField
          control={form.control}
          name="checkCode"
          label="Секретный код принтера"
          type="password"
          autoComplete="new-password"
          disabled={pending}
          rules={{required: "Введите секретный код", maxLength: 128}}
        />
        <Stack direction="row" sx={{gap: 1, justifyContent: "flex-end", flexWrap: "wrap"}}>
          {printer?.serialNumber && (
            <Button
              color="error"
              disabled={pending}
              onClick={() => onDisconnect(warehouseId, printer.id, setApiError)}
            >
              Удалить подключение
            </Button>
          )}
          <Button
            variant="contained"
            type="submit"
            loading={pending}
            disabled={!gatewayId || searching}
          >
            Подключить
          </Button>
        </Stack>
      </Stack>
    </form>
  );
}
