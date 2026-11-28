import { Behavior } from "@matter/main";
import { OnOffServer } from "@matter/main/behaviors/on-off";
import { OnOff } from "@matter/main/clusters/on-off";
import { Status, StatusResponseError } from "@matter/main/types";

import type { CapabilityAvailability, DeviceCommandValue } from "../../protocol/index.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { resolveChannels } from "../../protocol/canonical.js";

export function channelIsOnKey(rootType: "switch" | "outlet", channelIndex: number): string {
  return `${rootType}.channels[${channelIndex}].isOn`;
}

export function isChannelControllable(
  capabilities: readonly CapabilityAvailability[],
  rootType: "switch" | "outlet",
  channelIndex: number,
): boolean {
  const aggregate = capabilities.find((c) => c.key === `${rootType}.channels`);
  if (aggregate !== undefined) {
    const channels = resolveChannels(aggregate);
    const channel = channels.find((c) => c.number === channelIndex);
    return aggregate.controllable && (channel?.controllable ?? false);
  }

  return false;
}

export function makeChannelOnOffServer(rootType: "switch" | "outlet"): Behavior.Type {
  class ChannelOnOffServer extends OnOffServer.with(OnOff.Feature.Lighting) {
    #assertControllable(): void {
      const runtime = getEndpointRuntime(this.endpoint.id);
      if (runtime === undefined) return;
      const channelIndex = runtime.member.kind === "channel" ? runtime.member.index ?? 0 : 0;
      const key = channelIsOnKey(rootType, channelIndex);
      if (!isChannelControllable(runtime.descriptor.capabilities, rootType, channelIndex)) {
        console.warn("[matter-bridge] bridge.command_rejected_not_controllable", { endpoint: this.endpoint.id, key });
        throw new StatusResponseError(`${key} is not controllable on this endpoint`, Status.UnsupportedCommand);
      }
    }

    async #publish(value: boolean): Promise<void> {
      const runtime = getEndpointRuntime(this.endpoint.id);
      if (runtime === undefined) {
        return;
      }
      const channelIndex = runtime.member.kind === "channel" ? runtime.member.index ?? 0 : 0;
      const key = channelIsOnKey(rootType, channelIndex);
      this.#assertControllable();
      const values: DeviceCommandValue[] = [{ key, kind: "Toggle", boolValue: value }];
      const accepted = await runtime.translator.publishAndAwait(values);
      if (!accepted) {
        throw new StatusResponseError(`backend rejected ${key}`, Status.Failure);
      }
    }

    override async on(): Promise<void> {
      await this.#publish(true);
      await super.on();
    }

    override async off(): Promise<void> {
      await this.#publish(false);
      await super.off();
    }

    override onWithTimedOff(request: OnOff.OnWithTimedOffRequest) {
      this.#assertControllable();
      return super.onWithTimedOff(request);
    }
  }
  return ChannelOnOffServer;
}
