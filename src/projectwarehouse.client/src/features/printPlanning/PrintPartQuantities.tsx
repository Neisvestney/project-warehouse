import {useState} from "react";
import {Autocomplete, Button, IconButton, Stack, TextField} from "@mui/material";
import AddIcon from "@mui/icons-material/Add";
import CloseIcon from "@mui/icons-material/Close";
import {useQuery} from "@tanstack/react-query";
import {printPartsGetAllOptions} from "@/api/@tanstack/react-query.gen";
import type {PrintPartDto, PrintPartQuantityDto} from "@/api/types.gen";
import {useDebounce} from "@/hooks/useDebounce";

type Props = {
  value: PrintPartQuantityDto[];
  onChange: (value: PrintPartQuantityDto[]) => void;
  disabled?: boolean;
};

export default function PrintPartQuantities({value, onChange, disabled}: Props) {
  const [keys, setKeys] = useState(() => value.map(() => crypto.randomUUID()));

  function update(index: number, patch: Partial<PrintPartQuantityDto>) {
    onChange(value.map((part, position) => (position === index ? {...part, ...patch} : part)));
  }

  function remove(index: number) {
    setKeys(keys.filter((_, position) => position !== index));
    onChange(value.filter((_, position) => position !== index));
  }

  return (
    <Stack spacing={1}>
      {value.map((part, index) => (
        <Stack
          key={keys[index]}
          direction={{xs: "column", sm: "row"}}
          sx={{alignItems: {xs: "stretch", sm: "center"}}}
          spacing={1}
        >
          <PartSelect
            value={part.partId ? {id: part.partId, name: part.partName} : null}
            disabled={disabled}
            onChange={(option) =>
              update(index, {partId: option?.id ?? "", partName: option?.name ?? ""})
            }
          />
          <Stack direction="row" sx={{alignItems: "center"}} spacing={1}>
            <TextField
              type="number"
              size="small"
              label="Количество"
              value={part.quantity || ""}
              onChange={(event) => update(index, {quantity: Number(event.target.value)})}
              disabled={disabled}
              sx={{width: 125}}
              slotProps={{htmlInput: {min: 1, step: 1}}}
            />
            <IconButton
              aria-label={part.partName ? `Убрать деталь ${part.partName}` : "Убрать строку"}
              onClick={() => remove(index)}
              disabled={disabled}
            >
              <CloseIcon fontSize="small" />
            </IconButton>
          </Stack>
        </Stack>
      ))}
      <Button
        sx={{alignSelf: "flex-start"}}
        startIcon={<AddIcon />}
        disabled={disabled || value.length >= 200}
        onClick={() => {
          setKeys([...keys, crypto.randomUUID()]);
          onChange([...value, {partId: "", partName: "", quantity: 1}]);
        }}
      >
        Добавить деталь
      </Button>
    </Stack>
  );
}

function PartSelect({
  value,
  onChange,
  disabled,
}: {
  value: PrintPartDto | null;
  onChange: (value: PrintPartDto | null) => void;
  disabled?: boolean;
}) {
  const [search, setSearch] = useState("");
  const debounced = useDebounce(search);
  const query = useQuery(printPartsGetAllOptions({query: {search: debounced || undefined}}));
  const options = query.data?.items ?? [];
  return (
    <Autocomplete
      fullWidth
      size="small"
      disabled={disabled}
      value={value}
      options={
        value && !options.some((part) => part.id === value.id) ? [value, ...options] : options
      }
      filterOptions={(options) => options}
      loading={query.isFetching}
      getOptionLabel={(item) => item.name}
      getOptionKey={(item) => item.id}
      isOptionEqualToValue={(item, selected) => item.id === selected.id}
      onChange={(_, selected) => onChange(selected)}
      onInputChange={(_, text, reason) => {
        if (reason === "input" || reason === "clear") setSearch(text.slice(0, 200));
      }}
      noOptionsText="Детали не найдены"
      loadingText="Поиск деталей…"
      renderInput={(params) => <TextField {...params} label="Деталь" />}
    />
  );
}
