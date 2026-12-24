import {useState} from "react";
import {Alert, Box, Button, Stack} from "@mui/material";
import EditIcon from "@mui/icons-material/Edit";
import SaveIcon from "@mui/icons-material/Save";
import {useForm} from "react-hook-form";
import {useMutation, useQueryClient} from "@tanstack/react-query";
import {
  ordersGetByIdQueryKey,
  ordersUpdateMutation,
  ordersUpdateTagsMutation,
} from "@/api/@tanstack/react-query.gen";
import DocumentTagsRow from "@/components/tags/DocumentTagsRow";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";
import {FormTextField} from "@/components/form/FormTextField";
import type {OrderDetailsDto} from "@/api/types.gen";
import MarketplaceOrderStatusChip from "@/components/orders/marketplace/MarketplaceOrderStatusChip";
import MarketplaceOrderReturnChip from "@/components/orders/marketplace/MarketplaceOrderReturnChip";
import MarketplaceOrderReconstructedChip from "@/components/orders/marketplace/MarketplaceOrderReconstructedChip";
import {MARKETPLACE_CANCELLATION_TYPE_LABELS} from "@/components/orders/marketplace/marketplaceOrderUtils";
import LossReasonText from "@/components/orders/marketplace/LossReasonText";
import {format} from "date-fns";
import {ru} from "date-fns/locale";
import MarketplaceAccountChip from "@/components/marketplace/MarketplaceAccountChip";
import InfoRow from "@/components/InfoRow";
import CopyableText from "@/components/CopyableText";
import WarehouseChip from "@/components/shared/WarehouseChip";
import DocumentStageRow from "@/components/shared/DocumentStageRow";
import {updateDocumentDetail} from "@/features/warehouse/documentStageActors";
import {formatPostingNumber, formatLabelBarcode} from "@/utils/postingNumberUtils";
import {MARKETPLACE_TYPE_COLORS} from "@/components/marketplace/marketplaceUtils";
import OrderMarketplaceReturnsDetails from "./OrderMarketplaceReturnsDetails";

function formatDate(iso: string | null | undefined): string {
  if (!iso) return "—";
  try {
    return format(new Date(iso), "d MMM yyyy, HH:mm", {locale: ru});
  } catch {
    return iso;
  }
}

function toDateTimeLocal(iso: string | null | undefined): string {
  if (!iso) return "";
  try {
    return format(new Date(iso), "yyyy-MM-dd'T'HH:mm");
  } catch {
    return "";
  }
}

interface EditInfoFormValues {
  plannedShipmentAt: string;
  notes: string;
}

function EditInfoForm({order, onDone}: {order: OrderDetailsDto; onDone: () => void}) {
  const queryClient = useQueryClient();
  const form = useForm<EditInfoFormValues>({
    defaultValues: {
      plannedShipmentAt: toDateTimeLocal(order.plannedShipmentAt),
      notes: order.notes ?? "",
    },
  });
  const {setApiError} = useRhfApiErrors(form);

  const mutation = useMutation({
    ...ordersUpdateMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: async () => {
      await queryClient.invalidateQueries({
        queryKey: ordersGetByIdQueryKey({path: {id: order.id}}),
      });
      onDone();
    },
    onError: setApiError,
  });

  const onSubmit = form.handleSubmit((values) => {
    mutation.mutate({
      path: {id: order.id},
      body: {
        plannedShipmentAt: values.plannedShipmentAt || null,
        notes: values.notes.trim() || null,
      },
    });
  });

  return (
    <Box component="form" onSubmit={onSubmit}>
      <Stack spacing={2}>
        <FormTextField
          control={form.control}
          name="plannedShipmentAt"
          label="Плановая отгрузка"
          type="datetime-local"
          disabled={mutation.isPending}
          fullWidth
          slotProps={{inputLabel: {shrink: true}}}
        />
        <FormTextField
          control={form.control}
          name="notes"
          label="Заметки"
          multiline
          rows={2}
          disabled={mutation.isPending}
          fullWidth
        />
        {form.formState.errors.root && (
          <Alert severity="error">{form.formState.errors.root.message}</Alert>
        )}
        <Stack direction="row" spacing={1} sx={{justifyContent: "flex-end"}}>
          <Button onClick={onDone} disabled={mutation.isPending}>
            Отмена
          </Button>
          <Button
            type="submit"
            variant="contained"
            disabled={mutation.isPending}
            startIcon={<SaveIcon />}
            loading={mutation.isPending}
          >
            Сохранить
          </Button>
        </Stack>
      </Stack>
    </Box>
  );
}

