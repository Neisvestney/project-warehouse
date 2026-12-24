import type {QueryClient, QueryKey} from "@tanstack/react-query";
import type {DocumentStageActorDto} from "@/api/types.gen";

const stages = [
  "createdAt",
  "confirmedAt",
  "assemblyStartedAt",
  "assembledAt",
  "shippedAt",
  "startedAt",
  "finishedAt",
  "canceledAt",
] as const;

export type DocumentStage = (typeof stages)[number];

export type DocumentStageData = Partial<Record<DocumentStage, string | null>> & {
  stageActors?: DocumentStageActorDto[] | null;
};

export function updateDocumentDetail<T extends DocumentStageData>(
  queryClient: QueryClient,
  queryKey: QueryKey,
  updated: T,
) {
  queryClient.setQueryData<T>(queryKey, (previous) => ({
    ...updated,
    stageActors:
      updated.stageActors ??
      previous?.stageActors?.filter(({stage}) =>
        stages.some((key) => key === stage && updated[key] && updated[key] === previous[key]),
      ),
  }));
  if (updated.stageActors == null) {
    void queryClient.invalidateQueries({queryKey});
  }
}
