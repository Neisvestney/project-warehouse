import type {PrintShiftProfile} from "@/api/types.gen";

export const profiles: Record<PrintShiftProfile, string> = {
  light: "Свободная",
  normal: "Обычная",
  busy: "Загруженная",
  rush: "Аврал",
};
