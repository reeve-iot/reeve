import type {
  WorkloadNetworkMode,
  WorkloadReservedParameterDescriptor,
} from '../../../contracts/generated/workloads'

export const RESERVED_NETWORK_SECTION = 'Network'

export const RESERVED_SECURITY_SECTION = 'Security'

export const OPERATOR_NETWORK_MODE: WorkloadNetworkMode = 'operatorNetwork'

export const NETWORK_MODE_LABELS: Record<WorkloadNetworkMode, string> = {
  cluster: "Cluster network — keep this workload on Reeve's own network",
  hostNetwork: "Host network — share the host's network stack",
  operatorNetwork: 'Operator network — attach it directly to a network you supply',
}

export const PARAMETER_WIDGETS = [
  'text',
  'integer',
  'boolean',
  'password',
  'enum',
  'devicePath',
  'nodeSelector',
  'networkInterface',
  'storageSize',
  'storageClass',
  'hostPath',
  'networkAttachment',
] as const

export type ParameterWidget = (typeof PARAMETER_WIDGETS)[number]
export type EnumWidget = 'select' | 'radio'

const KNOWN_WIDGETS: ReadonlySet<ParameterWidget> = new Set(PARAMETER_WIDGETS)

export interface ParsedParameter {
  name: string
  widget: ParameterWidget
  displayName: string
  description: string | null
  required: boolean
  default: string | null
  enumValues: string[]
  hint: string | null
  section: string | null
  enumWidget: EnumWidget
  enumLabels: ReadonlyMap<string, string>
  reveals: ReadonlyMap<string, readonly string[]>
}

export const MASK_SENTINEL = '***'

function coerceWidget(rawType: unknown): ParameterWidget {
  if (typeof rawType === 'string' && KNOWN_WIDGETS.has(rawType as ParameterWidget)) {
    return rawType as ParameterWidget
  }
  return 'text'
}

export function isInstallTimeOnly(name: string): boolean {
  return name.startsWith('existingClaim.')
}

const PATH_WIDGETS: ReadonlySet<ParameterWidget> = new Set(['devicePath'])

const RELOCATE_OWNED_WIDGETS: ReadonlySet<ParameterWidget> = new Set(['nodeSelector'])

export function isRelocateOwnedParameter(param: { widget: ParameterWidget }): boolean {
  return RELOCATE_OWNED_WIDGETS.has(param.widget)
}

const DBUS_HOST_PATH_PARAM = 'dbusHostPath'

export function isPathWidget(widget: ParameterWidget): boolean {
  return PATH_WIDGETS.has(widget)
}

export function isPathParameter(param: { name: string; widget: ParameterWidget }): boolean {
  return isPathWidget(param.widget) || param.name === DBUS_HOST_PATH_PARAM
}

function normalizeSection(raw: unknown): string | null {
  if (typeof raw !== 'string') return null
  const trimmed = raw.trim()
  return trimmed.length > 0 ? trimmed : null
}

const NO_LABELS: ReadonlyMap<string, string> = new Map()
const NO_REVEALS: ReadonlyMap<string, readonly string[]> = new Map()

function isPlainObject(raw: unknown): raw is Record<string, unknown> {
  return !!raw && typeof raw === 'object' && !Array.isArray(raw)
}

function parseEnumLabels(raw: unknown): ReadonlyMap<string, string> {
  if (!isPlainObject(raw)) return NO_LABELS
  const labels = new Map<string, string>()
  for (const [value, label] of Object.entries(raw)) {
    if (typeof label === 'string' && label.length > 0) labels.set(value, label)
  }
  return labels
}

function parseReveals(raw: unknown): ReadonlyMap<string, readonly string[]> {
  if (!isPlainObject(raw)) return NO_REVEALS
  const reveals = new Map<string, readonly string[]>()
  for (const [value, names] of Object.entries(raw)) {
    if (!Array.isArray(names)) continue
    const sections = names.map(normalizeSection).filter((section): section is string => section !== null)
    if (sections.length > 0) reveals.set(value, sections)
  }
  return reveals
}

