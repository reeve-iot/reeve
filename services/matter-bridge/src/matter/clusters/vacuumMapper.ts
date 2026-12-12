import type { MaybePromise } from "@matter/main";
import { IdentifyServer } from "@matter/main/behaviors/identify";
import { Identify } from "@matter/main/clusters/identify";
import { RvcRunModeServer } from "@matter/main/behaviors/rvc-run-mode";
import { RvcRunMode } from "@matter/main/clusters/rvc-run-mode";
import { RvcOperationalStateServer } from "@matter/main/behaviors/rvc-operational-state";
import { RvcOperationalState } from "@matter/main/clusters/rvc-operational-state";
import { RvcCleanModeServer } from "@matter/main/behaviors/rvc-clean-mode";
import { RvcCleanMode } from "@matter/main/clusters/rvc-clean-mode";
import { ServiceAreaServer } from "@matter/main/behaviors/service-area";
import { ServiceArea } from "@matter/main/clusters/service-area";
import { OperationalState } from "@matter/main/clusters/operational-state";
import { ModeBase } from "@matter/main/clusters/mode-base";
import { RoboticVacuumCleanerDevice } from "@matter/main/devices/robotic-vacuum-cleaner";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { PowerSourceServer } from "@matter/main/behaviors/power-source";
import { PowerSource } from "@matter/main/clusters/power-source";

import type { CapabilityAvailabilityDescriptor, CapabilityOption, MatterBridgeExposeDevice } from "../../protocol/index.js";
import type {
  DeviceMapper,
  EndpointPlan,
  StateProjection,
} from "../DeviceMapper.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { areaTokens, KEY_CURRENT_AREA, KEY_SELECTED_AREAS } from "../areaTokens.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { singleRef, type MemberRef } from "../identifiers.js";
import { batteryPercentToHalfPercent } from "../valueKinds.js";
import { CanonicalStateFrame, hasCapability, readNumber, readText, readTokens, StateBuilder } from "./mapperShared.js";

const KEY_COMMAND = "vacuum.command";
const KEY_FAN_SPEED = "vacuum.fanSpeed";

const RUN_MODE_IDLE = 0;
const RUN_MODE_CLEANING = 1;
const RUN_SUPPORTED_MODES = [
  { label: "Idle", mode: RUN_MODE_IDLE, modeTags: [{ value: RvcRunMode.ModeTag.Idle }] },
  { label: "Cleaning", mode: RUN_MODE_CLEANING, modeTags: [{ value: RvcRunMode.ModeTag.Cleaning }] },
];

const RVC_OPERATIONAL_STATE_LIST = [
  { operationalStateId: RvcOperationalState.OperationalState.Stopped },
  { operationalStateId: RvcOperationalState.OperationalState.Running },
  { operationalStateId: RvcOperationalState.OperationalState.Paused },
  { operationalStateId: OperationalState.OperationalStateEnum.Error },
  { operationalStateId: RvcOperationalState.OperationalState.SeekingCharger },
  { operationalStateId: RvcOperationalState.OperationalState.Charging },
  { operationalStateId: RvcOperationalState.OperationalState.Docked },
];

const NO_ERROR_RESPONSE = {
  commandResponseState: { errorStateId: OperationalState.ErrorState.NoError },
};

function publishVacuumCommand(endpointId: string, token: string): boolean {
  const runtime = getEndpointRuntime(endpointId);
  if (runtime === undefined) {
    return false;
  }
  if (!runtime.descriptor.capabilities.some((c) => c.key === KEY_COMMAND && c.controllable)) {
    console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
      endpoint: endpointId,
      key: KEY_COMMAND,
    });
    return false;
  }
  runtime.translator.publishOptimistic([{ key: KEY_COMMAND, kind: "Enum", tokenValue: token }]);
  return true;
}

class ReeveRvcRunModeServer extends RvcRunModeServer {
  override async changeToMode(request: { newMode: number }): Promise<ModeBase.ChangeToModeResponse> {
    const response = await super.changeToMode(request);
    publishVacuumCommand(this.endpoint.id, request.newMode === RUN_MODE_CLEANING ? "start" : "stop");
    return response;
  }
}

