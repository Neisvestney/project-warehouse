import {useSyncedWithQueryState} from "@/hooks/useSyncedWithQueryState";
import {useEffect} from "react";
import {useQuery} from "@tanstack/react-query";
import {ordersGetSupplyOptions} from "@/api/@tanstack/react-query.gen";
import {isNotFoundError} from "@/utils/errorUtils";

export function useSelectedSupply(value: string | null, onChange?: (id: string | null) => void) {
  const query = useQuery({
    ...ordersGetSupplyOptions({path: {supplyId: value ?? ""}}),
    enabled: value !== null,
    meta: {suppressGlobalError: true, suppressGlobalNotFound: true},
  });
  const unknown = value !== null && isNotFoundError(query.error);
  useEffect(() => {
    if (unknown) onChange?.(null);
  }, [unknown, onChange]);
  return query;
}

/** Supply filter of the orders list, kept in the `supply` URL param so a table cell can set it too. */
export function useSupplyFilterState(): [string | null, (value: string | null) => void] {
  return useSyncedWithQueryState(
    "supply",
    (q) => (typeof q === "string" && q ? q : null),
    (v) => v,
  );
}
