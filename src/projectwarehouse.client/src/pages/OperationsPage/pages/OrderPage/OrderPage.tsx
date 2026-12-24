import {useCallback, useState} from "react";
import {useNavigate, useParams} from "react-router";
import {Box, Button, Chip, Paper, Stack, Tooltip, Typography} from "@mui/material";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {
  ordersDeleteMutation,
  ordersGetAllQueryKey,
  ordersGetByIdOptions,
  ordersGetByIdQueryKey,
  ordersRebindMutation,
  ordersSelfAssignMutation,
  ordersTransitionStatusMutation,
  ordersUpdateAttachmentsMutation,
} from "@/api/@tanstack/react-query.gen";
import type {OrderStatus} from "@/api/types.gen";
import {updateDocumentDetail} from "@/features/warehouse/documentStageActors";
import {isNotFoundError} from "@/utils/errorUtils";
import {
  useHasPermission,
  useHasWarehousePermission,
  useIsAssignedToWarehouse,
} from "@/hooks/usePermission";
import {useEditLock} from "@/hooks/useEditLock";
import LoadingOverlay from "@/components/LoadingOverlay";
import PageLoader from "@/components/PageLoader";
import EditLockBanner from "@/components/EditLockBanner";
import StaleDataBanner from "@/components/StaleDataBanner";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import PageTitle from "@/components/PageTitle.tsx";
import PageGenericHeader from "@/components/PageGenericHeader";
import NotFound from "@/components/NotFound";
import QueryError from "@/components/QueryError";
import ConfirmDialog from "@/components/ConfirmDialog";
import {CatalogItemDrawerHost} from "@/components/catalog/CatalogItemDrawerHost";
import OrderStatusChip from "@/components/orders/OrderStatusChip";
import OrderTypeChip from "@/components/orders/OrderTypeChip";
import DownloadOrderLabelButton from "@/components/orders/marketplace/DownloadOrderLabelButton";
import {isRebindable} from "@/components/orders/marketplace/useRebindOrdersAction";
import {ORDER_TYPE_LABELS, formatBoxLabel, formatOrderNumber} from "@/components/orders/orderUtils";
import {isOrderFullyFulfilled} from "@/components/orders/orderAssemblyUtils";
import AttachmentsSection from "@/components/files/controls/AttachmentsSection";
import OrderMetaSection from "./OrderMetaSection";
import OrderBoxesSection from "./OrderBoxesSection";
import OrderAssemblyTasksSection from "./OrderAssemblyTasksSection";
import PersonAddIcon from "@mui/icons-material/PersonAdd";
import CheckIcon from "@mui/icons-material/Check";
import PlayArrowIcon from "@mui/icons-material/PlayArrow";
import UndoIcon from "@mui/icons-material/Undo";
import LocalShippingIcon from "@mui/icons-material/LocalShipping";
import BlockIcon from "@mui/icons-material/Block";
import DeleteIcon from "@mui/icons-material/Delete";
import LinkIcon from "@mui/icons-material/Link";
import OrderMarketplaceItemsSection from "@/pages/OperationsPage/pages/OrderPage/OrderMarketplaceItemsSection.tsx";
import PaymentsIcon from "@mui/icons-material/Payments";
import {useAuth} from "@/hooks/useAuth";
import {useDrawerSearchParamsState} from "@/hooks/useDrawerSearchParamsState";
import OrderFinanceDialog from "./OrderFinanceDialog";