const RUN_IN_PROGRESS: ReadonlySet<number> = new Set([
  RvcOperationalState.OperationalState.Running,
  RvcOperationalState.OperationalState.Paused,
]);

class ReeveRvcOperationalStateServer extends RvcOperationalStateServer.enable({ events: { operationCompletion: true } }) {
  override initialize(): MaybePromise {
    this.reactTo(this.events.operationalState$Changed, this.#completeRun);
    return super.initialize();
  }

  #completeRun(next: number, previous: number): void {
    if (!RUN_IN_PROGRESS.has(previous) || RUN_IN_PROGRESS.has(next) || next === OperationalState.OperationalStateEnum.Error) {
      return;
    }
    this.events.operationCompletion.emit(
      { completionErrorCode: OperationalState.ErrorState.NoError },
      this.context,
    );
  }

  override pause(): RvcOperationalState.OperationalCommandResponse {
    publishVacuumCommand(this.endpoint.id, "pause");
    return NO_ERROR_RESPONSE;
  }

  override resume(): RvcOperationalState.OperationalCommandResponse {
    publishVacuumCommand(this.endpoint.id, "start");
    return NO_ERROR_RESPONSE;
  }

  override goHome(): RvcOperationalState.OperationalCommandResponse {
    publishVacuumCommand(this.endpoint.id, "return_to_base");
    return NO_ERROR_RESPONSE;
  }
}

class ReeveVacuumIdentifyServer extends IdentifyServer {
  override identify(request: Identify.IdentifyRequest): MaybePromise {
    const result = super.identify(request);
    if (request.identifyTime > 0) {
      publishVacuumCommand(this.endpoint.id, "locate");
    }
    return result;
  }
}

class ReeveRvcCleanModeServer extends RvcCleanModeServer {
  override initialize(): MaybePromise {
    if (!this.state.supportedModes.some((m) => m.mode === this.state.currentMode)) {
      this.state.currentMode = this.state.supportedModes[0]!.mode;
    }
    return super.initialize();
  }

  override async changeToMode(request: { newMode: number }): Promise<ModeBase.ChangeToModeResponse> {
    const response = await super.changeToMode(request);
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return response;
    }
    const token = resolveCleanModes(runtime.descriptor).find((m) => m.mode === request.newMode)?.token;
    if (token === undefined) {
      return response;
    }
    if (!runtime.descriptor.capabilities.some((c) => c.key === KEY_FAN_SPEED && c.controllable)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
        endpoint: this.endpoint.id,
        key: KEY_FAN_SPEED,
      });
      return response;
    }
    runtime.translator.publishOptimistic([{ key: KEY_FAN_SPEED, kind: "OpenEnum", textValue: token }]);
    return response;
  }
}

function hashAreaName(name: string): number {
  let hash = 0x811c9dc5;
  for (let i = 0; i < name.length; i++) {
    hash ^= name.charCodeAt(i);
    hash = Math.imul(hash, 0x01000193);
  }
  return hash >>> 0;
}

const UINT8_MAX = 0xff;
const UINT32_MAX = 0xffffffff;
const CANONICAL_DECIMAL = /^(0|[1-9]\d*)$/;

function vendorNumber(sourceId: string | null | undefined, max: number): number | undefined {
  if (typeof sourceId !== "string" || !CANONICAL_DECIMAL.test(sourceId)) {
    return undefined;
  }
  const value = Number(sourceId);
  return value <= max ? value : undefined;
}

function optionsOf(descriptor: CapabilityAvailabilityDescriptor, key: string): Map<string, CapabilityOption> {
  const byToken = new Map<string, CapabilityOption>();
  for (const option of descriptor.capabilities.find((c) => c.key === key)?.options ?? []) {
    if (!byToken.has(option.token)) {
      byToken.set(option.token, option);
    }
  }
  return byToken;
}

function offersSourceIds(descriptor: CapabilityAvailabilityDescriptor, keys: readonly string[]): boolean {
  return keys.some((key) => [...optionsOf(descriptor, key).values()].some((o) => typeof o.sourceId === "string"));
}

