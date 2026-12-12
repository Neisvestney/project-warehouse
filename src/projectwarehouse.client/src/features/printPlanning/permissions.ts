import type {PermissionName} from "@/api/types.gen";

export const printPlanningManage = "print_planning.manage";
export const printPlanningManageAssigned = "print_planning.manage_assigned";
export const printPlanningConfirm = "print_planning.confirm_output";
export const printPlanningConfirmAssigned = "print_planning.confirm_output_assigned";

export const printPlanningReadPermissions: PermissionName[] = [
  "print_planning.view",
  "print_planning.view_assigned",
  printPlanningManage,
  printPlanningManageAssigned,
  printPlanningConfirm,
  printPlanningConfirmAssigned,
];
