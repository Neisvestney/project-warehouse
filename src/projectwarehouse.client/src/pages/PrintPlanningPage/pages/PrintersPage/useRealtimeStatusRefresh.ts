import {useRef} from "react";
import {useQueryClient, type QueryKey} from "@tanstack/react-query";
import {useEntityWatchMany} from "@/hooks/useEntityWatch";
import {useRealtimeEvent} from "@/hooks/useRealtimeEvent";

export function useRealtimeStatusRefresh(
  entityType: "printer" | "warehouseGateway",
  ids: readonly string[],
  queryKey: QueryKey,
) {
  const queryClient = useQueryClient();
  const queued = useRef(false);
  const refresh = () => {
    if (queued.current) return;
    queued.current = true;
    queueMicrotask(() => {
      queued.current = false;
      // TanStack reuses an in-flight initial request even when invalidation asks for a fresh read.
      void queryClient
        .cancelQueries({
          queryKey,
          type: "active",
          fetchStatus: "fetching",
          predicate: (query) => query.state.data === undefined,
        })
        .then(() => queryClient.invalidateQueries({queryKey}));
    });
  };
  const subscription = useEntityWatchMany(entityType, ids, refresh);
  useRealtimeEvent("entityChanged", (_event, payload) => {
    if (payload.entityType === entityType && ids.includes(payload.entityId)) refresh();
  });
  return subscription;
}
