import {useRef, useState} from "react";
import {Alert, Button, Chip, Stack, Typography} from "@mui/material";
import UploadFileIcon from "@mui/icons-material/UploadFile";
import PrintGCodeMetadata from "@/features/printPlanning/PrintGCodeMetadata";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {useSnackbar} from "notistack";
import {useParams} from "react-router";
import {
  printPlatesCopyVersionMutation,
  printPlatesDeleteVersionMutation,
  printPlatesGetByIdOptions,
  printPlatesGetVersionsOptions,
  printPlatesPublishVersionMutation,
  printPlatesReactivateVersionMutation,
  printPlatesRenameMutation,
  printPlatesRetireVersionMutation,
  printPlatesSetDisabledMutation,
  printPlatesUpdateVersionMutation,
  printPlatesUploadVersionMutation,
} from "@/api/@tanstack/react-query.gen";
import type {PrintPlateDto, PrintPlateVersionDto} from "@/api/types.gen";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import ConfirmDialog from "@/components/ConfirmDialog";
import NotFound from "@/components/NotFound";
import PageGenericHeader from "@/components/PageGenericHeader";
import QueryError from "@/components/QueryError";
import {useUploadProgress} from "@/components/files/hooks/useUploadProgress";
import AddFileInput from "@/components/files/inputs/AddFileInput";
import PrintFormDialog from "@/features/printPlanning/PrintFormDialog";
import PrintGCodeButton from "@/features/printPlanning/PrintGCodeButton";
import PrintList from "@/features/printPlanning/PrintList";
import {printPlanningManage} from "@/features/printPlanning/permissions";
import {useHasPermission} from "@/hooks/usePermission";
import {usePaginatedParams} from "@/hooks/usePaginatedParams";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {extractErrorMessage, isNotFoundError} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";
import PrintVersionForm from "./PrintVersionForm";
import PrintNameForm from "./PrintNameForm";

const versionActions = {
  publish: {title: "Опубликовать версию?", label: "Опубликовать", color: "primary"},
  reactivate: {title: "Включить версию?", label: "Включить", color: "primary"},
  retire: {title: "Отключить версию?", label: "Отключить", color: "warning"},
  delete: {title: "Удалить версию?", label: "Удалить", color: "error"},
} as const;

type VersionAction = keyof typeof versionActions;

export default function PrintPlatePage() {
  const {id} = useParams();
  if (!id || !/^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i.test(id)) return <NotFound />;
  return <PlatePage key={id} id={id} />;
}

