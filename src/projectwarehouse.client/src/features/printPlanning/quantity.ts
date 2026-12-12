export function isPrintQuantity(value: string, minimum = 0, maximum = 2147483647) {
  const parsed = Number(value);
  return /^\d+$/.test(value) && parsed >= minimum && parsed <= maximum;
}
