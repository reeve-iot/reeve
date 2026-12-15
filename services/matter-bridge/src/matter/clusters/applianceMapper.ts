import { Behavior, type EndpointType, type MaybePromise } from "@matter/main";
import { Status, StatusResponseError } from "@matter/main/types";
import { OperationalStateServer } from "@matter/main/behaviors/operational-state";
import { OperationalState } from "@matter/main/clusters/operational-state";
import { LaundryWasherModeServer } from "@matter/main/behaviors/laundry-washer-mode";
import { LaundryWasherMode } from "@matter/main/clusters/laundry-washer-mode";
import { DishwasherModeServer } from "@matter/main/behaviors/dishwasher-mode";
import { DishwasherMode } from "@matter/main/clusters/dishwasher-mode";
import { ModeBase } from "@matter/main/clusters/mode-base";
import { OnOffServer } from "@matter/main/behaviors/on-off";
import { OnOff } from "@matter/main/clusters/on-off";
import { LaundryWasherDevice } from "@matter/main/devices/laundry-washer";
import { LaundryDryerDevice } from "@matter/main/devices/laundry-dryer";
import { DishwasherDevice } from "@matter/main/devices/dishwasher";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";

import type { CapabilityAvailabilityDescriptor, MatterBridgeExposeDevice } from "../../protocol/index.js";
import type { DeviceMapper, EndpointPlan, StateProjection } from "../DeviceMapper.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { singleRef, type MemberRef } from "../identifiers.js";
import {
  CanonicalStateFrame,
  hasCapability,
  isControllable,
  readNumber,
  readText,
  readToggle,
  StateBuilder,
} from "./mapperShared.js";
import { allowedTokensFor } from "./modeSelect.js";

const KEY_CLASS = "appliance.deviceClass";
const KEY_STATE = "appliance.operationalState";
const KEY_COMMAND = "appliance.command";
const KEY_MODE = "appliance.mode";
const KEY_PHASE = "appliance.phase";
const KEY_REMAINING = "appliance.remainingTime";
const KEY_ERROR = "appliance.error";
const KEY_IS_ON = "appliance.isOn";

const STOPPED = OperationalState.OperationalStateEnum.Stopped;
const RUNNING = OperationalState.OperationalStateEnum.Running;
const PAUSED = OperationalState.OperationalStateEnum.Paused;
const ERROR = OperationalState.OperationalStateEnum.Error;

const OPERATIONAL_STATE_LIST = [STOPPED, RUNNING, PAUSED, ERROR].map((operationalStateId) => ({ operationalStateId }));

const STATE_TOKENS: ReadonlyMap<string, number> = new Map([
  ["stopped", STOPPED],
  ["running", RUNNING],
  ["paused", PAUSED],
  ["error", ERROR],
]);

const ERROR_DETAILS_MAX_BYTES = 64;
const MODE_LABEL_MAX_BYTES = 64;
const MAX_MODES = 255;
const MIN_MODES = 2;

type Verb = "start" | "stop" | "pause" | "resume";
const VERBS: readonly Verb[] = ["start", "stop", "pause", "resume"];

interface VerbRule {
  readonly alreadyIn: number;
  readonly acceptedFrom: ReadonlySet<number>;
  readonly invalidState: OperationalState.ErrorState;
  readonly refused: OperationalState.ErrorState;
}

const VERB_RULES: Readonly<Record<Verb, VerbRule>> = {
  start: {
    alreadyIn: RUNNING,
    acceptedFrom: new Set([STOPPED]),
    invalidState: OperationalState.ErrorState.UnableToStartOrResume,
    refused: OperationalState.ErrorState.UnableToStartOrResume,
  },
  stop: {
    alreadyIn: STOPPED,
    acceptedFrom: new Set([RUNNING, PAUSED, ERROR]),
    invalidState: OperationalState.ErrorState.CommandInvalidInState,
    refused: OperationalState.ErrorState.CommandInvalidInState,
  },
  pause: {
    alreadyIn: PAUSED,
    acceptedFrom: new Set([RUNNING]),
    invalidState: OperationalState.ErrorState.CommandInvalidInState,
    refused: OperationalState.ErrorState.CommandInvalidInState,
  },
  resume: {
    alreadyIn: RUNNING,
    acceptedFrom: new Set([PAUSED]),
    invalidState: OperationalState.ErrorState.CommandInvalidInState,
    refused: OperationalState.ErrorState.UnableToStartOrResume,
  },
};

