import {useRef, useState} from "react";
import {Button, Chip, Stack, Typography} from "@mui/material";
import UploadFileIcon from "@mui/icons-material/UploadFile";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {useParams} from "react-router";
import {
  printPlatesDeleteVersionMutation,
  printPlatesGetByIdOptions,
  printPlatesGetVersionsOptions,
  printPlatesPublishVersionMutation,
  printPlatesUpdateVersionMutation,
  printPlatesUploadVersionMutation,
} from "@/api/@tanstack/react-query.gen";
import type {PrintPlateVersionDto} from "@/api/types.gen";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import ConfirmDialog from "@/components/ConfirmDialog";
import NotFound from "@/components/NotFound";
import PageGenericHeader from "@/components/PageGenericHeader";
import QueryError from "@/components/QueryError";
import PrintFormDialog from "@/features/printPlanning/PrintFormDialog";
import PrintGCodeButton from "@/features/printPlanning/PrintGCodeButton";
import PrintList from "@/features/printPlanning/PrintList";
import {printPlanningManage} from "@/features/printPlanning/permissions";
import {useHasPermission} from "@/hooks/usePermission";
import {usePaginatedParams} from "@/hooks/usePaginatedParams";
import {isNotFoundError} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";
import PrintVersionForm from "./PrintVersionForm";

export default function PrintPlatePage() {
  const {id} = useParams();
  if (!id || !/^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i.test(id)) return <NotFound />;
  return <PlatePage key={id} id={id} />;
}

function PlatePage({id}: {id: string}) {
  const [edit, setEdit] = useState<PrintPlateVersionDto | null>(null);
  const [publishTarget, setPublishTarget] = useState<PrintPlateVersionDto | null>(null);
  const [deleteTarget, setDeleteTarget] = useState<PrintPlateVersionDto | null>(null);
  const fileInput = useRef<HTMLInputElement>(null);
  const queryClient = useQueryClient();
  const canEdit = useHasPermission(printPlanningManage);
  const pagination = usePaginatedParams({}, []);
  const plate = useQuery({
    ...printPlatesGetByIdOptions({path: {id}}),
    meta: {suppressGlobalError: true, suppressGlobalNotFound: true},
  });
  const versions = useQuery({
    ...printPlatesGetVersionsOptions({path: {id}, query: pagination.fetchParams}),
    enabled: !!plate.data,
    meta: {suppressGlobalError: true},
  });

  function invalidateVersions() {
    void queryClient.invalidateQueries({
      queryKey: byOperation("printPlatesGetVersions", {path: {id}}),
    });
  }
  const upload = useMutation({
    ...printPlatesUploadVersionMutation(),
    onSuccess: (version) => {
      pagination.setPage(1);
      setEdit(version);
      invalidateVersions();
    },
  });
  const update = useMutation({
    ...printPlatesUpdateVersionMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      setEdit(null);
      invalidateVersions();
    },
  });
  const publish = useMutation({
    ...printPlatesPublishVersionMutation(),
    onSuccess: () => {
      setPublishTarget(null);
      invalidateVersions();
      void queryClient.invalidateQueries({queryKey: byOperation("printPlatesGetAll")});
      void queryClient.invalidateQueries({queryKey: byOperation("printRunsGetVersionOptions")});
      void queryClient.invalidateQueries({queryKey: byOperation("printDemandsGetEligible")});
      void queryClient.invalidateQueries({queryKey: byOperation("printDemandsGetDefaults")});
      void queryClient.invalidateQueries({queryKey: byOperation("printDemandsGetPlan")});
      void queryClient.invalidateQueries({queryKey: byOperation("printSchedulesGet")});
    },
  });
  const deleteDraft = useMutation({
    ...printPlatesDeleteVersionMutation(),
    onSuccess: () => {
      setDeleteTarget(null);
      if (pagination.page > 1 && versions.data?.items.length === 1) {
        pagination.setPage(pagination.page - 1);
      }
      invalidateVersions();
    },
  });

  if (plate.isLoadingError) {
    return isNotFoundError(plate.error) ? <NotFound /> : <QueryError error={plate.error} />;
  }

  const title = plate.data?.name ?? "Печатная плата";
  return (
    <Stack spacing={2}>
      <AppBreadcrumbs
        path={[
          {name: "3D-печать", link: "/print-planning"},
          {name: "Библиотека", link: "/print-planning/library"},
          {name: title},
        ]}
      />
      <PageGenericHeader
        title={title}
        actions={
          canEdit &&
          plate.data && (
            <>
              <Button
                variant="outlined"
                loading={upload.isPending}
                startIcon={<UploadFileIcon />}
                onClick={() => fileInput.current?.click()}
              >
                Загрузить версию G-code
              </Button>
              <input
                ref={fileInput}
                hidden
                type="file"
                accept=".gcode,.gco"
                onChange={(event) => {
                  const file = event.target.files?.[0];
                  event.target.value = "";
                  if (file) upload.mutate({path: {id}, body: {file}});
                }}
              />
            </>
          )
        }
      />
      <PrintList query={versions} {...pagination} empty="Версий платы пока нет">
        {(version) => (
          <VersionRow
            version={version}
            canEdit={canEdit}
            onEdit={() => setEdit(version)}
            onPublish={() => setPublishTarget(version)}
            onDelete={() => setDeleteTarget(version)}
          />
        )}
      </PrintList>
      <PrintFormDialog
        target={edit}
        title="Параметры версии"
        busy={update.isPending}
        onClose={() => setEdit(null)}
      >
        {(version) => (
          <PrintVersionForm
            version={version}
            busy={update.isPending}
            onClose={() => setEdit(null)}
            onSave={(body, onError) => update.mutate({path: {id: version.id}, body}, {onError})}
          />
        )}
      </PrintFormDialog>
      <ConfirmDialog
        open={publishTarget !== null}
        title="Опубликовать версию?"
        confirmText="Опубликовать"
        isPending={publish.isPending}
        onClose={() => setPublishTarget(null)}
        onConfirm={() => {
          if (publishTarget) publish.mutate({path: {id: publishTarget.id}});
        }}
      >
        Файл и параметры версии будут зафиксированы. Для новых прогонов будет доступна эта версия.
        Уже назначенные прогоны сохранят свои версии.
      </ConfirmDialog>
      <ConfirmDialog
        open={deleteTarget !== null}
        title="Удалить черновик?"
        confirmText="Удалить"
        confirmColor="error"
        isPending={deleteDraft.isPending}
        onClose={() => setDeleteTarget(null)}
        onConfirm={() => {
          if (deleteTarget) deleteDraft.mutate({path: {id: deleteTarget.id}});
        }}
      >
        {deleteTarget && `Версия ${deleteTarget.number} будет удалена из библиотеки.`}
      </ConfirmDialog>
    </Stack>
  );
}

