import {Alert, Button, DialogActions, DialogContent, Stack} from "@mui/material";
import {useForm} from "react-hook-form";
import {FormTextField} from "@/components/form/FormTextField";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";

type Props = {
  initialName: string;
  pending: boolean;
  onClose: () => void;
  onSave: (name: string, onError: (error: unknown) => void) => void;
};

export default function PrintNameForm({initialName, pending, onClose, onSave}: Props) {
  const form = useForm({defaultValues: {name: initialName}});
  const {setApiError} = useRhfApiErrors(form);
  const rootError = form.formState.errors.root?.message;

  return (
    <form onSubmit={form.handleSubmit(({name}) => onSave(name.trim(), setApiError))}>
      <DialogContent>
        <Stack spacing={2} sx={{pt: 1}}>
          <FormTextField
            control={form.control}
            name="name"
            label="Название"
            autoFocus
            fullWidth
            disabled={pending}
            rules={{validate: (value) => !!value.trim() || "Укажите название", maxLength: 200}}
            slotProps={{htmlInput: {maxLength: 200}}}
          />
          {rootError && <Alert severity="error">{rootError}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={pending}>
          Отмена
        </Button>
        <Button type="submit" variant="contained" loading={pending}>
          Сохранить
        </Button>
      </DialogActions>
    </form>
  );
}
