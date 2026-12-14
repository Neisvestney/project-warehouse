import {useState} from "react";
import {Alert, Button, DialogActions, DialogContent, Stack, Typography} from "@mui/material";
import AddIcon from "@mui/icons-material/Add";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {Controller, useForm} from "react-hook-form";
import {
  printProductRecipesDeleteMutation,
  printProductRecipesGetAllOptions,
  printProductRecipesGetByIdOptions,
  printProductRecipesSaveMutation,
} from "@/api/@tanstack/react-query.gen";
import type {PrintPartQuantityDto, PrintProductRecipeDto} from "@/api/types.gen";
import CatalogItemsSelect from "@/components/CatalogItemsSelect";
import ConfirmDialog from "@/components/ConfirmDialog";
import FiltersBar from "@/components/FiltersBar";
import SearchWithItemsInput from "@/components/catalog/SearchWithItemsInput";
import {PHYSICAL_CATALOG_ITEMS} from "@/features/catalog";
import PrintFormDialog from "@/features/printPlanning/PrintFormDialog";
import PrintList from "@/features/printPlanning/PrintList";
import PrintPartQuantities from "@/features/printPlanning/PrintPartQuantities";
import {
  toPrintPartQuantities,
  validPrintPartQuantities,
} from "@/features/printPlanning/partQuantities";
import {usePaginatedParams} from "@/hooks/usePaginatedParams";
import {useHasPermission} from "@/hooks/usePermission";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";
import {useSyncedWithQueryState} from "@/hooks/useSyncedWithQueryState";
import {extractErrorMessage, isNotFoundError} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";

type RecipeTarget = {recipe: PrintProductRecipeDto | null};

export default function PrintRecipesTab({canEdit}: {canEdit: boolean}) {
  const canChooseCatalogItem = useHasPermission("catalog.view");
  const [target, setTarget] = useState<RecipeTarget | null>(null);
  const [deleteTarget, setDeleteTarget] = useState<PrintProductRecipeDto | null>(null);
  const [resetCount, setResetCount] = useState(0);
  const [search, setSearch] = useSyncedWithQueryState(
    "recipesSearch",
    (value) => value ?? "",
    (value) => value || null,
  );
  const [itemIds, setItemIds] = useSyncedWithQueryState(
    "recipesItem",
    (value) => value?.split(",").filter(Boolean) ?? [],
    (value) => value.join(",") || null,
  );
  const activeItemIds = canChooseCatalogItem && itemIds.length > 0 ? itemIds : undefined;
  const searchString = search.trim().slice(0, 200);
  const hasFilters = !!searchString || !!activeItemIds;
  const pagination = usePaginatedParams(
    {},
    [],
    {searchString: searchString || undefined, catalogItemIds: activeItemIds},
    [searchString, activeItemIds],
    {pageParam: "recipesPage", pageSizeParam: "recipesPageSize"},
  );
  const query = useQuery({
    ...printProductRecipesGetAllOptions({query: pagination.fetchParams}),
    meta: {suppressGlobalError: true},
  });
  const queryClient = useQueryClient();
  function invalidateComposition(id: string) {
    void queryClient.invalidateQueries({queryKey: byOperation("printProductRecipesGetAll")});
    void queryClient.invalidateQueries({
      queryKey: byOperation("printProductRecipesGetById", {path: {id}}),
    });
    void queryClient.invalidateQueries({queryKey: byOperation("printOutputGetAssemblyOptions")});
    void queryClient.invalidateQueries({queryKey: byOperation("printDemandsGetEligible")});
    void queryClient.invalidateQueries({queryKey: byOperation("printDemandsGetPlan")});
    void queryClient.invalidateQueries({queryKey: byOperation("printSchedulesGet")});
  }
  const save = useMutation({
    ...printProductRecipesSaveMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: ({id}) => {
      setTarget(null);
      invalidateComposition(id);
    },
  });
  const remove = useMutation({
    ...printProductRecipesDeleteMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (_, {path: {id}}) => {
      setDeleteTarget(null);
      invalidateComposition(id);
    },
  });

  return (
    <>
      <FiltersBar
        activeCount={Number(hasFilters)}
        onReset={() => {
          setSearch("");
          setItemIds([]);
          setResetCount((count) => count + 1);
        }}
        actions={
          canEdit &&
          canChooseCatalogItem && (
            <Button
              variant="outlined"
              size="small"
              startIcon={<AddIcon />}
              onClick={() => setTarget({recipe: null})}
            >
              Задать состав товара
            </Button>
          )
        }
      >
        <SearchWithItemsInput
          key={resetCount}
          label="Товар"
          text={search}
          onTextChange={setSearch}
          itemIds={itemIds}
          onItemIdsChange={setItemIds}
          suggestItems={canChooseCatalogItem}
          sx={{minWidth: 200, flexGrow: 1}}
        />
      </FiltersBar>
      <PrintList
        query={query}
        {...pagination}
        empty={hasFilters ? "Составы товаров не найдены" : "Составы товаров пока не заданы"}
      >
        {(recipe) => (
          <Stack
            direction={{xs: "column", sm: "row"}}
            sx={{justifyContent: "space-between"}}
            spacing={1}
          >
            <Stack spacing={0.5} sx={{overflowWrap: "anywhere"}}>
              <Typography>{recipe.catalogItemName}</Typography>
              <Typography variant="body2" color="text.secondary">
                {recipe.components.map((part) => `${part.partName} × ${part.quantity}`).join(", ")}
              </Typography>
            </Stack>
            {canEdit && (
              <Stack direction="row" sx={{flexWrap: "wrap"}}>
                <Button onClick={() => setTarget({recipe})}>Изменить состав</Button>
                <Button
                  color="error"
                  onClick={() => {
                    remove.reset();
                    setDeleteTarget(recipe);
                  }}
                >
                  Удалить состав
                </Button>
              </Stack>
            )}
          </Stack>
        )}
      </PrintList>
      <ConfirmDialog
        open={deleteTarget !== null}
        title="Удалить состав товара?"
        confirmText="Удалить"
        confirmColor="error"
        isPending={remove.isPending}
        onClose={() => setDeleteTarget(null)}
        onConfirm={() => deleteTarget && remove.mutate({path: {id: deleteTarget.id}})}
      >
        <Stack spacing={1}>
          <Typography>
            Из библиотеки будет удалён состав товара «{deleteTarget?.catalogItemName}».
          </Typography>
          {remove.isError && <Alert severity="error">{extractErrorMessage(remove.error)}</Alert>}
        </Stack>
      </ConfirmDialog>
      <PrintFormDialog
        target={target}
        title="Состав товара"
        busy={save.isPending}
        onClose={() => setTarget(null)}
      >
        {({recipe}) => (
          <RecipeDialogContent
            recipe={recipe}
            busy={save.isPending}
            onClose={() => setTarget(null)}
            onSave={(id, components, onError) =>
              save.mutate(
                {path: {id}, body: {components: toPrintPartQuantities(components)}},
                {onError},
              )
            }
          />
        )}
      </PrintFormDialog>
    </>
  );
}