const RUN_IN_PROGRESS: ReadonlySet<number> = new Set([RUNNING, PAUSED]);

const reportedStates = new Map<string, number>();

export function clearApplianceReport(reeveDeviceId: string): void {
  reportedStates.delete(reeveDeviceId);
}

function recordReportedState(member: MemberRef, canonicalState: CanonicalStateFrame): void {
  if (!Object.hasOwn(canonicalState, KEY_STATE)) {
    return;
  }
  const token = readText(canonicalState, KEY_STATE);
  const state = token === undefined ? undefined : STATE_TOKENS.get(token);
  if (state === undefined) {
    reportedStates.delete(member.reeveDeviceId);
  } else {
    reportedStates.set(member.reeveDeviceId, state);
  }
}

function respond(errorStateId: OperationalState.ErrorState): OperationalState.OperationalCommandResponse {
  return { commandResponseState: { errorStateId } };
}

class ReeveApplianceOperationalStateServer extends OperationalStateServer.enable({ events: { operationCompletion: true } }) {
  override initialize(): MaybePromise {
    this.reactTo(this.events.operationalState$Changed, this.#completeRun);
    return super.initialize();
  }

  #completeRun(next: number, previous: number): void {
    if (!RUN_IN_PROGRESS.has(previous) || next !== STOPPED) {
      return;
    }
    this.events.operationCompletion.emit({ completionErrorCode: OperationalState.ErrorState.NoError }, this.context);
  }

  override start(): Promise<OperationalState.OperationalCommandResponse> {
    return this.#invoke("start");
  }

  override stop(): Promise<OperationalState.OperationalCommandResponse> {
    return this.#invoke("stop");
  }

  override pause(): Promise<OperationalState.OperationalCommandResponse> {
    return this.#invoke("pause");
  }

  override resume(): Promise<OperationalState.OperationalCommandResponse> {
    return this.#invoke("resume");
  }

  async #invoke(verb: Verb): Promise<OperationalState.OperationalCommandResponse> {
    const rule = VERB_RULES[verb];
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return respond(rule.refused);
    }
    if (hasCapability(runtime.descriptor, KEY_STATE) && reportedStates.has(runtime.member.reeveDeviceId)) {
      const current = this.state.operationalState;
      if (current === rule.alreadyIn) {
        return respond(OperationalState.ErrorState.NoError);
      }
      if (!rule.acceptedFrom.has(current)) {
        return respond(rule.invalidState);
      }
    }
    const accepted = await runtime.translator.publishAndAwait([{ key: KEY_COMMAND, kind: "Enum", tokenValue: verb }]);
    return respond(accepted ? OperationalState.ErrorState.NoError : rule.refused);
  }
}

const operationalStateServers = new Map<string, typeof ReeveApplianceOperationalStateServer>();

function operationalStateServerFor(verbs: ReadonlySet<Verb>): typeof ReeveApplianceOperationalStateServer {
  const signature = VERBS.filter((v) => verbs.has(v)).join(",");
  const cached = operationalStateServers.get(signature);
  if (cached !== undefined) {
    return cached;
  }
  class DeclaredVerbsOperationalStateServer extends ReeveApplianceOperationalStateServer {}
  for (const verb of VERBS) {
    if (!verbs.has(verb)) {
      (DeclaredVerbsOperationalStateServer.prototype as unknown as Record<Verb, unknown>)[verb] = Behavior.unimplemented;
    }
  }
  operationalStateServers.set(signature, DeclaredVerbsOperationalStateServer);
  return DeclaredVerbsOperationalStateServer;
}

export function bridgedVerbs(descriptor: CapabilityAvailabilityDescriptor): ReadonlySet<Verb> {
  if (!isControllable(descriptor, KEY_COMMAND)) {
    return new Set();
  }
  const declared = new Set(allowedTokensFor(descriptor, KEY_COMMAND));
  const verbs = new Set<Verb>();
  if (declared.has("stop")) {
    verbs.add("stop");
    if (declared.has("start")) {
      verbs.add("start");
    }
  }
  if (declared.has("pause") && declared.has("resume")) {
    verbs.add("pause");
    verbs.add("resume");
  }
  return verbs;
}

