import {useContext, useState} from "react";
import {Button} from "@mui/material";
import {Link} from "react-router";
import {useIsMutating, useMutation, useQueryClient} from "@tanstack/react-query";
import {enqueueSnackbar} from "notistack";
import {printRunsSetOutcome, printRunsStartRemote} from "@/api/sdk.gen";
import type {PrintRunDto} from "@/api/types.gen";
import ConfirmDialog from "@/components/ConfirmDialog";
import {useHasWarehousePermission} from "@/hooks/usePermission";
import {extractErrorMessage, firstFieldError, isAppProblemDetails} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";
import {printPlanningManage, printPlanningManageAssigned} from "./permissions";
import {ReviewRunContext} from "./ReviewRunContext";

export function PreviousRunLink({
  error,
  warehouseId,
  onClose,
}: {
  error: unknown;
  warehouseId: string;
  onClose: () => void;
}) {
  const field = isAppProblemDetails(error) ? firstFieldError(error) : undefined;
  const id = field?.args?.runId;
  if (field?.code !== "printPrinterBedOccupied" || typeof id !== "string") return null;
  return (
    <Button
      component={Link}
      onClick={onClose}
      state={{scrollToRun: true}}
      to={`/print-planning/schedule?warehouseId=${warehouseId}&runId=${encodeURIComponent(id)}&scheduleView=timeline`}
    >
      К предыдущему прогону
    </Button>
  );
}

export default function PrintRemoteActions({run}: {run: PrintRunDto}) {
  const review = useContext(ReviewRunContext);
  const canEdit = useHasWarehousePermission(
    printPlanningManage,
    printPlanningManageAssigned,
    run.warehouseId,
  );
  if (!canEdit || run.outcome || run.bedReleasedAt || !run.startedAt) return null;
  if (run.remoteNeedsReview)
    return review ? (
      <Button size="small" onClick={() => review(run.id)}>
        Проверить состояние
      </Button>
    ) : (
      <Button
        size="small"
        component={Link}
        state={{scrollToRun: true}}
        to={`/print-planning/schedule?warehouseId=${run.warehouseId}&runId=${run.id}&scheduleView=timeline`}
      >
        К сверке
      </Button>
    );
  if (!run.remoteStartPending || (!run.remoteStartError && !run.remoteStartDeferred)) return null;
  return <PendingActions key={run.startedAt} run={run} />;
}

function PendingActions({run}: {run: PrintRunDto}) {
  const [confirm, setConfirm] = useState(false);
  const client = useQueryClient();
  const mutationKey = ["remoteRunAction", run.id];
  const busy = useIsMutating({mutationKey}) > 0;
  const action = useMutation({
    mutationKey,
    retry: false,
    mutationFn: async (kind: "retry" | "cancel") => {
      const path = {id: run.id};
      const expectedStartedAt = run.startedAt!;
      if (kind === "retry")
        await printRunsStartRemote({
          path,
          body: {
            expectedStartedAt,
            expectedPrinterId: run.printerId,
            expectedPlateVersionId: run.plateVersionId,
            expectedGCodeFileId: run.gCodeFileId,
          },
          throwOnError: true,
        });
      else
        await printRunsSetOutcome({
          path,
          body: {
            expectedStartedAt,
            requirePending: true,
            requireReview: false,
            outcome: "canceled",
          },
          throwOnError: true,
        });
    },
    onSuccess: (_, kind) => {
      setConfirm(false);
      enqueueSnackbar(kind === "retry" ? "Запуск поставлен в очередь" : "Прогон отменён", {
        variant: "success",
      });
    },
    onError: (error) => enqueueSnackbar(extractErrorMessage(error), {variant: "error"}),
    onSettled: async () => {
      await Promise.all(
        [
          byOperation("printSchedulesGet"),
          byOperation("printRunsGetAll"),
          byOperation("printRunsGetById"),
          byOperation("printDemandsGetPlan"),
          byOperation("printSchedulesGetShift"),
        ].map((queryKey) => client.invalidateQueries({queryKey})),
      );
    },
  });
  return (
    <>
      {run.remoteStartError && (
        <Button
          size="small"
          disabled={busy}
          loading={action.isPending && action.variables === "retry"}
          onClick={() => action.mutate("retry")}
        >
          Повторить
        </Button>
      )}
      <Button size="small" color="error" disabled={busy} onClick={() => setConfirm(true)}>
        Отменить запуск
      </Button>
      <ConfirmDialog
        open={confirm}
        onClose={() => setConfirm(false)}
        title="Отменить запуск?"
        confirmText="Отменить прогон"
        confirmColor="error"
        isPending={busy}
        onConfirm={() => action.mutate("cancel")}
      >
        Прогон «{run.plateName}» на принтере «{run.printerName}» будет отменён. Стол освободится в
        WMS.
      </ConfirmDialog>
    </>
  );
}
