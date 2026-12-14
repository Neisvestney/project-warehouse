import {useState} from "react";
import {Alert, Button, Chip, Link, Paper, Stack, Tab, Tabs, Typography} from "@mui/material";
import AddIcon from "@mui/icons-material/Add";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {Link as RouterLink, useNavigate} from "react-router";
import {
  printPartsCreateMutation,
  printPartsDeleteMutation,
  printPartsGetAllOptions,
  printPartsUpdateMutation,
  printPlatesCreateMutation,
  printPlatesDeleteMutation,
  printPlatesGetAllOptions,
} from "@/api/@tanstack/react-query.gen";
import type {PrintPartDto, PrintPlateDto} from "@/api/types.gen";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import ConfirmDialog from "@/components/ConfirmDialog";
import FiltersBar from "@/components/FiltersBar";
import PageGenericHeader from "@/components/PageGenericHeader";
import SearchInput from "@/components/SearchInput";
import PrintFormDialog from "@/features/printPlanning/PrintFormDialog";
import PrintList from "@/features/printPlanning/PrintList";
import {printPlanningManage} from "@/features/printPlanning/permissions";
import {useHasPermission} from "@/hooks/usePermission";
import {usePaginatedParams} from "@/hooks/usePaginatedParams";
import {useSyncedWithQueryState} from "@/hooks/useSyncedWithQueryState";
import {extractErrorMessage} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";
import PrintNameForm from "./PrintNameForm";
import PrintRecipesTab from "./PrintRecipesTab";

type LibraryTab = "plates" | "parts" | "recipes";

export default function PrintLibraryPage() {
  const [tab, setTab] = useSyncedWithQueryState<LibraryTab>(
    "tab",
    (value) => (value === "parts" || value === "recipes" ? value : "plates"),
    (value) => (value === "plates" ? null : value),
  );
  const canEdit = useHasPermission(printPlanningManage);

  return (
    <Stack spacing={2}>
      <AppBreadcrumbs path={[{name: "3D-печать", link: "/print-planning"}, {name: "Библиотека"}]} />
      <PageGenericHeader title="Библиотека печати" />
      <Paper>
        <Tabs
          value={tab}
          onChange={(_, selected: LibraryTab) => setTab(selected)}
          variant="scrollable"
          scrollButtons="auto"
          aria-label="Разделы библиотеки печати"
        >
          <Tab value="plates" label="Нарезки" />
          <Tab value="parts" label="Детали" />
          <Tab value="recipes" label="Состав товаров" />
        </Tabs>
      </Paper>
      {tab === "plates" && <PlatesTab canEdit={canEdit} />}
      {tab === "parts" && <PartsTab canEdit={canEdit} />}
      {tab === "recipes" && <PrintRecipesTab canEdit={canEdit} />}
    </Stack>
  );
}

function PlatesTab({canEdit}: {canEdit: boolean}) {
  const [createOpen, setCreateOpen] = useState(false);
  const [deleteTarget, setDeleteTarget] = useState<PrintPlateDto | null>(null);
  const [search, setSearch] = useSyncedWithQueryState(
    "platesSearch",
    (value) => value ?? "",
    (value) => value || null,
  );
  const pagination = usePaginatedParams(
    {search: search || undefined},
    [search],
    undefined,
    undefined,
    {
      pageParam: "platesPage",
      pageSizeParam: "platesPageSize",
    },
  );
  const query = useQuery({
    ...printPlatesGetAllOptions({query: pagination.fetchParams}),
    meta: {suppressGlobalError: true},
  });
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const create = useMutation({
    ...printPlatesCreateMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: ({id}) => {
      setCreateOpen(false);
      void queryClient.invalidateQueries({queryKey: byOperation("printPlatesGetAll")});
      void navigate(`/print-planning/library/plates/${id}`);
    },
  });
  const remove = useMutation({
    ...printPlatesDeleteMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (_, {path}) => {
      setDeleteTarget(null);
      void queryClient.invalidateQueries({queryKey: byOperation("printPlatesGetAll")});
      void queryClient.invalidateQueries({queryKey: byOperation("printPlatesGetById", {path})});
      void queryClient.invalidateQueries({queryKey: byOperation("printPlatesGetVersions", {path})});
    },
  });

  return (
    <>
      <FiltersBar
        activeCount={search ? 1 : 0}
        onReset={() => setSearch("")}
        actions={
          canEdit && (
            <Button
              variant="outlined"
              size="small"
              startIcon={<AddIcon />}
              onClick={() => setCreateOpen(true)}
            >
              Создать нарезку
            </Button>
          )
        }
      >
        <SearchInput
          label="Нарезка"
          value={search}
          onChange={(value) => setSearch(value.slice(0, 200))}
          sx={{minWidth: 200, flexGrow: 1}}
        />
      </FiltersBar>
      <PrintList
        query={query}
        {...pagination}
        empty={search ? "Нарезки не найдены" : "Нарезок пока нет"}
      >
        {(plate) => (
          <Stack
            direction="row"
            spacing={1}
            sx={{justifyContent: "space-between", alignItems: "center"}}
          >
            <Stack
              direction="row"
              spacing={1}
              useFlexGap
              sx={{alignItems: "center", flexWrap: "wrap", minWidth: 0}}
            >
              <Link
                component={RouterLink}
                to={`/print-planning/library/plates/${plate.id}`}
                underline="hover"
                sx={{overflowWrap: "anywhere"}}
              >
                {plate.name}
              </Link>
              {plate.isDisabled && <Chip label="Отключена" size="small" variant="outlined" />}
            </Stack>
            {canEdit && (
              <Button
                size="small"
                color="error"
                onClick={() => {
                  remove.reset();
                  setDeleteTarget(plate);
                }}
              >
                Удалить
              </Button>
            )}
          </Stack>
        )}
      </PrintList>
      <ConfirmDialog
        open={deleteTarget !== null}
        title="Удалить нарезку?"
        confirmText="Удалить"
        confirmColor="error"
        isPending={remove.isPending}
        onClose={() => setDeleteTarget(null)}
        onConfirm={() => deleteTarget && remove.mutate({path: {id: deleteTarget.id}})}
      >
        <Stack spacing={1}>
          <Typography>Нарезка «{deleteTarget?.name}» будет удалена из библиотеки.</Typography>
          {remove.isError && <Alert severity="error">{extractErrorMessage(remove.error)}</Alert>}
        </Stack>
      </ConfirmDialog>
      <PrintFormDialog
        target={createOpen ? true : null}
        title="Новая нарезка"
        busy={create.isPending}
        onClose={() => setCreateOpen(false)}
      >
        {() => (
          <PrintNameForm
            initialName=""
            pending={create.isPending}
            onClose={() => setCreateOpen(false)}
            onSave={(name, onError) => create.mutate({body: {name}}, {onError})}
          />
        )}
      </PrintFormDialog>
    </>
  );
}