class ReeveApplianceOnOffServer extends OnOffServer.with(OnOff.Feature.DeadFrontBehavior) {
  async #publish(isOn: boolean): Promise<void> {
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return;
    }
    if (!isControllable(runtime.descriptor, KEY_IS_ON)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", { endpoint: this.endpoint.id, key: KEY_IS_ON });
      throw new StatusResponseError(`${KEY_IS_ON} is not controllable`, Status.UnsupportedAccess);
    }
    const accepted = await runtime.translator.publishAndAwait([{ key: KEY_IS_ON, kind: "Toggle", boolValue: isOn }]);
    if (!accepted) {
      throw new StatusResponseError(`backend rejected ${KEY_IS_ON}`, Status.Failure);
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
}

interface ModeOption {
  readonly label: string;
  readonly mode: number;
  readonly modeTags: Array<{ value: number }>;
}

async function publishMode(
  endpointId: string,
  newMode: number,
): Promise<ModeBase.ChangeToModeResponse | undefined> {
  const runtime = getEndpointRuntime(endpointId);
  if (runtime === undefined) {
    return { status: ModeBase.ModeChangeStatus.GenericFailure, statusText: "the appliance is not attached" };
  }
  if (!isControllable(runtime.descriptor, KEY_MODE)) {
    console.warn("[matter-bridge] bridge.command_rejected_not_controllable", { endpoint: endpointId, key: KEY_MODE });
    return { status: ModeBase.ModeChangeStatus.InvalidInMode, statusText: "the mode of this appliance is read-only" };
  }
  const token = allowedTokensFor(runtime.descriptor, KEY_MODE)[newMode];
  if (token === undefined) {
    return { status: ModeBase.ModeChangeStatus.UnsupportedMode, statusText: "unknown mode" };
  }
  const accepted = await runtime.translator.publishAndAwait([{ key: KEY_MODE, kind: "OpenEnum", textValue: token }]);
  return accepted ? undefined : { status: ModeBase.ModeChangeStatus.GenericFailure, statusText: "the appliance refused the mode" };
}

interface ModeServerState {
  readonly currentMode: number;
  readonly supportedModes: readonly { readonly mode: number }[];
}

async function changeApplianceMode(
  endpointId: string,
  state: ModeServerState,
  newMode: number,
  apply: () => MaybePromise<ModeBase.ChangeToModeResponse>,
): Promise<ModeBase.ChangeToModeResponse> {
  if (newMode === state.currentMode || !state.supportedModes.some((m) => m.mode === newMode)) {
    return apply();
  }
  return (await publishMode(endpointId, newMode)) ?? apply();
}

class ReeveLaundryWasherModeServer extends LaundryWasherModeServer {
  override changeToMode(request: { newMode: number }): Promise<ModeBase.ChangeToModeResponse> {
    return changeApplianceMode(this.endpoint.id, this.state, request.newMode, () => super.changeToMode(request));
  }
}

class ReeveDishwasherModeServer extends DishwasherModeServer {
  override changeToMode(request: { newMode: number }): Promise<ModeBase.ChangeToModeResponse> {
    return changeApplianceMode(this.endpoint.id, this.state, request.newMode, () => super.changeToMode(request));
  }
}

const SHARED_MODE_TAGS: ReadonlyArray<[RegExp, number]> = [
  [/\bauto/, ModeBase.ModeTag.Auto],
  [/\bquick|\bexpress|\bfast|\bshort/, ModeBase.ModeTag.Quick],
  [/\bquiet|\bsilent/, ModeBase.ModeTag.Quiet],
  [/\beco\b|\blow energy/, ModeBase.ModeTag.LowEnergy],
  [/\bnight/, ModeBase.ModeTag.Night],
  [/\bmax\b|\bturbo|\bboost/, ModeBase.ModeTag.Max],
];

const LAUNDRY_MODE_TAGS: ReadonlyArray<[RegExp, number]> = [
  [/\bnormal|\bstandard|\bcotton|\bdaily|\bmixed/, LaundryWasherMode.ModeTag.Normal],
  [/\bdelicate|\bwool|\bsilk|\bhand/, LaundryWasherMode.ModeTag.Delicate],
  [/\bheavy|\bintensive|\bbedding|\bduvet/, LaundryWasherMode.ModeTag.Heavy],
  [/\bwhite/, LaundryWasherMode.ModeTag.Whites],
  ...SHARED_MODE_TAGS,
];

