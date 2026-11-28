import { ModeSelectServer } from "@matter/main/behaviors/mode-select";

import type { CapabilityAvailabilityDescriptor, DeviceCommandValue } from "../../protocol/index.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";

export interface ModeOption {
  readonly label: string;
  readonly mode: number;
  readonly semanticTags: readonly never[];
}

export function allowedTokensFor(descriptor: CapabilityAvailabilityDescriptor, key: string): readonly string[] {
  return descriptor.capabilities.find((c) => c.key === key)?.allowedTokens ?? [];
}

export function supportedModesFromTokens(tokens: readonly string[]): ModeOption[] {
  return tokens.map((token, index) => ({ label: token, mode: index, semanticTags: [] }));
}

export function modeSelectDefaults(description: string, tokens: readonly string[]): Record<string, unknown> {
  return {
    description,
    supportedModes: supportedModesFromTokens(tokens),
    currentMode: 0,
  };
}

export function tokenToModeIndex(tokens: readonly string[], token: string | undefined): number | undefined {
  if (token === undefined) {
    return undefined;
  }
  const idx = tokens.indexOf(token);
  return idx >= 0 ? idx : undefined;
}

export function makeModeSelectServer(canonicalKey: string, kind: "OpenEnum" | "Enum"): typeof ModeSelectServer {
  class ReeveModeSelectServer extends ModeSelectServer {
    override changeToMode(request: { newMode: number }): void {
      super.changeToMode(request);
      const runtime = getEndpointRuntime(this.endpoint.id);
      if (runtime === undefined) {
        return;
      }
      const tokens = allowedTokensFor(runtime.descriptor, canonicalKey);
      const token = tokens[request.newMode];
      if (token === undefined) {
        return;
      }
      if (!runtime.descriptor.capabilities.some((c) => c.key === canonicalKey && c.controllable)) {
        console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
          endpoint: this.endpoint.id,
          key: canonicalKey,
        });
        return;
      }
      const value: DeviceCommandValue =
        kind === "OpenEnum"
          ? { key: canonicalKey, kind: "OpenEnum", textValue: token }
          : { key: canonicalKey, kind: "Enum", tokenValue: token };
      runtime.translator.publishOptimistic([value]);
    }
  }
  return ReeveModeSelectServer as typeof ModeSelectServer;
}
