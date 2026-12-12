import type {
  AppEntity,
  AppEntityType,
  CatalogItemType,
  MarketplaceType,
  OrderStatus,
  ReceiptStatus,
  StocktakeStatus,
  WriteoffStatus,
} from "@/api";
import type {SchedulerEventColor} from "@mui/x-scheduler/models";
import {interpolateArgs} from "@/utils/interpolateArgs.ts";
import WarehouseIcon from "@mui/icons-material/Warehouse";
import PersonIcon from "@mui/icons-material/Person";
import AdminPanelSettingsIcon from "@mui/icons-material/AdminPanelSettings";
import InventoryIcon from "@mui/icons-material/Inventory";
import AssignmentIcon from "@mui/icons-material/Assignment";
import QuestionMarkIcon from "@mui/icons-material/QuestionMark";
import StorefrontIcon from "@mui/icons-material/Storefront";
import LocalOfferIcon from "@mui/icons-material/LocalOffer";
import RuleIcon from "@mui/icons-material/Rule";
import HistoryIcon from "@mui/icons-material/History";
import Inventory2Icon from "@mui/icons-material/Inventory2";
import SwapVertIcon from "@mui/icons-material/SwapVert";
import InsightsIcon from "@mui/icons-material/Insights";
import BusinessIcon from "@mui/icons-material/Business";
import PrecisionManufacturingIcon from "@mui/icons-material/PrecisionManufacturing";
import FactoryOutlinedIcon from "@mui/icons-material/FactoryOutlined";
import ViewInArOutlinedIcon from "@mui/icons-material/ViewInArOutlined";
import SettingsEthernetIcon from "@mui/icons-material/SettingsEthernet";
import React from "react";
import {Chip, Typography} from "@mui/material";
import ReceiptStatusChip from "@/components/receipts/ReceiptStatusChip.tsx";
import {formatReceiptNumber} from "@/components/receipts/receiptUtils.ts";
import StocktakeStatusChip from "@/components/stocktakes/StocktakeStatusChip.tsx";
import {formatStocktakeNumber} from "@/components/stocktakes/stocktakeUtils.ts";
import CatalogItemTypeChip from "@/components/catalog/CatalogItemTypeChip.tsx";
import {
  MARKETPLACE_TYPE_COLORS,
  MARKETPLACE_TYPE_LABELS,
} from "@/components/marketplace/marketplaceUtils.ts";
import {formatOrderNumber} from "@/components/orders/orderUtils.ts";
import OrderStatusChip from "@/components/orders/OrderStatusChip.tsx";
import WriteoffStatusChip from "@/components/writeoffs/WriteoffStatusChip.tsx";

type EntityTypeConfig = {
  linkTemplate: string;
  typeName: string;
  icon: React.ReactNode;
  renderAdditionalCardContent?: (entity: ResolvedEntity) => React.ReactNode;
  renderAdditionalSearchContent?: (entity: ResolvedEntity) => React.ReactNode;
  getEventCalendarTitle?: (entity: AppEntity) => string;
  getStatusColor?: (entity: AppEntity) => SchedulerEventColor;
};

type ResolvedEntity = {
  link: string;
  typeName: string;
  icon: React.ReactNode;
  eventCalendarTitle: string;
  statusColor: SchedulerEventColor;
  renderAdditionalCardContent?: (entity: ResolvedEntity) => React.ReactNode;
  renderAdditionalSearchContent?: (entity: ResolvedEntity) => React.ReactNode;
} & AppEntity;

