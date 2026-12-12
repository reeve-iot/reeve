export const RESOURCE_AXES = ['requestsCpu', 'requestsMemory', 'limitsCpu', 'limitsMemory'] as const
export type ResourceAxis = (typeof RESOURCE_AXES)[number]

export const RESOURCE_AXIS_LABELS: Record<ResourceAxis, string> = {
  requestsCpu: 'CPU request',
  requestsMemory: 'Memory request',
  limitsCpu: 'CPU limit',
  limitsMemory: 'Memory limit',
}

const MAX_CPU_MILLICORES = 64_000
const MIN_MEMORY_BYTES = 6 * 1024 * 1024
const MAX_MEMORY_BYTES = 1024 ** 4

const STRICT = /^\+?(\d+(?:\.\d+)?)(m|k|M|G|T|P|E|Ki|Mi|Gi|Ti|Pi|Ei)?$/

const MEMORY_FACTORS: Record<string, number> = {
  '': 1,
  Ki: 1024,
  Mi: 1024 ** 2,
  Gi: 1024 ** 3,
  Ti: 1024 ** 4,
  Pi: 1024 ** 5,
  Ei: 1024 ** 6,
  k: 1e3,
  M: 1e6,
  G: 1e9,
  T: 1e12,
  P: 1e15,
  E: 1e18,
}

function isWhole(value: number): boolean {
  return Number.isFinite(value) && Math.abs(value - Math.round(value)) < 1e-9
}

function validateCpuQuantity(value: string, suffix: string, magnitude: number): string | null {
  if (suffix !== '' && suffix !== 'm') return `'${value}' is not a CPU unit — use '250m' or '2'.`
  const millicores = suffix === 'm' ? magnitude : magnitude * 1000
  if (!isWhole(millicores)) return 'CPU cannot be finer than one millicore.'
  if (millicores <= 0) return 'CPU must be greater than zero.'
  if (millicores > MAX_CPU_MILLICORES) return `At most ${MAX_CPU_MILLICORES / 1000} cores.`
  return null
}

function validateMemoryQuantity(suffix: string, magnitude: number): string | null {
  if (suffix === 'm') return `The 'm' suffix means a fraction of a byte — use '512Mi' instead.`
  const bytes = magnitude * MEMORY_FACTORS[suffix]
  if (!isWhole(bytes)) return 'Memory must be a whole number of bytes.'
  if (bytes < MIN_MEMORY_BYTES) return `At least ${MIN_MEMORY_BYTES / 1024 / 1024}Mi.`
  if (bytes > MAX_MEMORY_BYTES) return 'At most 1Ti.'
  return null
}

export function validateResourceAxis(axis: ResourceAxis, value: string): string | null {
  if (value.trim() === '') return null

  const match = STRICT.exec(value.trim())
  const isCpu = axis === 'requestsCpu' || axis === 'limitsCpu'
  if (!match) {
    return isCpu
      ? `Use whole millicores such as '250m', or a core count such as '2'.`
      : `Use a value such as '512Mi' or '2Gi'.`
  }

  const magnitude = Number(match[1])
  const suffix = match[2] ?? ''

  return isCpu ? validateCpuQuantity(value, suffix, magnitude) : validateMemoryQuantity(suffix, magnitude)
}