function vendorIds(
  tokens: readonly string[],
  sourceIdOf: (token: string) => string | null | undefined,
  max: number,
): Map<string, number> | undefined {
  const ids = new Map<string, number>();
  const used = new Set<number>();
  for (const token of tokens) {
    const id = vendorNumber(sourceIdOf(token), max);
    if (id === undefined || used.has(id)) {
      return undefined;
    }
    used.add(id);
    ids.set(token, id);
  }
  return ids;
}

function hashedAreaIds(tokens: readonly string[]): Map<string, number> {
  const ids = new Map<string, number>();
  const used = new Set<number>();
  for (const token of tokens) {
    let id = hashAreaName(token);
    while (used.has(id)) {
      id = (id + 1) >>> 0;
    }
    used.add(id);
    ids.set(token, id);
  }
  return ids;
}

function vendorAreaIds(descriptor: CapabilityAvailabilityDescriptor): Map<string, number> | undefined {
  const selected = optionsOf(descriptor, KEY_SELECTED_AREAS);
  const current = optionsOf(descriptor, KEY_CURRENT_AREA);
  return vendorIds(
    areaTokens(descriptor),
    (token) => {
      const fromSelected = selected.get(token)?.sourceId;
      const fromCurrent = current.get(token)?.sourceId;
      if (typeof fromSelected === "string" && typeof fromCurrent === "string" && fromSelected !== fromCurrent) {
        return undefined;
      }
      return fromSelected ?? fromCurrent;
    },
    UINT32_MAX,
  );
}

function resolveAreaIds(descriptor: CapabilityAvailabilityDescriptor): Map<string, number> {
  return vendorAreaIds(descriptor) ?? hashedAreaIds(areaTokens(descriptor));
}

const LOCATION_NAME_MAX_BYTES = 128;

function usableLabel(labels: Readonly<Record<string, string>> | undefined, token: string): string | undefined {
  const label = labels !== undefined && Object.hasOwn(labels, token) ? labels[token]?.trim() : undefined;
  return label !== undefined && label !== "" && Buffer.byteLength(label, "utf8") <= LOCATION_NAME_MAX_BYTES ? label : undefined;
}

function areaNames(tokens: readonly string[], labels: Readonly<Record<string, string>> | undefined): Map<string, string> {
  const names = new Map<string, string>();
  const labelled = new Set<string>();
  for (const token of tokens) {
    const label = usableLabel(labels, token);
    names.set(token, label ?? token);
    if (label !== undefined) {
      labelled.add(token);
    }
  }
  for (let clashing = true; clashing; ) {
    clashing = false;
    const uses = new Map<string, number>();
    for (const name of names.values()) {
      uses.set(name, (uses.get(name) ?? 0) + 1);
    }
    for (const token of labelled) {
      if ((uses.get(names.get(token)!) ?? 0) > 1) {
        names.set(token, token);
        labelled.delete(token);
        clashing = true;
      }
    }
  }
  return names;
}

function supportedAreas(
  tokens: readonly string[],
  ids: ReadonlyMap<string, number>,
  labels?: Readonly<Record<string, string>>,
): Array<Record<string, unknown>> {
  const names = areaNames(tokens, labels);
  return tokens.map((token) => ({
    areaId: ids.get(token)!,
    mapId: null,
    areaInfo: {
      locationInfo: { locationName: names.get(token)!, floorNumber: null, areaType: null },
      landmarkInfo: null,
    },
  }));
}

const SELECT_WHILE_RUNNING = ServiceArea.Feature.SelectWhileRunning;

class ReeveServiceAreaServer extends ServiceAreaServer.with(SELECT_WHILE_RUNNING) {
  override assertSelectServiceArea(
    request: ServiceArea.SelectAreasRequest,
  ): { result: ServiceArea.SelectAreasResponse; validatedAreas?: number[] } {
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime !== undefined && !runtime.descriptor.capabilities.some((c) => c.key === KEY_SELECTED_AREAS && c.controllable)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
        endpoint: this.endpoint.id,
        key: KEY_SELECTED_AREAS,
      });
      return {
        result: { status: ServiceArea.SelectAreasStatus.InvalidInMode, statusText: "the areas of this device are read-only" },
      };
    }
    return super.assertSelectServiceArea(request);
  }

  override async selectAreas(request: ServiceArea.SelectAreasRequest): Promise<ServiceArea.SelectAreasResponse> {
    const response = await super.selectAreas(request);
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (response.status !== ServiceArea.SelectAreasStatus.Success || runtime === undefined) {
      return response;
    }
    const byId = new Map([...resolveAreaIds(runtime.descriptor)].map(([token, id]) => [id, token]));
    const tokens = request.newAreas.map((id) => byId.get(id)).filter((t): t is string => t !== undefined);
    runtime.translator.publishOptimistic([{ key: KEY_SELECTED_AREAS, kind: "TokenSet", tokensValue: tokens }]);
    return response;
  }
}