function VersionRow({
  version,
  canEdit,
  onEdit,
  onPublish,
  onDelete,
}: {
  version: PrintPlateVersionDto;
  canEdit: boolean;
  onEdit: () => void;
  onPublish: () => void;
  onDelete: () => void;
}) {
  const canPublish =
    version.durationMinutes !== null &&
    version.outputs.length > 0 &&
    (version.anyPrinter || version.compatiblePrinters.length > 0);
  const compatibility = version.anyPrinter
    ? "Все принтеры"
    : version.compatiblePrinters.map((printer) => printer.name).join(", ");
  return (
    <Stack
      direction={{xs: "column", md: "row"}}
      sx={{alignItems: {md: "center"}, justifyContent: "space-between"}}
      spacing={1}
    >
      <Stack spacing={0.5} sx={{overflowWrap: "anywhere"}}>
        <Stack direction="row" useFlexGap sx={{flexWrap: "wrap", alignItems: "center"}} spacing={1}>
          <Typography sx={{fontWeight: 600}}>Версия {version.number}</Typography>
          <Chip
            size="small"
            variant="outlined"
            color={version.publishedAt && !version.retiredAt ? "success" : "default"}
            label={version.retiredAt ? "Архивная" : version.publishedAt ? "Активная" : "Черновик"}
          />
        </Stack>
        <Typography variant="body2" color="text.secondary">
          {version.fileName}
          {version.durationMinutes !== null &&
            ` · ${version.durationMinutes} мин ${version.hasPrintOnlyDuration ? "печати" : "на цикл"}`}
        </Typography>
        {!!version.outputs.length && (
          <Typography variant="body2">
            {version.outputs.map((part) => `${part.partName} × ${part.quantity}`).join(", ")}
          </Typography>
        )}
        {compatibility && (
          <Typography variant="caption" color="text.secondary">
            {compatibility}
          </Typography>
        )}
      </Stack>
      <Stack direction="row" sx={{flexWrap: "wrap"}} useFlexGap spacing={0.5}>
        <PrintGCodeButton versionId={version.id} fileName={version.fileName} />
        {canEdit && !version.publishedAt && (
          <>
            <Button size="small" onClick={onEdit}>
              Параметры
            </Button>
            <Button size="small" disabled={!canPublish} onClick={onPublish}>
              Опубликовать
            </Button>
            <Button size="small" color="error" onClick={onDelete}>
              Удалить черновик
            </Button>
          </>
        )}
      </Stack>
    </Stack>
  );
}