function parseDefault(value: unknown): string | null {
  if (typeof value === 'string') return value
  if (typeof value === 'number' && Number.isFinite(value)) return String(value)
  if (typeof value === 'boolean') return value ? 'true' : 'false'
  return null
}

function parseParameterEntry(entry: unknown): ParsedParameter | null {
  if (!entry || typeof entry !== 'object') return null
  const p = entry as Record<string, unknown>
  if (typeof p.name !== 'string' || p.name.length === 0) return null
  const widget = coerceWidget(p.type)
  const isEnum = widget === 'enum'
  return {
    name: p.name,
    widget,
    displayName: typeof p.displayName === 'string' && p.displayName.length > 0 ? p.displayName : p.name,
    description: typeof p.description === 'string' ? p.description : null,
    required: p.required === true,
    default: parseDefault(p.default),
    enumValues: Array.isArray(p.enumValues)
      ? p.enumValues.filter((v): v is string => typeof v === 'string')
      : [],
    hint: typeof p.hint === 'string' ? p.hint : null,
    section: normalizeSection(p.section),
    enumWidget: isEnum && p.widget === 'radio' ? 'radio' : 'select',
    enumLabels: isEnum ? parseEnumLabels(p.enumLabels) : NO_LABELS,
    reveals: isEnum ? parseReveals(p.reveals) : NO_REVEALS,
  }
}

function parseWorkloadsArray(manifestJson: string | null): Record<string, unknown>[] {
  if (!manifestJson) return []
  let parsed: unknown
  try {
    parsed = JSON.parse(manifestJson)
  } catch {
    return []
  }
  if (!parsed || typeof parsed !== 'object') return []
  const deployment = (parsed as { deployment?: unknown }).deployment
  if (!deployment || typeof deployment !== 'object') return []
  const workloads = (deployment as { workloads?: unknown }).workloads
  if (!Array.isArray(workloads)) return []
  return workloads.filter((w): w is Record<string, unknown> => !!w && typeof w === 'object')
}

export function declaresVolumes(manifestJson: string | null, workloadId: string): boolean {
  return parseWorkloadsArray(manifestJson).some(
    (workload) => workload.id === workloadId && Array.isArray(workload.volumes) && workload.volumes.length > 0,
  )
}

function toParameters(entries: readonly unknown[], include: (name: string) => boolean): ParsedParameter[] {
  const result: ParsedParameter[] = []
  const byName = new Map<string, ParsedParameter>()
  for (const entry of entries) {
    const item = parseParameterEntry(entry)
    if (!item || !include(item.name)) continue
    const existing = byName.get(item.name)
    if (existing) {
      if (item.required && !existing.required) existing.required = true
      continue
    }
    byName.set(item.name, item)
    result.push(item)
  }
  return result
}

export function resolveCurrentNodeSelector(
  manifestJson: string | null,
  workloadId: string,
  resolvedParameters: Record<string, string | null> | undefined,
): Record<string, string> {
  const params = parseEditableParametersForWorkload(manifestJson, workloadId)
  const values = resolvedParameters ?? {}
  const decoded: [string, string][] = []

  for (const p of params) {
    if (p.widget !== 'nodeSelector') continue
    const raw = values[p.name]
    if (raw === null || raw === undefined) continue
    const expr = raw.trim()
    if (expr.length === 0 || expr === MASK_SENTINEL) continue

    const eq = expr.indexOf('=')
    const key = (eq < 0 ? expr : expr.slice(0, eq)).trim()
    const value = eq < 0 ? 'true' : expr.slice(eq + 1).trim()
    if (key.length === 0) continue
    decoded.push([key, value])
  }

  decoded.sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))
  const map: Record<string, string> = {}
  for (const [key, value] of decoded) map[key] = value
  return map
}

export function formatNodeSelector(selector: Record<string, string>): string {
  return Object.entries(selector)
    .map(([key, value]) => `${key}=${value}`)
    .join('\n')
}