function PlatePage({id}: {id: string}) {
  const [edit, setEdit] = useState<PrintPlateVersionDto | null>(null);
  const [renameTarget, setRenameTarget] = useState<PrintPlateDto | null>(null);
  const [plateTarget, setPlateTarget] = useState<PrintPlateDto | null>(null);
  const [versionTarget, setVersionTarget] = useState<{
    action: VersionAction;
    version: PrintPlateVersionDto;
  } | null>(null);
  const [shownPlate, releasePlate] = useRetainedValue(plateTarget);
  const [shownVersion, releaseVersion] = useRetainedValue(versionTarget);
  const {progress, trackUpload} = useUploadProgress();
  const pageAfterConfirmation = useRef<number | null>(null);
  const queryClient = useQueryClient();
  const {enqueueSnackbar} = useSnackbar();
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
  function invalidatePlate() {
    void queryClient.invalidateQueries({queryKey: byOperation("printPlatesGetById", {path: {id}})});
    void queryClient.invalidateQueries({queryKey: byOperation("printPlatesGetAll")});
  }
  function invalidatePlanning() {
    void queryClient.invalidateQueries({queryKey: byOperation("printRunsGetVersionOptions")});
    void queryClient.invalidateQueries({queryKey: byOperation("printDemandsGetEligible")});
    void queryClient.invalidateQueries({queryKey: byOperation("printDemandsGetDefaults")});
    void queryClient.invalidateQueries({queryKey: byOperation("printDemandsGetPlan")});
    void queryClient.invalidateQueries({queryKey: byOperation("printSchedulesGet")});
  }
  function invalidatePublication() {
    setVersionTarget(null);
    invalidateVersions();
    invalidatePlate();
    invalidatePlanning();
  }
  const rename = useMutation({
    ...printPlatesRenameMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      setRenameTarget(null);
      invalidatePlate();
      invalidateVersions();
      invalidatePlanning();
      void queryClient.invalidateQueries({queryKey: byOperation("printRunsGetAll")});
      void queryClient.invalidateQueries({queryKey: byOperation("printRunsGetById")});
    },
  });
  const setDisabled = useMutation({
    ...printPlatesSetDisabledMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      setPlateTarget(null);
      invalidatePlate();
      invalidatePlanning();
    },
  });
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
  const copy = useMutation({
    ...printPlatesCopyVersionMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: ({number}) => {
      setEdit(null);
      invalidateVersions();
      enqueueSnackbar(`Создан черновик версии ${number}`, {variant: "success"});
    },
  });
  const publish = useMutation({
    ...printPlatesPublishVersionMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: invalidatePublication,
  });
  const retire = useMutation({
    ...printPlatesRetireVersionMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: invalidatePublication,
  });
  const reactivate = useMutation({
    ...printPlatesReactivateVersionMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: invalidatePublication,
    onError: () => {
      invalidatePlate();
      invalidateVersions();
    },
  });
  const remove = useMutation({
    ...printPlatesDeleteVersionMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      setVersionTarget(null);
      if (pagination.page > 1 && versions.data?.items.length === 1) {
        pageAfterConfirmation.current = pagination.page - 1;
      }
      invalidateVersions();
      invalidatePlate();
    },
  });
  const versionMutations = {publish, reactivate, retire, delete: remove};
  const action = shownVersion && versionActions[shownVersion.action];
  const mutation = shownVersion && versionMutations[shownVersion.action];
  const saving = update.isPending || copy.isPending;

  if (plate.isLoadingError) {
    return isNotFoundError(plate.error) ? <NotFound /> : <QueryError error={plate.error} />;
  }

  const currentPlate = plate.data;
  const title = currentPlate?.name ?? "Нарезка";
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
        title={
          <Stack
            component="span"
            direction="row"
            spacing={1}
            useFlexGap
            sx={{alignItems: "center", flexWrap: "wrap"}}
          >
            <Typography
              component="span"
              variant="inherit"
              sx={{overflowWrap: "anywhere", minWidth: 0}}
            >
              {title}
            </Typography>
            {currentPlate?.isDisabled && (
              <Chip component="span" label="Нарезка отключена" size="small" variant="outlined" />
            )}
          </Stack>
        }
        actions={
          canEdit &&
          currentPlate && (
            <>
              <Button onClick={() => setRenameTarget(currentPlate)}>Переименовать</Button>
              <Button
                color={currentPlate.isDisabled ? "primary" : "warning"}
                onClick={() => {
                  setDisabled.reset();
                  setPlateTarget(currentPlate);
                }}
              >
                {currentPlate.isDisabled ? "Включить нарезку" : "Отключить нарезку"}
              </Button>
              <AddFileInput
                size="medium"
                loading={upload.isPending}
                progress={progress}
                startIcon={<UploadFileIcon />}
                label="Загрузить версию G-code"
                accept=".gcode,.gco"
                onChange={async ([file]) => {
                  if (file) {
                    await trackUpload(file, (fetch) =>
                      upload.mutateAsync({path: {id}, body: {file}, fetch}),
                    ).catch(() => undefined);
                  }
                }}
              />
            </>
          )
        }
      />
      <PrintList query={versions} {...pagination} empty="У нарезки пока нет версий">
        {(version) => (
          <VersionRow
            version={version}
            canEdit={canEdit}
            hasNoActiveVersion={currentPlate?.hasActiveVersion === false}
            plateDisabled={plate.data?.isDisabled ?? false}
            onEdit={() => setEdit(version)}
            onAction={(action) => {
              versionMutations[action].reset();
              setVersionTarget({action, version});
            }}
          />
        )}
      </PrintList>
      <PrintFormDialog
        target={edit}
        title="Параметры версии"
        busy={saving}
        onClose={() => setEdit(null)}
      >
        {(version) => (
          <PrintVersionForm
            version={version}
            busy={saving}
            onClose={() => setEdit(null)}
            onSave={(body, onError) =>
              (version.publishedAt ? copy : update).mutate(
                {path: {id: version.id}, body},
                {onError},
              )
            }
          />
        )}
      </PrintFormDialog>
      <PrintFormDialog
        target={renameTarget}
        title="Переименовать нарезку"
        busy={rename.isPending}
        onClose={() => setRenameTarget(null)}
      >
        {(target) => (
          <PrintNameForm
            initialName={target.name}
            pending={rename.isPending}
            onClose={() => setRenameTarget(null)}
            onSave={(name, onError) => rename.mutate({path: {id}, body: {name}}, {onError})}
          />
        )}
      </PrintFormDialog>
      <ConfirmDialog
        open={plateTarget !== null}
        title={shownPlate?.isDisabled ? "Включить нарезку?" : "Отключить нарезку?"}
        confirmText={shownPlate?.isDisabled ? "Включить" : "Отключить"}
        confirmColor={shownPlate?.isDisabled ? "primary" : "warning"}
        isPending={setDisabled.isPending}
        onClose={() => setPlateTarget(null)}
        onExited={releasePlate}
        onConfirm={() => {
          if (plateTarget)
            setDisabled.mutate({path: {id}, body: {isDisabled: !plateTarget.isDisabled}});
        }}
      >
        <Stack spacing={1}>
          <Typography>
            {shownPlate?.isDisabled
              ? "Если у нарезки есть опубликованная активная версия, она будет доступна для новых прогонов и планирования."
              : "Нарезка исчезнет из подбора для новых прогонов и планирования. Уже назначенные прогоны сохранят свои версии."}
          </Typography>
          {setDisabled.isError && (
            <Alert severity="error">{extractErrorMessage(setDisabled.error)}</Alert>
          )}
        </Stack>
      </ConfirmDialog>
      <ConfirmDialog
        open={versionTarget !== null}
        title={action?.title ?? ""}
        confirmText={action?.label}
        confirmColor={action?.color}
        isPending={mutation?.isPending}
        onClose={() => setVersionTarget(null)}
        onExited={() => {
          releaseVersion();
          if (pageAfterConfirmation.current !== null) {
            pagination.setPage(pageAfterConfirmation.current);
            pageAfterConfirmation.current = null;
          }
        }}
        onConfirm={() => {
          if (versionTarget) mutation?.mutate({path: {id: versionTarget.version.id}});
        }}
      >
        {shownVersion && (
          <Stack spacing={1}>
            {shownVersion.action === "publish" && (
              <Typography>
                Файл и параметры версии будут зафиксированы.{" "}
                {plate.data?.isDisabled
                  ? "Версия станет доступна для новых прогонов после включения нарезки."
                  : "Эта версия будет доступна для новых прогонов."}{" "}
                Уже назначенные прогоны сохранят свои версии.
              </Typography>
            )}
            {shownVersion.action === "retire" && (
              <Typography>
                Версия {shownVersion.version.number} станет архивной. Уже назначенные прогоны
                сохранят её.
              </Typography>
            )}
            {shownVersion.action === "reactivate" && (
              <Typography>
                Версия {shownVersion.version.number} снова станет активной.{" "}
                {currentPlate?.isDisabled
                  ? "Она будет доступна для новых прогонов после включения нарезки."
                  : "Её можно будет выбирать для новых прогонов."}
              </Typography>
            )}
            {shownVersion.action === "delete" && (
              <Typography>
                Версия {shownVersion.version.number} будет удалена из библиотеки. Удалить можно
                версию без связанных прогонов.
              </Typography>
            )}
            {mutation?.isError && (
              <Alert severity="error">{extractErrorMessage(mutation.error)}</Alert>
            )}
          </Stack>
        )}
      </ConfirmDialog>
    </Stack>
  );
}