const INTENSITY_TAGS: ReadonlyArray<[RegExp, number]> = [
  [/\bquiet|\bsilent/, RvcCleanMode.ModeTag.Quiet],
  [/\bmax|\bturbo|\bstrong|\bboost/, RvcCleanMode.ModeTag.Max],
  [/\beco|\blow.?energy/, RvcCleanMode.ModeTag.LowEnergy],
  [/\bmin\b|\bgentle/, RvcCleanMode.ModeTag.Min],
  [/\bquick|\bfast/, RvcCleanMode.ModeTag.Quick],
  [/\bnight/, RvcCleanMode.ModeTag.Night],
  [/\bauto|\bsmart/, RvcCleanMode.ModeTag.Auto],
];

function cleaningTags(lower: string): number[] {
  const mops = /mop/.test(lower);
  const vacuums = /vacuum|suction|sweep/.test(lower);
  if (mops && vacuums) {
    return /then|after|→|->/.test(lower)
      ? [RvcCleanMode.ModeTag.VacuumThenMop]
      : [RvcCleanMode.ModeTag.Vacuum, RvcCleanMode.ModeTag.Mop];
  }
  if (mops) {
    return [RvcCleanMode.ModeTag.Mop];
  }
  if (/deep/.test(lower)) {
    return [RvcCleanMode.ModeTag.DeepClean];
  }
  return [RvcCleanMode.ModeTag.Vacuum];
}

function cleanModeTags(token: string): Array<{ value: number }> {
  const lower = token.toLowerCase();
  const values = cleaningTags(lower);
  const intensity = INTENSITY_TAGS.find(([pattern]) => pattern.test(lower))?.[1];
  if (intensity !== undefined) {
    values.push(intensity);
  }
  return values.map((value) => ({ value }));
}

export const CLEAN_MODE_SEMANTIC_TAGS: ReadonlyMap<string, number> = new Map([
  ["vacuum", RvcCleanMode.ModeTag.Vacuum],
  ["mop", RvcCleanMode.ModeTag.Mop],
  ["vacuum_then_mop", RvcCleanMode.ModeTag.VacuumThenMop],
  ["deep_clean", RvcCleanMode.ModeTag.DeepClean],
  ["auto", RvcCleanMode.ModeTag.Auto],
  ["quick", RvcCleanMode.ModeTag.Quick],
  ["quiet", RvcCleanMode.ModeTag.Quiet],
  ["low_noise", RvcCleanMode.ModeTag.LowNoise],
  ["low_energy", RvcCleanMode.ModeTag.LowEnergy],
  ["vacation", RvcCleanMode.ModeTag.Vacation],
  ["min", RvcCleanMode.ModeTag.Min],
  ["max", RvcCleanMode.ModeTag.Max],
  ["night", RvcCleanMode.ModeTag.Night],
  ["day", RvcCleanMode.ModeTag.Day],
]);

const CLEANING_NAMESPACE_TAGS: ReadonlySet<number> = new Set([
  RvcCleanMode.ModeTag.Vacuum,
  RvcCleanMode.ModeTag.Mop,
  RvcCleanMode.ModeTag.VacuumThenMop,
  RvcCleanMode.ModeTag.DeepClean,
]);

const VACUUM_OR_MOP_TAGS: ReadonlySet<number> = new Set([RvcCleanMode.ModeTag.Vacuum, RvcCleanMode.ModeTag.Mop]);

