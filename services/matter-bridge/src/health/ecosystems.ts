export const ECOSYSTEM_VENDOR_NAMES: ReadonlyMap<number, string> = new Map<number, string>([
  [0x1349, "Apple"],
  [0x6006, "Google"],
  [0x1217, "Amazon"],
  [0x1310, "Home Assistant"],
  [0x1015, "SmartThings"],
]);

export function ecosystemNameForVendorId(rootVendorId: number): string {
  const known = ECOSYSTEM_VENDOR_NAMES.get(rootVendorId);
  if (known !== undefined) {
    return known;
  }
  const vid16 = Math.trunc(rootVendorId) & 0xffff;
  return `Vendor 0x${vid16.toString(16).toUpperCase().padStart(4, "0")}`;
}
