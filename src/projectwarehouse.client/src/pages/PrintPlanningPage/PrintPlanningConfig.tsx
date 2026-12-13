import React from "react";
import {mdiPrinter3d} from "@mdi/js";
import SvgIcon from "@mui/material/SvgIcon";
import FactoryOutlinedIcon from "@mui/icons-material/FactoryOutlined";
import ViewInArOutlinedIcon from "@mui/icons-material/ViewInArOutlined";
import Inventory2OutlinedIcon from "@mui/icons-material/Inventory2Outlined";
import PlaylistAddCheckOutlinedIcon from "@mui/icons-material/PlaylistAddCheckOutlined";
import ViewTimelineOutlinedIcon from "@mui/icons-material/ViewTimelineOutlined";
import {printPlanningReadPermissions} from "@/features/printPlanning/permissions";
import type {NavModule} from "@/navigation/navSection";

export const printPlanningModule: NavModule = {
  basePath: "/print-planning",
  requiredFeature: "printPlanning",
  sections: [
    {
      label: "Принтеры",
      path: "printers",
      icon: (
        <SvgIcon fontSize="small">
          <path d={mdiPrinter3d} />
        </SvgIcon>
      ),
      requiredPermission: printPlanningReadPermissions,
      component: React.lazy(() => import("./pages/PrintersPage/PrintersPage")),
    },
    {
      label: "Библиотека",
      path: "library",
      icon: <ViewInArOutlinedIcon fontSize="small" />,
      requiredPermission: printPlanningReadPermissions,
      component: React.lazy(() => import("./pages/PrintLibraryPage/PrintLibraryPage")),
      subroutes: [
        {
          path: "plates/:id",
          component: React.lazy(() => import("./pages/PrintLibraryPage/PrintPlatePage")),
        },
      ],
    },
    {
      label: "Прогоны",
      path: "runs",
      icon: <FactoryOutlinedIcon fontSize="small" />,
      requiredPermission: printPlanningReadPermissions,
      component: React.lazy(() => import("./pages/PrintRunsPage/PrintRunsPage")),
    },
    {
      label: "Расписание",
      path: "schedule",
      icon: <ViewTimelineOutlinedIcon fontSize="small" />,
      requiredPermission: printPlanningReadPermissions,
      component: React.lazy(() => import("./pages/PrintSchedulePage/PrintSchedulePage")),
    },
    {
      label: "Потребности",
      path: "demands",
      icon: <PlaylistAddCheckOutlinedIcon fontSize="small" />,
      requiredPermission: printPlanningReadPermissions,
      component: React.lazy(() => import("./pages/PrintDemandsPage/PrintDemandsPage")),
    },
    {
      label: "Выпуск",
      path: "output",
      icon: <Inventory2OutlinedIcon fontSize="small" />,
      requiredPermission: printPlanningReadPermissions,
      component: React.lazy(() => import("./pages/PrintOutputPage/PrintOutputPage")),
    },
  ],
};
