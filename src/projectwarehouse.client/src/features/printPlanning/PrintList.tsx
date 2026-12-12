import {Alert, Box, Skeleton, Stack, Typography} from "@mui/material";
import type {UseQueryResult} from "@tanstack/react-query";
import type {ReactNode} from "react";
import DataTableContainer from "@/components/DataTableContainer";

type Props<T> = {
  query: UseQueryResult<{total: number; items: T[]}, unknown>;
  page: number;
  pageSize: number;
  setPage: (value: number) => void;
  setPageSize: (value: number) => void;
  empty: string;
  children: (item: T) => ReactNode;
};

export default function PrintList<T extends {id: string}>({
  query,
  page,
  pageSize,
  setPage,
  setPageSize,
  empty,
  children,
}: Props<T>) {
  if (query.isLoadingError) {
    return <Alert severity="error">Не удалось загрузить список</Alert>;
  }

  return (
    <DataTableContainer
      isFetching={query.isFetching}
      count={query.data?.total ?? 0}
      page={page}
      onPageChange={setPage}
      rowsPerPage={pageSize}
      onRowsPerPageChange={setPageSize}
    >
      {query.isPending ? (
        <Stack spacing={1} sx={{p: 2}}>
          <Skeleton height={36} />
          <Skeleton height={36} />
          <Skeleton height={36} />
        </Stack>
      ) : query.data?.items.length ? (
        <Stack component="ul" sx={{listStyle: "none", m: 0, p: 0}}>
          {query.data.items.map((item) => (
            <Box
              component="li"
              key={item.id}
              sx={{p: 2, borderBottom: "1px solid", borderColor: "divider"}}
            >
              {children(item)}
            </Box>
          ))}
        </Stack>
      ) : (
        <Typography component="p" color="text.secondary" align="center" sx={{p: 3}}>
          {empty}
        </Typography>
      )}
    </DataTableContainer>
  );
}