function OrderPage() {
  const {features} = useAuth();
  const {id} = useParams<{id: string}>();
  const navigate = useNavigate();
  const queryClient = useQueryClient();

  const canSelfAssign = useHasPermission("orders.self_assign");
  const canViewFinance = useHasPermission("analytics.view");
  const [financeId, openFinance, closeFinance] = useDrawerSearchParamsState("finance");
  const hasAssemblePermission = useHasPermission([
    "orders.assemble_assigned",
    "orders.edit",
    "orders.edit_assigned",
  ]);

  const [isEditingMeta, setIsEditingMeta] = useState(false);
  const [cancelConfirm, setCancelConfirm] = useState(false);
  const [deleteConfirm, setDeleteConfirm] = useState(false);
  const [rebindConfirm, setRebindConfirm] = useState(false);
  const [emptyBoxesConfirm, setEmptyBoxesConfirm] = useState<OrderStatus | null>(null);

  const query = useQuery({
    ...ordersGetByIdOptions({path: {id: id!}}),
    meta: {suppressGlobalError: true, suppressGlobalNotFound: true},
  });

  // Mirrors the server's edit access: unscoped orders.edit, or orders.edit_assigned on this order's warehouse.
  const canEdit = useHasWarehousePermission(
    "orders.edit",
    "orders.edit_assigned",
    query.data?.warehouseId,
  );
  const isAssignedToWarehouse = useIsAssignedToWarehouse(query.data?.warehouseId);
  // Assembly is warehouse-bound for everyone, unscoped orders.edit included — picking stock requires the
  // assignment. Matches LoadOrderWithAssembleAccessAsync.
  const canAssemble = hasAssemblePermission && isAssignedToWarehouse;
  // Внешний заказ — только запись о продаже на площадке: собирать и двигать по статусам нечего,
  // заметки и вложения остаются. Те же запреты держит сервер (orderIsExternal).
  // Черновик FBS ведёт синхронизация: в работу его переводит импорт, состав пересобирается из отправления
  // (orderIsMarketplaceDraft).
  const isMarketplaceDraft = query.data?.type === "fbs" && query.data.status === "draft";
  const canWork = canEdit && !query.data?.isExternal && !isMarketplaceDraft;

  const refreshOrder = useCallback(() => {
    void queryClient.invalidateQueries({queryKey: ordersGetByIdQueryKey({path: {id: id!}})});
  }, [queryClient, id]);

  const lock = useEditLock("order", id, {
    isDirty: isEditingMeta,
    dataUpdatedAt: query.dataUpdatedAt,
    isFetching: query.isFetching,
    isLoading: query.isLoading,
    onRefresh: refreshOrder,
    enabled: canEdit,
  });

  const transitionMutation = useMutation({
    ...ordersTransitionStatusMutation(),
    onSuccess: () => {
      queryClient.invalidateQueries({queryKey: ordersGetByIdQueryKey({path: {id: id!}})});
    },
    onSettled: () => {
      setCancelConfirm(false);
      setEmptyBoxesConfirm(null);
    },
  });

  const selfAssignMutation = useMutation({
    ...ordersSelfAssignMutation(),
    onSuccess: () => {
      queryClient.invalidateQueries({queryKey: ordersGetByIdQueryKey({path: {id: id!}})});
    },
  });

  const deleteMutation = useMutation({
    ...ordersDeleteMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      queryClient.invalidateQueries({queryKey: ordersGetAllQueryKey()});
    },
    onSettled: () => {
      setDeleteConfirm(false);
    },
  });

  const rebindMutation = useMutation({
    ...ordersRebindMutation(),
    onSuccess: (data) => {
      updateDocumentDetail(queryClient, ordersGetByIdQueryKey({path: {id: id!}}), data);
      void queryClient.invalidateQueries({queryKey: ordersGetAllQueryKey()});
    },
    onSettled: () => setRebindConfirm(false),
  });

  const attachmentsMutation = useMutation({
    ...ordersUpdateAttachmentsMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      queryClient.invalidateQueries({queryKey: ordersGetByIdQueryKey({path: {id: id!}})});
    },
  });

  if (query.isLoading) return <PageLoader inline />;

  if (isNotFoundError(query.error)) return <NotFound />;
  if (query.isError) return <QueryError error={query.error} />;
  if (!query.data) return null;

  const order = query.data;
  const typeLabel = ORDER_TYPE_LABELS[order.type];
  const hasDoneTasks = order.assemblyTasks.some((t) => t.status === "done");
  const allTasksDone =
    order.assemblyTasks.length > 0 && order.assemblyTasks.every((t) => t.status === "done");
  const canAssembleManually = allTasksDone && isOrderFullyFulfilled(order);

  const emptyBoxes = order.boxes.filter((b) => b.components.length === 0);
  const hasBoxIssues = order.boxes.length === 0 || emptyBoxes.length > 0;

  function doTransition(targetStatus: OrderStatus) {
    transitionMutation.mutate({path: {id: order.id}, body: {targetStatus}});
  }

  // «Подтвердить» и «На сборку» дополнительно переспрашивают, если состав заказа неполный
  function transition(targetStatus: OrderStatus, warnOnEmptyBoxes = false) {
    if (targetStatus === "canceled") {
      setCancelConfirm(true);
      return;
    }
    if (warnOnEmptyBoxes && hasBoxIssues) {
      setEmptyBoxesConfirm(targetStatus);
      return;
    }
    doTransition(targetStatus);
  }

  function handleDelete() {
    deleteMutation.mutate(
      {path: {id: order.id}},
      {onSuccess: () => navigate(`/operations/orders/${order.type}`)},
    );
  }

  const actionPending =
    transitionMutation.isPending ||
    selfAssignMutation.isPending ||
    deleteMutation.isPending ||
    rebindMutation.isPending;
  // lines whose card now points at another catalog item than the one imported
  const staleItemCount = order.marketplaceItems.filter(
    (i) =>
      i.marketplaceCard?.catalogItemId != null &&
      i.marketplaceCard.catalogItemId !== i.catalogItemId,
  ).length;
  const marketplaceOrder = order.type === "fbs" ? order.marketplaceOrder : null;
  const hasActions =
    (canSelfAssign && order.status === "confirmed") || canWork || marketplaceOrder != null;

  return (
    <Box sx={{position: "relative"}}>
      <LoadingOverlay open={lock.showLoadingOverlay && !isEditingMeta} alignTop />
      <CatalogItemDrawerHost>
        <Stack spacing={2}>
          <EditLockBanner heldBy={lock.heldBy} />
          <StaleDataBanner
            isStale={!lock.heldBy && lock.isStale}
            staleBy={lock.staleBy}
            onRefresh={lock.refresh}
            onDismiss={lock.dismissStale}
          />

          <PageTitle title={formatOrderNumber(order.number)} />
          <AppBreadcrumbs
            path={[
              {name: "Операции", link: "/operations"},
              {name: "Заказы"},
              {name: typeLabel, link: `/operations/orders/${order.type}`},
              {name: formatOrderNumber(order.number)},
            ]}
            viewersOf={{entityType: "order", entityId: id}}
          />

          <PageGenericHeader
            title={
              <Stack direction="row" spacing={1.5} sx={{alignItems: "center", flexWrap: "wrap"}}>
                <Typography variant="h5" component="span">
                  {formatOrderNumber(order.number)}
                </Typography>
                <OrderTypeChip type={order.type} />
                <OrderStatusChip status={order.status} />
                {order.isExternal && <Chip size="small" variant="outlined" label="Внешний" />}
                {features?.analytics && order.excludedFromAnalytics && (
                  <Tooltip title="Заказ не учитывается в аналитике">
                    <Chip size="small" variant="outlined" label="Без аналитики" />
                  </Tooltip>
                )}
              </Stack>
            }
            actions={
              hasActions ? (
                <>
                  {marketplaceOrder != null && (
                    <DownloadOrderLabelButton
                      orderId={order.id}
                      marketplaceOrder={marketplaceOrder}
                    />
                  )}

                  {canSelfAssign && order.status === "confirmed" && (
                    <Button
                      variant="outlined"
                      disabled={actionPending}
                      onClick={() => selfAssignMutation.mutate({path: {id: order.id}})}
                      startIcon={<PersonAddIcon />}
                      loading={selfAssignMutation.isPending}
                    >
                      Взять на себя
                    </Button>
                  )}

                  {canWork && order.status === "draft" && (
                    <>
                      <Button
                        variant="contained"
                        disabled={actionPending}
                        onClick={() => transition("confirmed", true)}
                        startIcon={<CheckIcon />}
                        loading={transitionMutation.isPending}
                      >
                        Подтвердить
                      </Button>
                      <Button
                        color="error"
                        variant="outlined"
                        disabled={actionPending}
                        onClick={() => transition("canceled")}
                        startIcon={<BlockIcon />}
                      >
                        Отменить
                      </Button>
                      <Button
                        color="error"
                        variant="outlined"
                        disabled={actionPending}
                        onClick={() => setDeleteConfirm(true)}
                        startIcon={<DeleteIcon />}
                      >
                        Удалить
                      </Button>
                    </>
                  )}

                  {canWork && order.status === "confirmed" && (
                    <>
                      <Button
                        variant="contained"
                        disabled={actionPending}
                        onClick={() => transition("assembly", true)}
                        startIcon={<PlayArrowIcon />}
                        loading={transitionMutation.isPending}
                      >
                        На сборку
                      </Button>
                      {isRebindable(order) && (
                        <Tooltip
                          title={
                            staleItemCount > 0
                              ? `Позиций с перепривязанной карточкой: ${staleItemCount}`
                              : "Состав совпадает с привязкой карточек"
                          }
                        >
                          <span>
                            <Button
                              variant="outlined"
                              color={staleItemCount > 0 ? "warning" : "primary"}
                              disabled={actionPending}
                              onClick={() => setRebindConfirm(true)}
                              startIcon={<LinkIcon />}
                              loading={rebindMutation.isPending}
                            >
                              Обновить привязку
                            </Button>
                          </span>
                        </Tooltip>
                      )}
                      {order.type !== "fbs" && (
                        <Button
                          variant="outlined"
                          disabled={actionPending}
                          onClick={() => transition("draft")}
                          startIcon={<UndoIcon />}
                        >
                          Вернуть в черновик
                        </Button>
                      )}
                      <Button
                        color="error"
                        variant="outlined"
                        disabled={actionPending}
                        onClick={() => transition("canceled")}
                        startIcon={<BlockIcon />}
                      >
                        Отменить
                      </Button>
                    </>
                  )}

                  {canWork && order.status === "assembly" && (
                    <>
                      {!hasDoneTasks && (
                        <Button
                          variant="outlined"
                          disabled={actionPending}
                          onClick={() => transition("confirmed")}
                          startIcon={<UndoIcon />}
                          loading={transitionMutation.isPending}
                        >
                          Вернуть в Подтверждён
                        </Button>
                      )}
                      {allTasksDone && (
                        <Tooltip
                          title={
                            canAssembleManually
                              ? ""
                              : "Не все компоненты собраны: количество фулфилментов меньше требуемого"
                          }
                        >
                          <span>
                            <Button
                              variant="contained"
                              color="success"
                              disabled={actionPending || !canAssembleManually}
                              onClick={() => transition("assembled")}
                              startIcon={<CheckIcon />}
                              loading={transitionMutation.isPending}
                            >
                              Собрать
                            </Button>
                          </span>
                        </Tooltip>
                      )}
                      <Button
                        color="error"
                        variant="outlined"
                        disabled={actionPending}
                        onClick={() => transition("canceled")}
                        startIcon={<BlockIcon />}
                      >
                        Отменить
                      </Button>
                    </>
                  )}

                  {canWork && order.status === "assembled" && (
                    <Button
                      variant="contained"
                      color="success"
                      disabled={actionPending}
                      onClick={() => transition("shipped")}
                      startIcon={<LocalShippingIcon />}
                      loading={transitionMutation.isPending}
                    >
                      Отгрузить
                    </Button>
                  )}

                  {canWork && order.status === "shipped" && (
                    <Button
                      variant="outlined"
                      disabled={actionPending}
                      onClick={() => transition("assembled")}
                      startIcon={<UndoIcon />}
                      loading={transitionMutation.isPending}
                    >
                      Вернуть в Собран
                    </Button>
                  )}

                  {canWork && order.status === "canceled" && (
                    <Button
                      variant="outlined"
                      disabled={actionPending}
                      onClick={() => transition(order.type === "direct" ? "draft" : "confirmed")}
                      startIcon={<UndoIcon />}
                      loading={transitionMutation.isPending}
                    >
                      {order.type === "direct" ? "Вернуть в черновик" : "Вернуть в Подтверждён"}
                    </Button>
                  )}
                </>
              ) : undefined
            }
          />

          <Paper>
            <Stack spacing={1.5} sx={{p: 3}}>
              <OrderMetaSection
                order={order}
                canEdit={canEdit}
                onEditingChange={setIsEditingMeta}
              />
            </Stack>
          </Paper>

          <AttachmentsSection
            value={order.attachments}
            canEdit={canEdit}
            save={(attachments) =>
              attachmentsMutation.mutateAsync({path: {id: order.id}, body: {attachments}})
            }
          />

          {order.marketplaceItems.length > 0 && (
            <Paper sx={{p: {xs: 1.5, md: 3}}}>
              <Stack
                direction={{xs: "column", sm: "row"}}
                spacing={1}
                sx={{justifyContent: "space-between", alignItems: {sm: "center"}, mb: 2}}
              >
                <Typography variant="subtitle1" sx={{fontWeight: 600}}>
                  Состав заказа на маркетплейсе
                </Typography>
                {canViewFinance && order.marketplaceOrder && (
                  <Button startIcon={<PaymentsIcon />} onClick={() => openFinance(order.id)}>
                    Финансы и история
                  </Button>
                )}
              </Stack>
              <OrderMarketplaceItemsSection order={order} />
            </Paper>
          )}

          <Paper sx={{p: 3}}>
            <Typography variant="subtitle1" sx={{fontWeight: 600, mb: 2}}>
              Коробки и состав
            </Typography>
            <OrderBoxesSection order={order} canEdit={canWork} />
          </Paper>

          {(order.status === "assembly" || order.status === "assembled") && (
            <Paper sx={{p: 3}}>
              <OrderAssemblyTasksSection
                order={order}
                canEditTask={canWork}
                canTransitionStatus={canAssemble}
              />
            </Paper>
          )}

          {canViewFinance && order.marketplaceOrder && (
            <OrderFinanceDialog
              order={order}
              open={financeId === order.id}
              onClose={closeFinance}
            />
          )}

          <ConfirmDialog
            open={cancelConfirm}
            onClose={() => setCancelConfirm(false)}
            title="Отменить заказ?"
            confirmText="Отменить заказ"
            confirmColor="error"
            onConfirm={() =>
              transitionMutation.mutate({path: {id: order.id}, body: {targetStatus: "canceled"}})
            }
            isPending={transitionMutation.isPending}
          />

          <ConfirmDialog
            open={rebindConfirm}
            onClose={() => setRebindConfirm(false)}
            title="Обновить привязку?"
            confirmText="Обновить"
            onConfirm={() => rebindMutation.mutate({path: {id: order.id}})}
            isPending={rebindMutation.isPending}
          >
            <Typography variant="body2">
              Позиции, чья карточка теперь привязана к другому товару каталога, будут заменены в
              коробках на новый товар. Раскладка по коробкам сохранится.
            </Typography>
          </ConfirmDialog>

          <ConfirmDialog
            open={deleteConfirm}
            onClose={() => setDeleteConfirm(false)}
            title="Удалить заказ?"
            confirmText="Удалить"
            confirmColor="error"
            onConfirm={handleDelete}
            isPending={deleteMutation.isPending}
          />

          <ConfirmDialog
            open={emptyBoxesConfirm !== null}
            onClose={() => setEmptyBoxesConfirm(null)}
            title={
              emptyBoxesConfirm === "assembly" ? "Отправить заказ на сборку?" : "Подтвердить заказ?"
            }
            confirmText={emptyBoxesConfirm === "assembly" ? "На сборку" : "Подтвердить"}
            maxWidth="sm"
            onConfirm={() => emptyBoxesConfirm && doTransition(emptyBoxesConfirm)}
            isPending={transitionMutation.isPending}
            confirmColor={"error"}
          >
            {order.boxes.length === 0 ? (
              <Typography variant="body2">В заказе нет ни одной коробки.</Typography>
            ) : (
              <>
                <Typography variant="body2">В заказе есть коробки без компонентов:</Typography>
                <Box component="ul" sx={{mt: 1, mb: 0, pl: 3}}>
                  {emptyBoxes.map((box) => (
                    <Typography key={box.id} component="li" variant="body2">
                      {formatBoxLabel(box, order.boxes)}
                    </Typography>
                  ))}
                </Box>
              </>
            )}
            <Typography variant="body2" sx={{mt: 2}}>
              Всё равно продолжить?
            </Typography>
          </ConfirmDialog>
        </Stack>
      </CatalogItemDrawerHost>
    </Box>
  );
}

export default OrderPage;
