import type {PrintPartQuantityDto} from "@/api/types.gen";

export function validPrintPartQuantities(value: PrintPartQuantityDto[]): true | string {
  if (!value.length) return "Добавьте хотя бы одну деталь";
  if (
    value.some(
      (part) =>
        !part.partId ||
        !Number.isInteger(part.quantity) ||
        part.quantity < 1 ||
        part.quantity > 2147483647,
    )
  )
    return "Проверьте детали и количества в строках";
  if (new Set(value.map((part) => part.partId)).size !== value.length)
    return "Добавьте каждую деталь один раз";
  return true;
}

export function toPrintPartQuantities(value: PrintPartQuantityDto[]) {
  return value.map(({partId, quantity}) => ({partId, quantity}));
}