function semanticModeTags(semantics: readonly string[] | null | undefined): Array<{ value: number }> | undefined {
  const values = [...new Set((semantics ?? []).map((s) => CLEAN_MODE_SEMANTIC_TAGS.get(s)).filter((v): v is number => v !== undefined))];
  if (values.length === 0) {
    return undefined;
  }
  if (!values.some((v) => CLEANING_NAMESPACE_TAGS.has(v))) {
    values.unshift(RvcCleanMode.ModeTag.Vacuum);
  }
  return values.map((value) => ({ value }));
}

interface CleanMode {
  readonly token: string;
  readonly mode: number;
  readonly modeTags: Array<{ value: number }>;
}

function vendorModeNumbers(descriptor: CapabilityAvailabilityDescriptor): Map<string, number> | undefined {
  const options = optionsOf(descriptor, KEY_FAN_SPEED);
  const tokens = descriptor.capabilities.find((c) => c.key === KEY_FAN_SPEED)?.allowedTokens ?? [];
  return vendorIds(tokens, (token) => options.get(token)?.sourceId, UINT8_MAX);
}

function resolveCleanModes(descriptor: CapabilityAvailabilityDescriptor): CleanMode[] {
  const tokens = descriptor.capabilities.find((c) => c.key === KEY_FAN_SPEED)?.allowedTokens ?? [];
  const options = optionsOf(descriptor, KEY_FAN_SPEED);
  const vendor = vendorModeNumbers(descriptor);
  return tokens.map((token, index) => ({
    token,
    mode: vendor?.get(token) ?? index,
    modeTags: semanticModeTags(options.get(token)?.semantics) ?? cleanModeTags(token),
  }));
}

function cleanModeOptions(modes: readonly CleanMode[]): Array<{ label: string; mode: number; modeTags: Array<{ value: number }> }> {
  if (modes.length === 0) {
    return [{ label: "Standard", mode: 0, modeTags: [{ value: RvcCleanMode.ModeTag.Vacuum }] }];
  }
  const options = modes.map(({ token, mode, modeTags }) => ({ label: token, mode, modeTags }));
  if (!options.some((o) => o.modeTags.some((t) => VACUUM_OR_MOP_TAGS.has(t.value)))) {
    options[0] = { ...options[0]!, modeTags: [{ value: RvcCleanMode.ModeTag.Vacuum }, ...options[0]!.modeTags] };
  }
  return options;
}

function activityToMatter(activity: string): { operationalState: number; runMode: number } {
  switch (activity) {
    case "cleaning":
      return { operationalState: RvcOperationalState.OperationalState.Running, runMode: RUN_MODE_CLEANING };
    case "docked":
      return { operationalState: RvcOperationalState.OperationalState.Docked, runMode: RUN_MODE_IDLE };
    case "paused":
      return { operationalState: RvcOperationalState.OperationalState.Paused, runMode: RUN_MODE_CLEANING };
    case "returning":
      return { operationalState: RvcOperationalState.OperationalState.SeekingCharger, runMode: RUN_MODE_CLEANING };
    case "error":
      return { operationalState: OperationalState.OperationalStateEnum.Error, runMode: RUN_MODE_IDLE };
    case "idle":
    default:
      return { operationalState: RvcOperationalState.OperationalState.Stopped, runMode: RUN_MODE_IDLE };
  }
}

function projectActivityAndFanSpeed(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "vacuum.activity")) {
    const activity = readText(canonicalState, "vacuum.activity");
    if (activity !== undefined) {
      const { operationalState, runMode } = activityToMatter(activity);
      b.cluster("rvcOperationalState", "operationalState", operationalState);
      b.cluster("rvcRunMode", "currentMode", runMode);
    }
  }

  if (hasCapability(descriptor, KEY_FAN_SPEED)) {
    const fanSpeed = readText(canonicalState, KEY_FAN_SPEED);
    if (fanSpeed !== undefined) {
      const mode = resolveCleanModes(descriptor).find((m) => m.token === fanSpeed)?.mode;
      if (mode !== undefined) {
        b.cluster("rvcCleanMode", "currentMode", mode);
      } else {
        b.rawEntry("fanSpeed", fanSpeed);
      }
    }
  }
}

