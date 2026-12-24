import {useId} from "react";
import {
  Alert,
  Button,
  CircularProgress,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  IconButton,
  MenuItem,
  Paper,
  Stack,
  Table,
  TableBody,
  TableCell,
  TableContainer,
  TableHead,
  TableRow,
  Typography,
  useMediaQuery,
} from "@mui/material";
import type {Theme} from "@mui/material/styles";
import DeleteIcon from "@mui/icons-material/Delete";
import {useMutation} from "@tanstack/react-query";
import {useFieldArray, useForm} from "react-hook-form";
import {marketplacesCreateCatalogItemsMutation} from "@/api/@tanstack/react-query.gen";
import type {CatalogItemType, MarketplaceCardDto} from "@/api/types.gen";
import {FormTextField} from "@/components/form/FormTextField";
import {CATALOG_ITEM_TYPE_CONFIG} from "@/features/catalog";
import {useBackClosable} from "@/hooks/useBackClosable";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";

const ITEM_TYPES: CatalogItemType[] = ["standard", "unit", "bundle", "variation"];

type ItemDraft = {
  cardId: string;
  type: CatalogItemType;
  name: string;
  article: string;
  barcode: string;
};

type FormValues = {items: ItemDraft[]};

interface CreateCardItemsDialogProps {
  cards: MarketplaceCardDto[] | null;
  accountId: string;
  onClose: () => void;
  onCreated: () => void;
}

export default function CreateCardItemsDialog({
  cards,
  accountId,
  onClose,
  onCreated,
}: CreateCardItemsDialogProps) {
  const [shownCards, releaseShownCards] = useRetainedValue(cards);
  const mutation = useMutation({
    ...marketplacesCreateCatalogItemsMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      onCreated();
      onClose();
    },
  });
  const isPending = mutation.isPending;
  const titleId = useId();
  useBackClosable(cards !== null, onClose, {blockBack: isPending});

  return (
    <Dialog
      open={cards !== null}
      onClose={isPending ? undefined : onClose}
      aria-labelledby={titleId}
      maxWidth="lg"
      fullWidth
      slotProps={{
        transition: {onExited: releaseShownCards},
        paper: {sx: {pointerEvents: cards ? undefined : "none"}},
      }}
    >
      <DialogTitle id={titleId}>Создать позиции каталога</DialogTitle>
      {shownCards && (
        <CreateCardItemsContent
          cards={shownCards}
          isPending={isPending}
          onClose={onClose}
          onSubmit={(items) =>
            mutation.mutateAsync({
              path: {id: accountId},
              body: {items: items.map((item) => ({...item, barcode: item.barcode || null}))},
            })
          }
        />
      )}
    </Dialog>
  );
}

function distinctBarcodes(card: MarketplaceCardDto) {
  return [...new Set(card.barcodes.filter((barcode) => barcode.trim() !== ""))];
}

function required(value: unknown) {
  return (typeof value === "string" && value.trim().length > 0) || "Обязательное поле";
}

