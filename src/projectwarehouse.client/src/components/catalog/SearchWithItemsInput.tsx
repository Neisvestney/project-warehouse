import {useState} from "react";
import {
  Autocomplete,
  Box,
  Chip,
  InputAdornment,
  TextField,
  Typography,
  type SxProps,
  type Theme,
} from "@mui/material";
import SearchIcon from "@mui/icons-material/Search";
import {useQuery} from "@tanstack/react-query";
import {catalogGetForSelectOptions} from "@/api/@tanstack/react-query.gen";
import type {CatalogItemSelectDto} from "@/api/types.gen";
import {useCatalogItemsByIds} from "@/hooks/useCatalogItemsByIds";
import {useDebounce} from "@/hooks/useDebounce";
import {useDebouncedLocalState} from "@/hooks/useDebouncedLocalState";
import {CatalogItemOptionContent} from "@/components/CatalogItemsSelect";

interface TextOption {
  kind: "text";
}

interface ExtraChip {
  id: string;
  label: string;
}

interface ExtraOption extends ExtraChip {
  kind: "extra";
}

type Option = TextOption | CatalogItemSelectDto | ExtraOption;

const TEXT_OPTION: TextOption = {kind: "text"};

const isTextOption = (option: Option | string): option is TextOption =>
  typeof option !== "string" && "kind" in option && option.kind === "text";

const isExtraOption = (option: Option): option is ExtraOption =>
  "kind" in option && option.kind === "extra";

interface SearchWithItemsInputProps {
  /** The committed search text; the field keeps what is being typed and reports it after a debounce. */
  text: string;
  onTextChange: (value: string) => void;
  itemIds: string[];
  onItemIdsChange: (ids: string[]) => void;
  extraChips?: ExtraChip[];
  onExtraChipsChange?: (ids: string[]) => void;
  suggestItems?: boolean;
  label?: string;
  sx?: SxProps<Theme>;
}

/**
 * Free-text search with catalog items as chips in the same field. The first suggestion always searches by
 * the typed text; picking a catalog item turns it into a chip and clears the text.
 */
function SearchWithItemsInput({
  text,
  onTextChange,
  itemIds,
  onItemIdsChange,
  extraChips = [],
  onExtraChipsChange,
  suggestItems = true,
  label = "Поиск",
  sx,
}: SearchWithItemsInputProps) {
  const [inputText, setInputText, commitText] = useDebouncedLocalState(text, onTextChange);
  const [open, setOpen] = useState(false);
  const debouncedText = useDebounce(inputText.trim(), 300);

  const searchQuery = useQuery({
    ...catalogGetForSelectOptions({query: {searchString: debouncedText}}),
    enabled: suggestItems && debouncedText.length > 0,
  });

  // a picked option is shown right away instead of waiting for the by-ids lookup to catch up
  const [picked, setPicked] = useState<Map<string, CatalogItemSelectDto>>(() => new Map());
  const visibleIds = suggestItems ? itemIds : [];
  const known = useCatalogItemsByIds(visibleIds);
  const selected: Option[] = [
    ...visibleIds.flatMap((id) => known.items.get(id) ?? picked.get(id) ?? []),
    ...extraChips.map((chip): ExtraOption => ({...chip, kind: "extra"})),
  ];

  const options: Option[] = inputText.trim()
    ? [TEXT_OPTION, ...(suggestItems ? (searchQuery.data ?? []) : [])]
    : [];

  return (
    <Autocomplete<Option, true, false, true>
      multiple
      freeSolo
      autoHighlight
      filterSelectedOptions
      sx={sx}
      open={open && options.length > 0}
      onOpen={() => setOpen(true)}
      onClose={() => setOpen(false)}
      options={options}
      value={selected}
      inputValue={inputText}
      onInputChange={(_, value, reason) => {
        // "reset" and "blur" would wipe or rewrite the text after a pick; the text changes only when typed or cleared
        if (reason === "input" || reason === "clear") setInputText(value);
      }}
      onChange={(_, __, reason, details) => {
        if (reason === "clear") {
          // committed together with the items, so the list reloads once instead of again after the debounce
          onItemIdsChange([]);
          if (extraChips.length) onExtraChipsChange?.([]);
          commitText("");
          return;
        }
        const option = details?.option;
        if (!option || typeof option === "string" || isTextOption(option)) return;
        if (isExtraOption(option)) {
          if (reason === "removeOption") {
            onExtraChipsChange?.(
              extraChips.filter((chip) => chip.id !== option.id).map((chip) => chip.id),
            );
          }
          return;
        }
        if (reason === "selectOption") {
          setPicked((prev) => new Map(prev).set(option.id, option));
          onItemIdsChange([...itemIds, option.id]);
          commitText("");
        } else if (reason === "removeOption") {
          onItemIdsChange(itemIds.filter((id) => id !== option.id));
        }
      }}
      getOptionLabel={(option) => {
        if (typeof option === "string") return option;
        if (isTextOption(option)) return inputText;
        return isExtraOption(option) ? option.label : option.fullName;
      }}
      getOptionKey={(option) =>
        typeof option === "string" ? option : isTextOption(option) ? "__text" : `item:${option.id}`
      }
      isOptionEqualToValue={(o, v) =>
        !isTextOption(o) &&
        typeof v !== "string" &&
        !isTextOption(v) &&
        isExtraOption(o) === isExtraOption(v) &&
        o.id === v.id
      }
      filterOptions={(x) => x}
      loading={searchQuery.isFetching}
      renderOption={({key, ...props}, option) => (
        <li key={key} {...props}>
          {isTextOption(option) ? (
            <Box sx={{display: "flex", alignItems: "center", gap: 1, minWidth: 0}}>
              <SearchIcon fontSize="small" sx={{color: "text.secondary"}} />
              <Typography variant="body2" noWrap>
                Искать «{inputText.trim()}»
              </Typography>
            </Box>
          ) : isExtraOption(option) ? null : (
            <CatalogItemOptionContent item={option} />
          )}
        </li>
      )}
      renderValue={(value, getItemProps) =>
        value.map((option, index) =>
          typeof option === "string" || isTextOption(option) ? null : (
            <Chip
              {...getItemProps({index})}
              key={isExtraOption(option) ? `extra:${option.id}` : `item:${option.id}`}
              label={isExtraOption(option) ? option.label : option.fullName}
              size="small"
              sx={{borderRadius: 1, maxWidth: 240}}
            />
          ),
        )
      }
      renderInput={(params) => (
        <TextField
          {...params}
          size="small"
          label={label}
          slotProps={{
            ...params.slotProps,
            input: {
              ...params.slotProps?.input,
              startAdornment: (
                <>
                  <InputAdornment position="start">
                    <SearchIcon />
                  </InputAdornment>
                  {params.slotProps?.input?.startAdornment}
                </>
              ),
            },
          }}
        />
      )}
    />
  );
}

export default SearchWithItemsInput;