export interface ReservedParameterMergeResult {
  rendered: ParsedParameter[]
  reserved: ParsedParameter[]
}

function indexDescriptors(descriptors: readonly WorkloadReservedParameterDescriptor[]): {
  byName: Map<string, WorkloadReservedParameterDescriptor>
  providerInapplicableNames: Set<string>
} {
  const byName = new Map<string, WorkloadReservedParameterDescriptor>()
  const providerInapplicableNames = new Set<string>()
  for (const d of descriptors) {
    if (!d || typeof d.name !== 'string' || d.name.length === 0) continue
    if (d.providerApplicable === false) providerInapplicableNames.add(d.name)
    if (d.renderable !== true) continue
    if (!byName.has(d.name)) byName.set(d.name, d)
  }
  return { byName, providerInapplicableNames }
}

export function mergeReservedParameters(
  declared: readonly ParsedParameter[],
  descriptors: readonly WorkloadReservedParameterDescriptor[],
): ReservedParameterMergeResult {
  const { byName, providerInapplicableNames } = indexDescriptors(descriptors)

  const declaredNames = new Set(declared.map((p) => p.name))
  const rendered: ParsedParameter[] = []
  const reserved: ParsedParameter[] = []

  for (const p of declared) {
    if (providerInapplicableNames.has(p.name)) continue
    const descriptor = byName.get(p.name)
    if (!descriptor) {
      rendered.push(p)
      continue
    }
    const merged = applyAuthorOverride(descriptor, p)
    rendered.push(merged)
    reserved.push(merged)
  }

  for (const [name, descriptor] of byName) {
    if (declaredNames.has(name)) continue
    const projected = parameterFromDescriptor(descriptor)
    rendered.push(projected)
    reserved.push(projected)
  }

  return { rendered, reserved }
}

function descriptorOptions(descriptor: WorkloadReservedParameterDescriptor): string[] {
  const applicable = Array.isArray(descriptor.applicableModes)
    ? descriptor.applicableModes.filter((v): v is string => typeof v === 'string' && v.length > 0)
    : []
  if (applicable.length > 0) return applicable
  return Array.isArray(descriptor.enumValues)
    ? descriptor.enumValues.filter((v): v is string => typeof v === 'string' && v.length > 0)
    : []
}

function humanizeReservedName(name: string): string {
  const words = name
    .split('.')
    .flatMap((segment) => segment.replace(/([a-z0-9])([A-Z])/g, '$1 $2').split(/\s+/))
    .filter((w) => w.length > 0)
    .map((w) => w.toLowerCase())
  if (words.length === 0) return name
  return words.join(' ').replace(/^./, (c) => c.toUpperCase())
}

function reservedSection(name: string): string | null {
  if (name.startsWith('network.')) return RESERVED_NETWORK_SECTION
  if (name.startsWith('security.')) return RESERVED_SECURITY_SECTION
  return null
}

function parameterFromDescriptor(descriptor: WorkloadReservedParameterDescriptor): ParsedParameter {
  return {
    name: descriptor.name,
    widget: coerceWidget(descriptor.type),
    displayName: humanizeReservedName(descriptor.name),
    description: null,
    required: false,
    default: typeof descriptor.default === 'string' ? descriptor.default : null,
    enumValues: descriptorOptions(descriptor),
    hint: typeof descriptor.hint === 'string' ? descriptor.hint : null,
    section: reservedSection(descriptor.name),
    enumWidget: 'select',
    enumLabels: NO_LABELS,
    reveals: NO_REVEALS,
  }
}

function applyAuthorOverride(
  descriptor: WorkloadReservedParameterDescriptor,
  declaredParameter: ParsedParameter,
): ParsedParameter {
  const projected = parameterFromDescriptor(descriptor)
  const authorLabelled = declaredParameter.displayName !== declaredParameter.name
  return {
    ...projected,
    displayName: authorLabelled ? declaredParameter.displayName : projected.displayName,
    description: declaredParameter.description,
    default: declaredParameter.default ?? projected.default,
    hint: declaredParameter.hint ?? projected.hint,
    section: declaredParameter.section ?? projected.section,
  }
}