function CreateCardItemsContent({
  cards,
  isPending,
  onClose,
  onSubmit,
}: {
  cards: MarketplaceCardDto[];
  isPending: boolean;
  onClose: () => void;
  onSubmit: (items: ItemDraft[]) => Promise<unknown>;
}) {
  const isNarrow = useMediaQuery((theme: Theme) => theme.breakpoints.down("sm"));
  const formId = useId();
  const sources = new Map(cards.map((card) => [card.id, {card, barcodes: distinctBarcodes(card)}]));
  const form = useForm<FormValues>({
    defaultValues: {
      items: [...sources.values()].map(({card, barcodes}) => ({
        cardId: card.id,
        type: "standard",
        name: card.name,
        article: card.offerId,
        barcode: barcodes.length === 1 ? barcodes[0] : "",
      })),
    },
  });
  const {control, formState, handleSubmit, clearErrors} = form;
  const {fields, remove} = useFieldArray({control, name: "items"});
  const {setApiError} = useRhfApiErrors(form);
  const submit = handleSubmit(async ({items}) => {
    if (isPending || items.length === 0) return;
    try {
      await onSubmit(items);
    } catch (error) {
      setApiError(error);
    }
  });

  const rows = fields.map((field, index) => {
    const source = sources.get(field.cardId);
    if (!source) return null;

    const {card, barcodes} = source;
    const rowErrors = formState.errors.items?.[index];
    const rowError = rowErrors?.cardId?.message ?? rowErrors?.message;
    const cardInfo = (
      <Stack spacing={0.25} sx={{overflowWrap: "anywhere"}}>
        <Typography variant="body2">{card.name}</Typography>
        <Typography variant="caption" color="text.secondary">
          {card.offerId}
        </Typography>
        {rowError && (
          <Typography variant="caption" color="error" role="alert">
            {rowError}
          </Typography>
        )}
      </Stack>
    );

    const nameField = (
      <FormTextField
        control={control}
        name={`items.${index}.name`}
        label={isNarrow ? "Название" : undefined}
        slotProps={{htmlInput: {"aria-label": `Название, ${card.offerId}`}}}
        size="small"
        fullWidth
        rules={{validate: required}}
        disabled={isPending}
        required
      />
    );
    const articleField = (
      <FormTextField
        control={control}
        name={`items.${index}.article`}
        label={isNarrow ? "Артикул" : undefined}
        slotProps={{htmlInput: {"aria-label": `Артикул, ${card.offerId}`}}}
        size="small"
        fullWidth
        rules={{validate: required}}
        disabled={isPending}
        required
      />
    );
    const typeField = (
      <FormTextField
        control={control}
        name={`items.${index}.type`}
        label={isNarrow ? "Тип" : undefined}
        slotProps={{select: {SelectDisplayProps: {"aria-label": `Тип, ${card.offerId}`}}}}
        size="small"
        fullWidth
        disabled={isPending}
        select
      >
        {ITEM_TYPES.map((type) => (
          <MenuItem key={type} value={type}>
            {CATALOG_ITEM_TYPE_CONFIG[type].label}
          </MenuItem>
        ))}
      </FormTextField>
    );
    const barcodeField = (
      <FormTextField
        control={control}
        name={`items.${index}.barcode`}
        label={isNarrow ? "Штрихкод" : undefined}
        slotProps={{
          inputLabel: {shrink: true},
          select: {
            displayEmpty: true,
            SelectDisplayProps: {"aria-label": `Штрихкод, ${card.offerId}`},
          },
        }}
        size="small"
        fullWidth
        disabled={isPending || barcodes.length === 0}
        select
      >
        <MenuItem value="">Без штрихкода</MenuItem>
        {barcodes.map((barcode) => (
          <MenuItem key={barcode} value={barcode}>
            {barcode}
          </MenuItem>
        ))}
      </FormTextField>
    );
    const removeButton = (
      <IconButton
        aria-label={`Убрать карточку ${card.offerId}`}
        size="small"
        onClick={() => remove(index)}
        disabled={isPending}
      >
        <DeleteIcon fontSize="small" />
      </IconButton>
    );

    if (isNarrow) {
      return (
        <Paper key={field.id} variant="outlined" sx={{p: 1.5}}>
          <Stack spacing={1.5}>
            <Stack
              direction="row"
              spacing={1}
              sx={{alignItems: "start", justifyContent: "space-between"}}
            >
              {cardInfo}
              {removeButton}
            </Stack>
            {nameField}
            {articleField}
            {typeField}
            {barcodeField}
          </Stack>
        </Paper>
      );
    }

    return (
      <TableRow key={field.id}>
        <TableCell component="th" scope="row">
          {cardInfo}
        </TableCell>
        <TableCell>{nameField}</TableCell>
        <TableCell>{articleField}</TableCell>
        <TableCell>{typeField}</TableCell>
        <TableCell>{barcodeField}</TableCell>
        <TableCell align="right">{removeButton}</TableCell>
      </TableRow>
    );
  });

  const error = formState.errors.root?.message ?? formState.errors.items?.message;

  return (
    <>
      <DialogContent>
        <Stack
          component="form"
          id={formId}
          noValidate
          onSubmit={(event) => {
            clearErrors();
            void submit(event);
          }}
          spacing={2}
          sx={{pt: 1}}
        >
          {error && <Alert severity="error">{error}</Alert>}
          {fields.length === 0 ? (
            <Typography color="text.secondary">Карточки для создания не выбраны.</Typography>
          ) : isNarrow ? (
            <Stack spacing={1}>{rows}</Stack>
          ) : (
            <TableContainer>
              <Table size="small" sx={{minWidth: 820, "& td, & th": {verticalAlign: "top"}}}>
                <TableHead>
                  <TableRow>
                    <TableCell sx={{width: "24%"}}>Карточка маркетплейса</TableCell>
                    <TableCell sx={{width: "25%"}}>Название</TableCell>
                    <TableCell sx={{width: "16%"}}>Артикул</TableCell>
                    <TableCell sx={{width: "14%"}}>Тип</TableCell>
                    <TableCell sx={{width: "21%"}}>Штрихкод</TableCell>
                    <TableCell aria-label="Действия" />
                  </TableRow>
                </TableHead>
                <TableBody>{rows}</TableBody>
              </Table>
            </TableContainer>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={isPending}>
          Отмена
        </Button>
        <Button
          type="submit"
          form={formId}
          variant="contained"
          disabled={isPending || fields.length === 0}
        >
          {isPending ? <CircularProgress size={20} color="inherit" /> : "Создать"}
        </Button>
      </DialogActions>
    </>
  );
}