const DISHWASHER_MODE_TAGS: ReadonlyArray<[RegExp, number]> = [
  [/\bnormal|\bstandard|\bdaily|\buniversal/, DishwasherMode.ModeTag.Normal],
  [/\bheavy|\bintensive|\bpots|\bpans/, DishwasherMode.ModeTag.Heavy],
  [/\blight\b|\bglass|\bdelicate|\bgentle/, DishwasherMode.ModeTag.Light],
  ...SHARED_MODE_TAGS,
];

type ModeClusterId = "laundryWasherMode" | "dishwasherMode";

interface ApplianceProfile {
  readonly device: { with(...behaviors: never[]): EndpointType };
  readonly modeCluster: ModeClusterId;
  readonly modeServer: unknown;
  readonly modeTags: ReadonlyArray<[RegExp, number]>;
  readonly normalTag: number;
}

const LAUNDRY_WASHER: ApplianceProfile = {
  device: LaundryWasherDevice as unknown as ApplianceProfile["device"],
  modeCluster: "laundryWasherMode",
  modeServer: ReeveLaundryWasherModeServer,
  modeTags: LAUNDRY_MODE_TAGS,
  normalTag: LaundryWasherMode.ModeTag.Normal,
};

const PROFILES: ReadonlyMap<string, ApplianceProfile> = new Map([
  ["laundry_washer", LAUNDRY_WASHER],
  ["laundry_dryer", { ...LAUNDRY_WASHER, device: LaundryDryerDevice as unknown as ApplianceProfile["device"] }],
  [
    "dishwasher",
    {
      device: DishwasherDevice as unknown as ApplianceProfile["device"],
      modeCluster: "dishwasherMode",
      modeServer: ReeveDishwasherModeServer,
      modeTags: DISHWASHER_MODE_TAGS,
      normalTag: DishwasherMode.ModeTag.Normal,
    },
  ],
]);

export function applianceClass(descriptor: CapabilityAvailabilityDescriptor): string | undefined {
  const declared = allowedTokensFor(descriptor, KEY_CLASS);
  return declared.length === 1 ? declared[0] : undefined;
}

function modeTagsFor(token: string, profile: ApplianceProfile): Array<{ value: number }> {
  const words = token.toLowerCase().replace(/[_-]+/g, " ");
  const values = [...new Set(profile.modeTags.filter(([pattern]) => pattern.test(words)).map(([, tag]) => tag))];
  return values.map((value) => ({ value }));
}

function supportedModes(descriptor: CapabilityAvailabilityDescriptor, profile: ApplianceProfile): ModeOption[] | undefined {
  const tokens = allowedTokensFor(descriptor, KEY_MODE);
  if (
    tokens.length < MIN_MODES ||
    tokens.length > MAX_MODES ||
    new Set(tokens).size !== tokens.length ||
    tokens.some((t) => t === "" || Buffer.byteLength(t, "utf8") > MODE_LABEL_MAX_BYTES)
  ) {
    return undefined;
  }
  const modes = tokens.map((label, mode) => ({ label, mode, modeTags: modeTagsFor(label, profile) }));
  if (!modes.some((m) => m.modeTags.some((t) => t.value === profile.normalTag))) {
    modes[0] = { ...modes[0]!, modeTags: [{ value: profile.normalTag }, ...modes[0]!.modeTags] };
  }
  return modes;
}

function errorDetails(text: string): string {
  const chars = Array.from(text);
  while (Buffer.byteLength(chars.join(""), "utf8") > ERROR_DETAILS_MAX_BYTES) {
    chars.pop();
  }
  return chars.join("");
}

function projectOperationalState(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  const token = readText(canonicalState, KEY_STATE);
  const state = token === undefined ? undefined : STATE_TOKENS.get(token);
  if (state === undefined) {
    return;
  }
  b.cluster("operationalState", "operationalState", state);
  if (state !== ERROR) {
    return;
  }
  const text = hasCapability(descriptor, KEY_ERROR) ? readText(canonicalState, KEY_ERROR) : undefined;
  b.cluster("operationalState", "operationalError", {
    errorStateId: OperationalState.ErrorState.UnableToCompleteOperation,
    ...(text !== undefined && text !== "" ? { errorStateDetails: errorDetails(text) } : {}),
  });
}

function projectCountdown(b: StateBuilder, canonicalState: CanonicalStateFrame): void {
  const seconds = readNumber(canonicalState, KEY_REMAINING);
  if (seconds !== undefined) {
    b.cluster("operationalState", "countdownTime", Math.round(seconds));
  } else if (canonicalState[KEY_REMAINING] === null) {
    b.cluster("operationalState", "countdownTime", null);
  }
}