export function parseEditableParametersForWorkload(
  manifestJson: string | null,
  workloadId: string,
): ParsedParameter[] {
  const workloads = parseWorkloadsArray(manifestJson)
  const match = workloads.find((w) => w.id === workloadId)
  if (!match) return []
  const parameters = match.parameters
  if (!Array.isArray(parameters)) return []
  return toParameters(parameters, (name) => !isInstallTimeOnly(name))
}

export function parseDeploymentParameters(manifestJson: string | null): ParsedParameter[] {
  const entries = parseWorkloadsArray(manifestJson).flatMap((w) =>
    Array.isArray(w.parameters) ? (w.parameters as unknown[]) : [],
  )
  return toParameters(entries, () => true)
}

export interface ParameterSection {
  title: string | null
  parameters: ParsedParameter[]
}

export function groupParametersBySection(params: readonly ParsedParameter[]): ParameterSection[] {
  const ungrouped: ParameterSection = { title: null, parameters: [] }
  const named = new Map<string, ParameterSection>()
  const ordered: ParameterSection[] = []

  for (const p of params) {
    if (p.section === null) {
      ungrouped.parameters.push(p)
      continue
    }
    let section = named.get(p.section)
    if (!section) {
      section = { title: p.section, parameters: [] }
      named.set(p.section, section)
      ordered.push(section)
    }
    section.parameters.push(p)
  }

  return ungrouped.parameters.length > 0 ? [ungrouped, ...ordered] : ordered
}

export function enumOptionLabel(param: Pick<ParsedParameter, 'enumLabels'>, value: string): string {
  return param.enumLabels.get(value) ?? value
}

export interface ParameterRenderSection extends ParameterSection {
  revealedAfter: ReadonlyMap<string, ParameterSection[]>
}

function currentParameterValue(
  p: ParsedParameter,
  values: Readonly<Record<string, string | null | undefined>>,
): string | null {
  const raw = Object.hasOwn(values, p.name) ? values[p.name] : undefined
  return typeof raw === 'string' ? raw : p.default
}

function claimRevealedSections(
  p: ParsedParameter,
  current: string,
  sections: readonly ParameterSection[],
  assigned: Set<string>,
): Map<string, ParameterSection> {
  const byTitle = new Map<string, ParameterSection>()
  for (const name of p.reveals.get(current) ?? []) {
    if (assigned.has(name)) continue
    const target = sections.find((candidate) => candidate.title === name)
    if (target) {
      byTitle.set(name, target)
      assigned.add(name)
    }
  }
  return byTitle
}

function addGatedNames(gated: Set<string>, p: ParsedParameter): void {
  for (const names of p.reveals.values()) for (const name of names) gated.add(name)
}

function attachRevealed(
  section: ParameterSection,
  revealed: ReadonlyMap<string, ReadonlyMap<string, ParameterSection>>,
): ParameterRenderSection {
  return {
    ...section,
    revealedAfter: new Map(
      section.parameters.flatMap((p) => {
        const nested = revealed.get(p.name)
        return nested ? [[p.name, [...nested.values()]] as const] : []
      }),
    ),
  }
}

export function parameterRenderLayout(
  sections: readonly ParameterSection[],
  values: Readonly<Record<string, string | null | undefined>>,
): ParameterRenderSection[] {
  const gated = new Set<string>()
  const revealed = new Map<string, Map<string, ParameterSection>>()
  const assigned = new Set<string>()
  for (const section of sections) {
    for (const p of section.parameters) {
      if (p.reveals.size === 0) continue
      addGatedNames(gated, p)
      const current = currentParameterValue(p, values)
      if (current === null || current.trim().length === 0 || !p.enumValues.includes(current)) continue
      const byTitle = claimRevealedSections(p, current, sections, assigned)
      if (byTitle.size > 0) revealed.set(p.name, byTitle)
    }
  }
  return sections
    .filter((section) => section.title === null || !gated.has(section.title))
    .map((section) => attachRevealed(section, revealed))
}