function VersionRow({
  version,
  canEdit,
  hasNoActiveVersion,
  plateDisabled,
  onEdit,
  onAction,
}: {
  version: PrintPlateVersionDto;
  canEdit: boolean;
  hasNoActiveVersion: boolean;
  plateDisabled: boolean;
  onEdit: () => void;
  onAction: (action: VersionAction) => void;
}) {
  const active = !!version.publishedAt && !version.retiredAt;
  const canPublish =
    version.durationMinutes !== null &&
    version.outputs.length > 0 &&
    (version.anyPrinter || version.compatiblePrinters.length > 0);
  const compatibility = version.anyPrinter
    ? "Все принтеры"
    : version.compatiblePrinters.map((printer) => printer.name).join(", ");
  return (
    <Stack spacing={1.5} sx={{minWidth: 0, overflowWrap: "anywhere"}}>
      <Stack spacing={0.5}>
        <Stack direction="row" useFlexGap sx={{flexWrap: "wrap", alignItems: "center"}} spacing={1}>
          <Typography sx={{fontWeight: 600}}>Версия {version.number}</Typography>
          <Chip
            size="small"
            variant="outlined"
            color={active && !plateDisabled ? "success" : "default"}
            label={
              version.retiredAt
                ? "Архивная"
                : active
                  ? plateDisabled
                    ? "Опубликована"
                    : "Активная"
                  : "Черновик"
            }
          />
        </Stack>
      </Stack>
      <PrintGCodeMetadata
        layout="grid"
        fileName={version.fileName}
        metadata={version.gCodeMetadata}
        durationMinutes={version.durationMinutes}
        outputCount={version.outputs.reduce((sum, part) => sum + part.quantity, 0)}
      />
      {(version.outputs.length > 0 || compatibility) && (
        <Stack spacing={0.5}>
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
      )}
      <Stack direction="row" sx={{flexWrap: "wrap"}} useFlexGap spacing={1}>
        {canEdit && !version.publishedAt && (
          <Button
            size="small"
            variant="contained"
            disabled={!canPublish}
            onClick={() => onAction("publish")}
          >
            Опубликовать
          </Button>
        )}
        {canEdit && (
          <Button size="small" variant="outlined" onClick={onEdit}>
            {version.publishedAt ? "Править через копию" : "Параметры"}
          </Button>
        )}
        <PrintGCodeButton versionId={version.id} fileName={version.fileName} />
        {canEdit && (
          <>
            {version.retiredAt && hasNoActiveVersion && (
              <Button size="small" onClick={() => onAction("reactivate")}>
                Включить версию
              </Button>
            )}
            {active ? (
              <Button size="small" color="warning" onClick={() => onAction("retire")}>
                Отключить версию
              </Button>
            ) : (
              <Button size="small" color="error" onClick={() => onAction("delete")}>
                {version.publishedAt ? "Удалить версию" : "Удалить черновик"}
              </Button>
            )}
          </>
        )}
      </Stack>
    </Stack>
  );
}