export const entitiesTypes: Record<AppEntityType, EntityTypeConfig> = {
  unknown: {
    linkTemplate: "#",
    typeName: "Обновите приложение",
    icon: <QuestionMarkIcon />,
  },
  user: {
    linkTemplate: "/settings/employees/{id}",
    typeName: "Сотрудник",
    icon: <PersonIcon />,
    renderAdditionalCardContent: (e) => (
      <>
        <Typography>{e.additionalFields?.username as string}</Typography>
        {e.additionalFields?.email && (
          <Typography variant={"caption"}>{e.additionalFields?.email as string}</Typography>
        )}
      </>
    ),
  },
  roles: {
    linkTemplate: "/settings/roles",
    typeName: "Роли",
    icon: <AdminPanelSettingsIcon />,
  },
  warehouse: {
    linkTemplate: "/storage/warehouses/{id}",
    typeName: "Склад",
    icon: <WarehouseIcon />,
    renderAdditionalCardContent: (e) => (
      <>
        <Typography>Товаров: {(e.additionalFields?.totalItemsCount as number) || "—"}</Typography>
      </>
    ),
  },
  printer: {
    linkTemplate: "/print-planning/printers",
    typeName: "3D-принтер",
    icon: <PrecisionManufacturingIcon />,
  },
  warehouseGateway: {
    linkTemplate: "no-link",
    typeName: "Шлюз склада",
    icon: <SettingsEthernetIcon />,
  },
  printPart: {
    linkTemplate: "/print-planning/library?tab=parts",
    typeName: "Деталь печати",
    icon: <ViewInArOutlinedIcon />,
  },
  printProductRecipe: {
    linkTemplate: "/print-planning/library?tab=recipes",
    typeName: "Состав товара для печати",
    icon: <InventoryIcon />,
  },
  printPlate: {
    linkTemplate: "/print-planning/library/plates/{id}",
    typeName: "Печатная плата",
    icon: <ViewInArOutlinedIcon />,
  },
  printPlateVersion: {
    linkTemplate: "/print-planning/library",
    typeName: "Версия печатной платы",
    icon: <ViewInArOutlinedIcon />,
  },
  printRun: {
    linkTemplate: "/print-planning/runs",
    typeName: "Прогон печати",
    icon: <FactoryOutlinedIcon />,
  },
  printPartStock: {
    linkTemplate: "/print-planning/output",
    typeName: "Остаток детали у принтеров",
    icon: <InventoryIcon />,
  },
  printAssemblyRelease: {
    linkTemplate: "/print-planning/output?tab=releases",
    typeName: "Выпуск печати",
    icon: <Inventory2Icon />,
  },
  printDemand: {
    linkTemplate: "/print-planning/demands",
    typeName: "Потребность в печати",
    icon: <FactoryOutlinedIcon />,
  },
  storagePlaceNode: {
    linkTemplate: "no-link",
    typeName: "Место хранения",
    icon: <WarehouseIcon />,
  },
  catalogItem: {
    linkTemplate: "/catalog?item={id}",
    typeName: "Товар",
    icon: <InventoryIcon />,
    renderAdditionalSearchContent: (e) => (
      <>
        {e.additionalFields?.article && (
          <Typography sx={{fontFamily: "monospace"}}>
            {e.additionalFields.article as string}
          </Typography>
        )}
        {e.additionalFields?.type && (
          <CatalogItemTypeChip type={e.additionalFields.type as CatalogItemType} />
        )}
      </>
    ),
  },
  writeoff: {
    linkTemplate: "/operations/writeoffs/{id}",
    typeName: "Списание",
    icon: <AssignmentIcon />,
    renderAdditionalCardContent: (e) => (
      <>
        {e.additionalFields?.number && (
          <Typography sx={{fontFamily: "monospace"}}>
            СПС-{String(e.additionalFields.number as number).padStart(5, "0")}
          </Typography>
        )}
        {e.additionalFields?.status && (
          <WriteoffStatusChip status={e.additionalFields.status as WriteoffStatus} />
        )}
      </>
    ),
  },
  stocktake: {
    linkTemplate: "/operations/stocktakes/{id}",
    typeName: "Инвентаризация",
    icon: <AssignmentIcon />,
    getStatusColor: (e) => {
      const statusColors: Record<StocktakeStatus, SchedulerEventColor> = {
        planned: "blue",
        draft: "grey",
        inProgress: "amber",
        finished: "green",
        canceled: "red",
      };
      const status = e.additionalFields?.status as StocktakeStatus | undefined;
      return status != null ? statusColors[status] : "teal";
    },
    getEventCalendarTitle: (e) => {
      const number = e.additionalFields?.number as number | undefined;
      const prefix = number != null ? formatStocktakeNumber(number) : null;
      return [prefix, e.name].filter(Boolean).join(" — ");
    },
    renderAdditionalCardContent: (e) => (
      <>
        {e.additionalFields?.number && (
          <Typography sx={{fontFamily: "monospace"}}>
            {formatStocktakeNumber(e.additionalFields.number as number)}
          </Typography>
        )}
        {e.additionalFields?.status && (
          <StocktakeStatusChip status={e.additionalFields.status as StocktakeStatus} />
        )}
      </>
    ),
  },
  order: {
    linkTemplate: "/operations/orders/{id}",
    typeName: "Заказ",
    icon: <AssignmentIcon />,
    renderAdditionalCardContent: (e) => (
      <>
        {e.additionalFields?.number && (
          <Typography sx={{fontFamily: "monospace"}}>
            ЗКЗ-{String(e.additionalFields.number as number).padStart(5, "0")}
          </Typography>
        )}
        {e.additionalFields?.status && (
          <OrderStatusChip status={e.additionalFields.status as OrderStatus} />
        )}
      </>
    ),
    getStatusColor: (e) => {
      const statusColors: Record<OrderStatus, SchedulerEventColor> = {
        draft: "grey",
        confirmed: "blue",
        assembly: "amber",
        assembled: "green",
        shipped: "green",
        canceled: "red",
      };
      const status = e.additionalFields?.status as OrderStatus | undefined;
      return status != null ? statusColors[status] : "teal";
    },
    getEventCalendarTitle: (e) =>
      `${formatOrderNumber((e.additionalFields?.number as number) ?? 0)}`,
  },
  receipt: {
    linkTemplate: "/operations/receipts/{id}",
    typeName: "Приемка",
    icon: <AssignmentIcon />,
    getStatusColor: (e) => {
      const statusColors: Record<ReceiptStatus, SchedulerEventColor> = {
        draft: "grey",
        planned: "blue",
        processing: "amber",
        finished: "green",
        canceled: "red",
      };
      const status = e.additionalFields?.status as ReceiptStatus | undefined;
      return status != null ? statusColors[status] : "teal";
    },
    getEventCalendarTitle: (e) => {
      const number = e.additionalFields?.number as number | undefined;
      const prefix = number != null ? formatReceiptNumber(number) : null;
      return [prefix, e.name].filter(Boolean).join(" — ");
    },
    renderAdditionalCardContent: (e) => (
      <>
        {e.additionalFields?.number && (
          <Typography sx={{fontFamily: "monospace"}}>
            {formatReceiptNumber(e.additionalFields.number as number)}
          </Typography>
        )}
        {e.additionalFields?.status && (
          <ReceiptStatusChip status={e.additionalFields.status as ReceiptStatus} />
        )}
      </>
    ),
  },
  marketplaceAccount: {
    linkTemplate: "/marketplaces/{id}",
    typeName: "Аккаунт маркетплейса",
    icon: <StorefrontIcon />,
    renderAdditionalCardContent: (e) => (
      <>
        {e.additionalFields?.type && (
          <Chip
            size={"small"}
            label={MARKETPLACE_TYPE_LABELS[e.additionalFields.type as MarketplaceType]}
            color={MARKETPLACE_TYPE_COLORS[e.additionalFields.type as MarketplaceType]}
          />
        )}
      </>
    ),
  },
  organization: {
    linkTemplate: "/organizations/{id}",
    typeName: "Организация",
    icon: <BusinessIcon />,
    renderAdditionalSearchContent: (e) =>
      e.additionalFields?.inn ? (
        <Typography variant="caption" color="text.secondary">
          ИНН {String(e.additionalFields.inn)}
        </Typography>
      ) : null,
  },
  // Карточка не имеет своей страницы, а AppEntity для неё не несёт id аккаунта — ссылку не построить
  marketplaceCard: {
    linkTemplate: "no-link",
    typeName: "Карточка маркетплейса",
    icon: <LocalOfferIcon />,
  },
  marketplaceAutoMapRule: {
    linkTemplate: "/marketplaces/auto-map-rules",
    typeName: "Правило автосопоставления",
    icon: <RuleIcon />,
  },
  marketplaceAutoMapRules: {
    linkTemplate: "/marketplaces/auto-map-rules",
    typeName: "Правила автосопоставления",
    icon: <RuleIcon />,
  },
  // Сам журнал изменений. Не сущность, за которой ходят на страницу — заведён ради статистики хранилища
  changeLog: {
    linkTemplate: "no-link",
    typeName: "История изменений",
    icon: <HistoryIcon />,
  },
  // Тоже только ради статистики: у остатков нет своей страницы, их смотрят через склад или товар
  inventoryItem: {
    linkTemplate: "no-link",
    typeName: "Остатки",
    icon: <Inventory2Icon />,
  },
  stockMovement: {
    linkTemplate: "/storage/stock-movements",
    typeName: "Движения товаров",
    icon: <SwapVertIcon />,
  },
  fbsOrdersGrouped: {
    linkTemplate: "/operations/orders/fbs",
    typeName: "Заказы FBS",
    icon: <AssignmentIcon />,
    getEventCalendarTitle: (e) =>
      `FBS ${e.additionalFields?.completedOrders} из ${e.additionalFields?.totalOrders}${e.additionalFields?.assemblyOrders != 0 ? ` (${e.additionalFields?.assemblyOrders} на сборке)` : ""}`,
  },
  stockMovementReportPreset: {
    linkTemplate: "/storage/stock-movements",
    typeName: "Пресет отчёта о движениях",
    icon: <SwapVertIcon />,
  },
  tag: {
    linkTemplate: "/settings/tags",
    typeName: "Метка",
    icon: <LocalOfferIcon />,
  },
  tags: {
    linkTemplate: "/settings/tags",
    typeName: "Метки",
    icon: <LocalOfferIcon />,
  },
  // Only a subscription key of the assembly screen — nothing is journalled under it
  orderAssembly: {
    linkTemplate: "/operations/orders/assembly",
    typeName: "Сборка заказов",
    icon: <AssignmentIcon />,
  },
  analyticsSettings: {
    linkTemplate: "/analytics/channels",
    typeName: "Настройки аналитики",
    icon: <InsightsIcon />,
  },
};

export function resolveEntity(entity: AppEntity): ResolvedEntity {
  const config = entitiesTypes[entity.type];
  if (!config) {
    return {
      ...entitiesTypes["unknown"],
      link: "#",
      type: "unknown",
      name: "Обновите приложение",
      eventCalendarTitle: entity.name ?? "Обновите приложение",
      statusColor: "grey" as SchedulerEventColor,
    };
  }

  return {
    ...entity,
    link: interpolateArgs(config.linkTemplate, {
      id: entity.id,
      ...entity.additionalFields,
    }),
    typeName: config.typeName,
    icon: config.icon,
    eventCalendarTitle: config.getEventCalendarTitle?.(entity) ?? entity.name ?? "—",
    statusColor: config.getStatusColor?.(entity) ?? "teal",
    renderAdditionalCardContent: config.renderAdditionalCardContent,
    renderAdditionalSearchContent: config.renderAdditionalSearchContent,
  };
}