function projectRawText(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  key: string,
  rawKey: string,
): void {
  if (!hasCapability(descriptor, key)) {
    return;
  }
  const text = readText(canonicalState, key);
  if (text !== undefined) {
    b.rawEntry(rawKey, text);
  }
}

function projectProgramme(b: StateBuilder, canonicalState: CanonicalStateFrame, descriptor: CapabilityAvailabilityDescriptor): void {
  if (hasCapability(descriptor, KEY_STATE)) {
    projectOperationalState(b, canonicalState, descriptor);
  }
  if (hasCapability(descriptor, KEY_REMAINING)) {
    projectCountdown(b, canonicalState);
  }
  projectRawText(b, canonicalState, descriptor, KEY_PHASE, "phase");
  projectRawText(b, canonicalState, descriptor, KEY_ERROR, "error");
}

function projectSettings(b: StateBuilder, canonicalState: CanonicalStateFrame, descriptor: CapabilityAvailabilityDescriptor): void {
  if (hasCapability(descriptor, KEY_MODE)) {
    const mode = readText(canonicalState, KEY_MODE);
    if (mode !== undefined) {
      const profile = PROFILES.get(applianceClass(descriptor) ?? "");
      const index = profile === undefined ? undefined : supportedModes(descriptor, profile)?.findIndex((m) => m.label === mode);
      if (profile !== undefined && index !== undefined && index >= 0) {
        b.cluster(profile.modeCluster, "currentMode", index);
      } else {
        b.rawEntry("mode", mode);
      }
    }
  }

  if (hasCapability(descriptor, KEY_IS_ON)) {
    const isOn = readToggle(canonicalState, KEY_IS_ON);
    if (isOn !== undefined) {
      b.cluster("onOff", "onOff", isOn);
    }
  }
}

export class ApplianceMapper implements DeviceMapper {
  readonly deviceType = "Appliance" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const deviceClass = applianceClass(d);
    const profile = PROFILES.get(deviceClass ?? "");
    if (profile === undefined) {
      console.warn("[matter-bridge] bridge.appliance_class_not_bridged", {
        logicalDeviceId: device.logicalDeviceId,
        declaredClasses: allowedTokensFor(d, KEY_CLASS),
        bridged: [...PROFILES.keys()],
        detail: "an appliance is bridged when it declares exactly one of the bridged classes",
      });
      return [];
    }

    const verbs = bridgedVerbs(d);
    const unbridged = allowedTokensFor(d, KEY_COMMAND).filter((t) => !verbs.has(t as Verb));
    if (unbridged.length > 0) {
      console.warn("[matter-bridge] bridge.appliance_command_not_bridged", {
        logicalDeviceId: device.logicalDeviceId,
        commands: unbridged,
        detail: "Matter needs stop with start, and pause together with resume",
      });
    }

    const composed: unknown[] = [operationalStateServerFor(verbs), BridgedDeviceBasicInformationServer, ReeveRawServer];
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      operationalState: {
        phaseList: null,
        currentPhase: null,
        operationalStateList: OPERATIONAL_STATE_LIST,
        operationalState: STOPPED,
        operationalError: { errorStateId: OperationalState.ErrorState.NoError },
        ...(hasCapability(d, KEY_REMAINING) ? { countdownTime: null } : {}),
      },
    };

    const modes = hasCapability(d, KEY_MODE) ? supportedModes(d, profile) : undefined;
    if (modes !== undefined) {
      composed.push(profile.modeServer);
      defaults[profile.modeCluster] = { supportedModes: modes, currentMode: 0 };
    }

    if (hasCapability(d, KEY_IS_ON)) {
      composed.push(ReeveApplianceOnOffServer);
      defaults["onOff"] = { onOff: false };
    }

    const type = profile.device.with(...(composed as never[]));
    return [{ type, member: singleRef(device.logicalDeviceId), defaults }];
  }

  stateToAttributes(
    member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    if (hasCapability(descriptor, KEY_STATE)) {
      recordReportedState(member, canonicalState);
    }
    const b = new StateBuilder();
    projectProgramme(b, canonicalState, descriptor);
    projectSettings(b, canonicalState, descriptor);
    return b.build();
  }
}

export const applianceMapper = new ApplianceMapper();
