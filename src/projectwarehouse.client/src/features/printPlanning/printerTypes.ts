import type {PrinterType, PrintPrinterOption} from "@/api/types.gen";

export const printerTypeLabels: Record<PrinterType, string> = {
  unmanaged: "Неуправляемый",
  flashForgeAdventurer5M: "Управляемый · FlashForge Adventurer 5M",
};

export function printerOptionLabel(printer: PrintPrinterOption): string {
  return `${printer.name} · ${printerTypeLabels[printer.type]}`;
}
