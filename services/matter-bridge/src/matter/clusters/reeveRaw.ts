import { ClusterBehavior } from "@matter/main";
import { AttributeElement, ClusterElement, ClusterModel, FieldElement } from "@matter/main/model";
import { ClusterType } from "@matter/main/types";

import type { Endpoint } from "@matter/main";

export const REEVE_RAW_CLUSTER_ID = 0xfff1fc01;

export const REEVE_RAW_ENTRIES_ATTRIBUTE_ID = 0x0000;

export const REEVE_RAW_BEHAVIOR_KEY = "reeveRaw";

export interface ReeveRawEntry {
  readonly key: string;
  readonly value: string;
}

export const ReeveRawClusterModel = ClusterModel.create(
  ClusterElement(
    { id: REEVE_RAW_CLUSTER_ID, name: "ReeveRaw" },
    AttributeElement({ id: 0xfffd, name: "ClusterRevision", type: "uint16", default: 1 }),
    AttributeElement(
      {
        id: REEVE_RAW_ENTRIES_ATTRIBUTE_ID,
        name: "Entries",
        type: "list",
        access: "R",
        quality: "N",
        conformance: "M",
        default: [],
      },
      FieldElement(
        { name: "entry", type: "struct" },
        FieldElement({ id: 0, name: "Key", type: "string", conformance: "M" }),
        FieldElement({ id: 1, name: "Value", type: "string", conformance: "M" }),
      ),
    ),
  ),
) as ClusterModel;

export const ReeveRaw = ClusterType(ReeveRawClusterModel) as ClusterType;

export const ReeveRawServer = ClusterBehavior.for(ReeveRaw);

interface ReeveRawState {
  reeveRaw?: { entries?: readonly ReeveRawEntry[] };
}

function entriesOf(endpoint: Endpoint): readonly ReeveRawEntry[] {
  const state = endpoint.state as unknown as ReeveRawState;
  return state.reeveRaw?.entries ?? [];
}

export function readRawValue(endpoint: Endpoint, key: string): string | undefined {
  return entriesOf(endpoint).find((e) => e.key === key)?.value;
}

export function readRawEntries(endpoint: Endpoint): readonly ReeveRawEntry[] {
  return entriesOf(endpoint);
}

export function rawWritePayload(endpoint: Endpoint, key: string, value: string): { reeveRaw: { entries: ReeveRawEntry[] } } {
  const current = entriesOf(endpoint);
  const next: ReeveRawEntry[] = [];
  let replaced = false;
  for (const e of current) {
    if (e.key === key) {
      next.push({ key, value });
      replaced = true;
    } else {
      next.push(e);
    }
  }
  if (!replaced) {
    next.push({ key, value });
  }
  return { reeveRaw: { entries: next } };
}

export async function writeRawValue(endpoint: Endpoint, key: string, value: string): Promise<void> {
  await (endpoint as Endpoint & { set(v: unknown): Promise<void> }).set(rawWritePayload(endpoint, key, value));
}

export function reeveRawDefaults(entries: readonly ReeveRawEntry[]): { reeveRaw: { entries: readonly ReeveRawEntry[] } } {
  return { reeveRaw: { entries } };
}
