import {useQuery} from "@tanstack/react-query";
import {warehousesGetByIdForPrintOptions} from "@/api/@tanstack/react-query.gen";
import {parseEntityBarcode} from "@/utils/barcodeUtils";
import type {SelectedNode} from "./nodePathUtils";

type StorageNodeScan = {node: SelectedNode; error?: never} | {node?: never; error: string};

export function useStorageNodeBarcode(warehouseId: string, enabled: boolean) {
  const {
    data: nodes,
    isError,
    refetch,
  } = useQuery({
    ...warehousesGetByIdForPrintOptions({path: {id: warehouseId}}),
    enabled,
    meta: {suppressGlobalError: true},
  });

  return (barcode: string): StorageNodeScan => {
    const parsed = parseEntityBarcode(barcode);
    if (!parsed) return {error: `Неизвестный штрих-код: ${barcode.trim()}`};
    if (parsed.entity !== "storagePlaceNode") {
      return {error: "Этот штрих-код не относится к ячейке хранения"};
    }

    if (!nodes) {
      if (isError) {
        void refetch();
        return {error: "Не удалось загрузить ячейки склада, повторите сканирование"};
      }
      return {error: "Ячейки склада ещё загружаются, повторите сканирование"};
    }

    const found = nodes.find((node) => node.id === parsed.id);
    if (!found) return {error: `Ячейка не найдена: ${parsed.id}`};
    return {node: {nodeId: found.id, nodePath: found.name}};
  };
}