export function sectionSlug(title: string): string {
  const slug = title
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '')
  return slug.length > 0 ? slug : 'section'
}

export type DeviceSlotKind = 'usb-serial' | 'gpu-render' | 'accelerator'

const KNOWN_DEVICE_KINDS: ReadonlySet<DeviceSlotKind> = new Set([
  'usb-serial',
  'gpu-render',
  'accelerator',
])

const MIN_DEVICE_COUNT = 1
const MAX_DEVICE_COUNT = 8

export interface DeviceSlot {
  parameter: string
  maxCount: number
  deviceKind: DeviceSlotKind | null
  group: 'none' | 'auto'
}

export function deviceSlotKeys(slot: DeviceSlot): string[] {
  if (slot.maxCount <= 1) return [slot.parameter]
  return Array.from({ length: slot.maxCount }, (_, i) => `${slot.parameter}[${i}]`)
}

function parseDeviceSlotEntry(entry: unknown): DeviceSlot | null {
  if (!entry || typeof entry !== 'object') return null
  const d = entry as Record<string, unknown>
  if (typeof d.parameter !== 'string' || d.parameter.length === 0) return null

  const rawCount =
    typeof d.maxCount === 'number' && Number.isInteger(d.maxCount) ? d.maxCount : MIN_DEVICE_COUNT
  return {
    parameter: d.parameter,
    maxCount: Math.min(MAX_DEVICE_COUNT, Math.max(MIN_DEVICE_COUNT, rawCount)),
    deviceKind:
      typeof d.deviceKind === 'string' && KNOWN_DEVICE_KINDS.has(d.deviceKind as DeviceSlotKind)
        ? (d.deviceKind as DeviceSlotKind)
        : null,
    group: d.group === 'auto' ? 'auto' : 'none',
  }
}

function toDeviceSlots(workloads: readonly Record<string, unknown>[]): Map<string, DeviceSlot> {
  const slots = new Map<string, DeviceSlot>()
  for (const workload of workloads) {
    const privileges = workload.privileges
    if (!privileges || typeof privileges !== 'object') continue
    const devices = (privileges as { devices?: unknown }).devices
    if (!Array.isArray(devices)) continue
    for (const entry of devices) {
      const slot = parseDeviceSlotEntry(entry)
      if (slot && !slots.has(slot.parameter)) slots.set(slot.parameter, slot)
    }
  }
  return slots
}

export function parseDeviceSlots(manifestJson: string | null): Map<string, DeviceSlot> {
  return toDeviceSlots(parseWorkloadsArray(manifestJson))
}

export function parseDeviceSlotsForWorkload(
  manifestJson: string | null,
  workloadId: string,
): Map<string, DeviceSlot> {
  const match = parseWorkloadsArray(manifestJson).find((w) => w.id === workloadId)
  return match ? toDeviceSlots([match]) : new Map()
}

export function deviceSlotDeclaredName(rowName: string): string {
  return rowName.replace(/\[\d+]$/, '')
}

export function expandDeviceSlots(
  params: readonly ParsedParameter[],
  slots: ReadonlyMap<string, DeviceSlot>,
): ParsedParameter[] {
  const out: ParsedParameter[] = []
  for (const p of params) {
    const slot = slots.get(p.name)
    const keys = slot ? deviceSlotKeys(slot) : []
    if (keys.length <= 1) {
      out.push(p)
      continue
    }
    keys.forEach((key, index) => {
      out.push({
        ...p,
        name: key,
        displayName: `${p.displayName} ${index + 1}`,
        required: p.required && index === 0,
        default: index === 0 ? p.default : null,
      })
    })
  }
  return out
}

export function formValuesOf(parameters: Record<string, string | null>): Record<string, string> {
  return Object.fromEntries(Object.entries(parameters).map(([name, value]) => [name, value ?? '']))
}
