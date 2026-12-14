import type {PrintRunDto} from "@/api/types.gen";

export function printRunLabel(run: Pick<PrintRunDto, "plateName" | "plateVersionNumber">) {
  const name = run.plateName || "Ручной прогон";
  return run.plateVersionNumber == null ? name : `${name} · версия ${run.plateVersionNumber}`;
}
