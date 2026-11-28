import type { CapabilityAvailabilityDescriptor } from "../protocol/index.js";

export const KEY_SELECTED_AREAS = "vacuum.selectedAreas";
export const KEY_CURRENT_AREA = "vacuum.currentArea";

export function areaTokens(descriptor: CapabilityAvailabilityDescriptor): string[] {
  const seen = new Set<string>();
  for (const key of [KEY_SELECTED_AREAS, KEY_CURRENT_AREA]) {
    for (const token of descriptor.capabilities.find((c) => c.key === key)?.allowedTokens ?? []) {
      if (token !== "") {
        seen.add(token);
      }
    }
  }
  return [...seen];
}
