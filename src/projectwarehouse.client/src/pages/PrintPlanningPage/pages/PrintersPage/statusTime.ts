const statusTimeFormat = new Intl.DateTimeFormat("ru-RU", {
  dateStyle: "short",
  timeStyle: "medium",
});

export function formatStatusTime(value: string) {
  return statusTimeFormat.format(new Date(value));
}