interface OrderMetaSectionProps {
  order: OrderDetailsDto;
  canEdit: boolean;
  /** Lifted so the page can tell a stale-data warning apart from a silent refresh. */
  onEditingChange?: (isEditing: boolean) => void;
}

function OrderMetaSection({order, canEdit, onEditingChange}: OrderMetaSectionProps) {
  const queryClient = useQueryClient();
  const [isEditing, setIsEditing] = useState(false);

  const tagsMutation = useMutation({
    ...ordersUpdateTagsMutation(),
    onSuccess: (updated) =>
      updateDocumentDetail(queryClient, ordersGetByIdQueryKey({path: {id: order.id}}), updated),
  });

  function setEditing(value: boolean) {
    setIsEditing(value);
    onEditingChange?.(value);
  }

  if (isEditing) {
    return <EditInfoForm order={order} onDone={() => setEditing(false)} />;
  }

  return (
    <Stack spacing={1.5}>
      <InfoRow
        label="Склад"
        value={<WarehouseChip warehouseId={order.warehouseId} name={order.warehouseName} />}
      />

      <DocumentStageRow
        document={order}
        stage="createdAt"
        label="Создан"
        actor={
          order.createdByName
            ? {userId: order.createdById, userName: order.createdByName}
            : undefined
        }
        formatDate={formatDate}
      />

      <InfoRow label="Плановая отгрузка" value={formatDate(order.plannedShipmentAt)} />
      <DocumentStageRow
        document={order}
        stage="confirmedAt"
        label="Подтверждён"
        formatDate={formatDate}
        hideWhenEmpty
      />
      <DocumentStageRow
        document={order}
        stage="assemblyStartedAt"
        label="Сборка начата"
        formatDate={formatDate}
        hideWhenEmpty
      />
      <DocumentStageRow
        document={order}
        stage="assembledAt"
        label="Собран"
        formatDate={formatDate}
        hideWhenEmpty
      />
      <DocumentStageRow
        document={order}
        stage="shippedAt"
        label="Отгружен"
        formatDate={formatDate}
        hideWhenEmpty
      />
      <DocumentStageRow
        document={order}
        stage="canceledAt"
        label="Отменён"
        formatDate={formatDate}
        hideWhenEmpty
      />

      <InfoRow label="Заметки" value={order.notes || "—"} />

      <DocumentTagsRow
        kind="order"
        value={order.tags}
        canEdit={canEdit}
        save={(tags) => tagsMutation.mutateAsync({path: {id: order.id}, body: {tags}})}
      />

      {order.marketplaceOrder && (
        <>
          <InfoRow
            label="Отправление"
            value={
              <CopyableText
                value={order.marketplaceOrder.postingNumber}
                successMessage="Номер отправления скопирован"
                textStyle={{fontFamily: "monospace"}}
              >
                {formatPostingNumber(
                  order.marketplaceOrder.postingNumber,
                  MARKETPLACE_TYPE_COLORS[order.marketplaceOrder.marketplaceType],
                )}
              </CopyableText>
            }
          />
          {order.marketplaceOrder.labelBarcode && (
            <InfoRow
              label="Номер с этикетки"
              value={
                <CopyableText
                  value={order.marketplaceOrder.labelBarcode}
                  successMessage="Номер с этикетки скопирован"
                  textStyle={{fontFamily: "monospace"}}
                >
                  {formatLabelBarcode(
                    order.marketplaceOrder.labelBarcode,
                    MARKETPLACE_TYPE_COLORS[order.marketplaceOrder.marketplaceType],
                  )}
                </CopyableText>
              }
            />
          )}

          <InfoRow
            label="Магазин"
            value={
              <MarketplaceAccountChip
                accountId={order.marketplaceOrder.marketplaceAccountId}
                name={order.marketplaceOrder.marketplaceAccountName}
                type={order.marketplaceOrder.marketplaceType}
              />
            }
          />

          <InfoRow
            label="Статус на площадке"
            value={
              <Stack direction="row" spacing={1} sx={{alignItems: "center", flexWrap: "wrap"}}>
                <MarketplaceOrderStatusChip value={order.marketplaceOrder} ignoreReturn />
                <MarketplaceOrderReturnChip value={order.marketplaceOrder.returnState} />
                <MarketplaceOrderReconstructedChip value={order.marketplaceOrder.isReconstructed} />
              </Stack>
            }
          />
          {order.marketplaceOrder.shipmentDateWithoutDelay && (
            <InfoRow
              label="Рекомендуемая отгрузка"
              value={formatDate(order.marketplaceOrder.shipmentDateWithoutDelay)}
            />
          )}
          {order.marketplaceOrder.deliveringAt && (
            <InfoRow
              label="Передан в доставку"
              value={formatDate(order.marketplaceOrder.deliveringAt)}
            />
          )}
          {order.marketplaceOrder.deliveryDateBegin && (
            <InfoRow
              label="Доставка покупателю"
              value={`${formatDate(order.marketplaceOrder.deliveryDateBegin)} — ${formatDate(order.marketplaceOrder.deliveryDateEnd)}`}
            />
          )}
          {order.marketplaceOrder.deliveredAt && (
            <InfoRow label="Доставлен" value={formatDate(order.marketplaceOrder.deliveredAt)} />
          )}
          {order.marketplaceOrder.cancelledAt && (
            <InfoRow label="Отменён" value={formatDate(order.marketplaceOrder.cancelledAt)} />
          )}
          {order.marketplaceOrder.status === "cancelled" && (
            <>
              <InfoRow
                label="Инициатор отмены"
                value={
                  order.marketplaceOrder.cancellationType
                    ? MARKETPLACE_CANCELLATION_TYPE_LABELS[order.marketplaceOrder.cancellationType]
                    : null
                }
              />
              <InfoRow
                label="Причина отмены"
                value={
                  <LossReasonText
                    category={order.marketplaceOrder.cancelReasonCategory}
                    wording={order.marketplaceOrder.cancelReason}
                  />
                }
              />
            </>
          )}
          <OrderMarketplaceReturnsDetails order={order} />

          {order.marketplaceOrder.trackingNumber && (
            <InfoRow
              label="Трек-номер"
              value={
                <Box component="span" sx={{fontFamily: "monospace"}}>
                  {order.marketplaceOrder.trackingNumber}
                </Box>
              }
            />
          )}

          <InfoRow label="Способ доставки" value={order.marketplaceOrder.deliveryMethodName} />

          <InfoRow
            label="Статус сверен"
            value={formatDate(order.marketplaceOrder.statusSyncedAt)}
          />

          {order.marketplaceOrder.status === "cancelled" &&
            !order.marketplaceOrder.deliveringAt && (
              <Alert severity="warning">
                Заказ отменён на маркетплейсе до передачи в доставку. Сборка в WMS не откатывается
                автоматически — решение принимает человек.
              </Alert>
            )}
        </>
      )}

      {canEdit && (
        <Box sx={{pt: 0.5}}>
          <Button size="small" startIcon={<EditIcon />} onClick={() => setEditing(true)}>
            Редактировать
          </Button>
        </Box>
      )}
    </Stack>
  );
}

export default OrderMetaSection;