type DialogProps = {
  recipe: PrintProductRecipeDto | null;
  busy: boolean;
  onClose: () => void;
  onSave: (
    id: string,
    components: PrintPartQuantityDto[],
    onError: (error: unknown) => void,
  ) => void;
};

function RecipeDialogContent({recipe, busy, onClose, onSave}: DialogProps) {
  const [selected, setSelected] = useState<string | null>(recipe?.id ?? null);
  const query = useQuery({
    ...printProductRecipesGetByIdOptions({path: {id: selected ?? ""}}),
    enabled: !recipe && !!selected,
    retry: false,
    meta: {suppressGlobalError: true},
  });
  const initial = recipe ?? query.data;
  const isMissing = query.isError && isNotFoundError(query.error);
  const ready = selected !== null && (!!initial || isMissing);

  return (
    <RecipeForm
      key={`${selected ?? ""}:${ready}`}
      itemId={ready ? selected : null}
      initial={initial?.components ?? []}
      busy={busy}
      onClose={onClose}
      onSave={onSave}
      itemField={
        recipe ? (
          <Typography>{recipe.catalogItemName}</Typography>
        ) : (
          <>
            <CatalogItemsSelect
              label="Товар"
              types={PHYSICAL_CATALOG_ITEMS}
              value={selected}
              onChange={setSelected}
              disabled={busy}
              getOptionDisabled={(item) => item.isArchived}
            />
            {selected && query.isPending && (
              <Typography color="text.secondary">Загрузка состава…</Typography>
            )}
            {query.isLoadingError && !isMissing && (
              <Alert severity="error">Не удалось загрузить состав</Alert>
            )}
          </>
        )
      }
    />
  );
}

function RecipeForm({
  itemId,
  initial,
  busy,
  onClose,
  onSave,
  itemField,
}: Pick<DialogProps, "busy" | "onClose" | "onSave"> & {
  itemId: string | null;
  initial: PrintPartQuantityDto[];
  itemField: React.ReactNode;
}) {
  const form = useForm({defaultValues: {id: itemId ?? "", components: initial}});
  const {setApiError} = useRhfApiErrors(form);
  const message =
    form.formState.errors.id?.message ||
    form.formState.errors.root?.message ||
    form.formState.errors.components?.message;

  return (
    <form
      onSubmit={form.handleSubmit(({components}) => {
        if (itemId) onSave(itemId, components, setApiError);
      })}
    >
      <DialogContent>
        <Stack spacing={2} sx={{pt: 1}}>
          {itemField}
          {itemId && (
            <Controller
              control={form.control}
              name="components"
              rules={{validate: validPrintPartQuantities}}
              render={({field}) => (
                <PrintPartQuantities
                  value={field.value}
                  onChange={field.onChange}
                  disabled={busy}
                />
              )}
            />
          )}
          {message && <Alert severity="error">{message}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={busy}>
          Отмена
        </Button>
        <Button type="submit" variant="contained" loading={busy} disabled={!itemId}>
          Сохранить
        </Button>
      </DialogActions>
    </form>
  );
}