function projectBatteryAndAreas(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "vacuum.batteryLevel")) {
    const pct = readNumber(canonicalState, "vacuum.batteryLevel");
    if (pct !== undefined) {
      b.cluster("powerSource", "batPercentRemaining", batteryPercentToHalfPercent(pct));
    }
  }

  const rooms = areaTokens(descriptor);
  if (rooms.length > 0) {
    const ids = resolveAreaIds(descriptor);

    if (hasCapability(descriptor, KEY_SELECTED_AREAS)) {
      const areas = readTokens(canonicalState, KEY_SELECTED_AREAS);
      if (areas !== undefined) {
        b.cluster("serviceArea", "selectedAreas", areas.map((a) => ids.get(a)).filter((id) => id !== undefined));
      }
    }

    if (hasCapability(descriptor, KEY_CURRENT_AREA)) {
      const current = readText(canonicalState, KEY_CURRENT_AREA);
      if (current !== undefined) {
        b.cluster("serviceArea", "currentArea", ids.get(current) ?? null);
      }
    }
  }
}

export class VacuumMapper implements DeviceMapper {
  readonly deviceType = "Vacuum" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const hasFanSpeed = hasCapability(d, KEY_FAN_SPEED);
    const hasBattery = hasCapability(d, "vacuum.batteryLevel");

    const composed: unknown[] = [
      ReeveVacuumIdentifyServer,
      ReeveRvcRunModeServer,
      ReeveRvcOperationalStateServer,
      BridgedDeviceBasicInformationServer,
      ReeveRawServer,
    ];
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      rvcRunMode: { supportedModes: RUN_SUPPORTED_MODES, currentMode: RUN_MODE_IDLE },
      rvcOperationalState: {
        phaseList: null,
        currentPhase: null,
        operationalStateList: RVC_OPERATIONAL_STATE_LIST,
        operationalState: RvcOperationalState.OperationalState.Docked,
        operationalError: { errorStateId: OperationalState.ErrorState.NoError },
      },
    };

    if (hasFanSpeed) {
      if (vendorModeNumbers(d) === undefined && offersSourceIds(d, [KEY_FAN_SPEED])) {
        console.warn("[matter-bridge] bridge.vendor_ids_unusable", { device: device.logicalDeviceId, keys: [KEY_FAN_SPEED] });
      }
      const cleanModes = resolveCleanModes(d);
      composed.push(ReeveRvcCleanModeServer);
      defaults["rvcCleanMode"] = { supportedModes: cleanModeOptions(cleanModes), currentMode: cleanModes[0]?.mode ?? 0 };
    }
    const rooms = areaTokens(d);
    if (rooms.length > 0) {
      if (vendorAreaIds(d) === undefined && offersSourceIds(d, [KEY_SELECTED_AREAS, KEY_CURRENT_AREA])) {
        console.warn("[matter-bridge] bridge.vendor_ids_unusable", { device: device.logicalDeviceId, keys: [KEY_SELECTED_AREAS, KEY_CURRENT_AREA] });
      }
      composed.push(ReeveServiceAreaServer);
      defaults["serviceArea"] = {
        supportedAreas: supportedAreas(rooms, resolveAreaIds(d), device.areaLabels),
        selectedAreas: [],
        ...(hasCapability(d, KEY_CURRENT_AREA) ? { currentArea: null } : {}),
      };
    }

    if (hasBattery) {
      composed.push(PowerSourceServer.with(PowerSource.Feature.Battery));
      defaults["powerSource"] = {
        status: 1,
        order: 1,
        description: "Battery",
        batChargeLevel: PowerSource.BatChargeLevel.Ok,
        batReplacementNeeded: false,
        batReplaceability: 0,
        batPercentRemaining: 200,
      };
    }

    const type = RoboticVacuumCleanerDevice.with(...(composed as never[]));
    return [{ type, member: singleRef(device.logicalDeviceId), defaults }];
  }

  stateToAttributes(
    _member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();

    projectActivityAndFanSpeed(b, canonicalState, descriptor);
    projectBatteryAndAreas(b, canonicalState, descriptor);

    return b.build();
  }
}

export const vacuumMapper = new VacuumMapper();