function PartsTab({canEdit}: {canEdit: boolean}) {
  const [target, setTarget] = useState<{part: PrintPartDto | null} | null>(null);
  const [deleteTarget, setDeleteTarget] = useState<PrintPartDto | null>(null);
  const [search, setSearch] = useSyncedWithQueryState(
    "partsSearch",
    (value) => value ?? "",
    (value) => value || null,
  );
  const pagination = usePaginatedParams(
    {search: search || undefined},
    [search],
    undefined,
    undefined,
    {
      pageParam: "partsPage",
      pageSizeParam: "partsPageSize",
    },
  );
  const query = useQuery({
    ...printPartsGetAllOptions({query: pagination.fetchParams}),
    meta: {suppressGlobalError: true},
  });
  const queryClient = useQueryClient();
  function onSaved() {
    setTarget(null);
    for (const operation of [
      "printPartsGetAll",
      "printProductRecipesGetAll",
      "printProductRecipesGetById",
      "printPlatesGetVersions",
      "printRunsGetAll",
      "printRunsGetById",
      "printRunsGetVersionOptions",
    ] as const) {
      void queryClient.invalidateQueries({queryKey: byOperation(operation)});
    }
  }
  const create = useMutation({
    ...printPartsCreateMutation(),
    onSuccess: onSaved,
    meta: {suppressGlobalError: true},
  });
  const update = useMutation({
    ...printPartsUpdateMutation(),
    onSuccess: onSaved,
    meta: {suppressGlobalError: true},
  });
  const remove = useMutation({
    ...printPartsDeleteMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      setDeleteTarget(null);
      void queryClient.invalidateQueries({queryKey: byOperation("printPartsGetAll")});
      void queryClient.invalidateQueries({queryKey: byOperation("printOutputGetParts")});
    },
  });
  const pending = create.isPending || update.isPending;

  return (
    <>
      <FiltersBar
        activeCount={search ? 1 : 0}
        onReset={() => setSearch("")}
        actions={
          canEdit && (
            <Button
              variant="outlined"
              size="small"
              startIcon={<AddIcon />}
              onClick={() => setTarget({part: null})}
            >
              Добавить деталь
            </Button>
          )
        }
      >
        <SearchInput
          label="Деталь"
          value={search}
          onChange={(value) => setSearch(value.slice(0, 200))}
          sx={{minWidth: 200, flexGrow: 1}}
        />
      </FiltersBar>
      <PrintList
        query={query}
        {...pagination}
        empty={search ? "Детали не найдены" : "Деталей пока нет"}
      >
        {(part) => (
          <Stack
            direction={{xs: "column", sm: "row"}}
            spacing={1}
            sx={{justifyContent: "space-between", alignItems: {sm: "center"}}}
          >
            <Typography sx={{overflowWrap: "anywhere"}}>{part.name}</Typography>
            {canEdit && (
              <Stack direction="row" sx={{flexWrap: "wrap"}}>
                <Button size="small" onClick={() => setTarget({part})}>
                  Переименовать
                </Button>
                <Button
                  size="small"
                  color="error"
                  onClick={() => {
                    remove.reset();
                    setDeleteTarget(part);
                  }}
                >
                  Удалить
                </Button>
              </Stack>
            )}
          </Stack>
        )}
      </PrintList>
      <ConfirmDialog
        open={deleteTarget !== null}
        title="Удалить деталь?"
        confirmText="Удалить"
        confirmColor="error"
        isPending={remove.isPending}
        onClose={() => setDeleteTarget(null)}
        onConfirm={() => deleteTarget && remove.mutate({path: {id: deleteTarget.id}})}
      >
        <Stack spacing={1}>
          <Typography>Деталь «{deleteTarget?.name}» будет удалена из библиотеки.</Typography>
          {remove.isError && <Alert severity="error">{extractErrorMessage(remove.error)}</Alert>}
        </Stack>
      </ConfirmDialog>
      <PrintFormDialog
        target={target}
        title={target?.part ? "Переименовать деталь" : "Новая деталь"}
        busy={pending}
        onClose={() => setTarget(null)}
      >
        {({part}) => (
          <PrintNameForm
            initialName={part?.name ?? ""}
            pending={pending}
            onClose={() => setTarget(null)}
            onSave={(name, onError) => {
              if (part) update.mutate({path: {id: part.id}, body: {name}}, {onError});
              else create.mutate({body: {name}}, {onError});
            }}
          />
        )}
      </PrintFormDialog>
    </>
  );
}
