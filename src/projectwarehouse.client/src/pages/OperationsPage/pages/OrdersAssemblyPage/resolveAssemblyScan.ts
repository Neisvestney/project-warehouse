import type {OrderDetailsDto} from "@/api/types.gen";
import {parseEntityBarcode} from "@/utils/barcodeUtils";

export function resolveAssemblyScan(
  orders: readonly OrderDetailsDto[],
  barcode: string,
): {order: OrderDetailsDto} | {error: string} {
  const code = barcode.trim();
  if (!code) return {error: "Отсканируйте или введите код заказа"};

  const entity = parseEntityBarcode(code);
  if (entity && entity.entity !== "order") return {error: "Этот код не относится к заказу"};

  const formattedNumber = /^ЗКЗ-(\d+)$/i.exec(code);
  const matches = orders.filter((order) => {
    if (entity) return order.id.toLowerCase() === entity.id.toLowerCase();

    if (
      code === String(order.number) ||
      code === `#${order.number}` ||
      (formattedNumber && Number(formattedNumber[1]) === order.number)
    )
      return true;

    const marketplace = order.marketplaceOrder;
    return (
      marketplace?.postingNumber === code ||
      marketplace?.labelBarcode === code ||
      marketplace?.parcels.some((parcel) => parcel.barcode === code)
    );
  });

  if (matches.length > 1) return {error: "По этому коду найдено несколько заказов"};
  if (matches.length === 0) return {error: "Заказ с таким кодом не найден в списке сборки"};
  return {order: matches[0]};
}
