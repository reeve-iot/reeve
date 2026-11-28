export interface SampleSuggestion {
  path: string
  type: string | undefined
  mode: 'jsonText' | undefined
  preview: string
}

export type SampleReading =
  | { ok: true; suggestions: SampleSuggestion[]; truncated: boolean }
  | { ok: false; message: string }

const MAX_DEPTH = 4
const MAX_SUGGESTIONS = 40
const IDENTIFIER = /^[A-Za-z_][A-Za-z0-9_]*$/
const DATE_TIME = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:\d{2})$/

function memberSegment(name: string): string {
  return IDENTIFIER.test(name) ? `.${name}` : `['${name.replaceAll('\\', '\\\\').replaceAll("'", "\\'")}']`
}

const preview = (value: unknown): string => {
  const text = JSON.stringify(value)
  return text.length > 40 ? `${text.slice(0, 37)}...` : text
}

function scalarTerm(value: unknown): string | undefined {
  if (typeof value === 'boolean') return 'Boolean'
  if (typeof value === 'number') return Number.isSafeInteger(value) ? 'Int' : 'Number'
  if (typeof value === 'string') return DATE_TIME.test(value) ? 'DateTime' : 'String'
  return undefined
}

function collectionTerm(items: readonly unknown[]): string | undefined {
  const terms = new Set<string>()
  let sawNull = false
  for (const item of items) {
    if (item === null) { sawNull = true; continue }
    const term = scalarTerm(item)
    if (term === undefined) return undefined
    terms.add(term)
  }
  if (terms.size === 2 && terms.has('Int') && terms.has('Number')) terms.delete('Int')
  if (terms.size !== 1) return undefined
  const [element] = terms
  return `Collection<${element}${sawNull ? '?' : ''}>`
}

export function suggestFromSample(text: string): SampleReading {
  let sample: unknown
  try {
    sample = JSON.parse(text)
  } catch (error) {
    return { ok: false, message: `The sample is not valid JSON: ${error instanceof Error ? error.message : String(error)}` }
  }

  const suggestions: SampleSuggestion[] = []
  let truncated = false
  const add = (suggestion: SampleSuggestion) => {
    if (suggestions.length >= MAX_SUGGESTIONS) { truncated = true; return }
    suggestions.push(suggestion)
  }

  const visit = (value: unknown, path: string, depth: number) => {
    if (Array.isArray(value)) {
      add({ path: `${path}[*]`, type: collectionTerm(value), mode: undefined, preview: preview(value) })
      add({ path, type: 'String', mode: 'jsonText', preview: preview(value) })
      if (depth < MAX_DEPTH) visitElements(value, path)
      return
    }
    if (typeof value === 'object' && value !== null) {
      add({ path, type: 'String', mode: 'jsonText', preview: preview(value) })
      if (depth >= MAX_DEPTH) return
      for (const [name, member] of Object.entries(value)) visit(member, `${path}${memberSegment(name)}`, depth + 1)
      return
    }
    add({ path, type: scalarTerm(value), mode: undefined, preview: preview(value) })
  }

  const visitElements = (items: readonly unknown[], path: string) => {
    const names = new Set<string>()
    for (const item of items) {
      if (typeof item === 'object' && item !== null && !Array.isArray(item)) Object.keys(item).forEach((name) => names.add(name))
    }
    for (const name of names) {
      const values = items.flatMap((item) =>
        typeof item === 'object' && item !== null && !Array.isArray(item) && Object.hasOwn(item, name) ? [(item as Record<string, unknown>)[name]] : [])
      add({ path: `${path}[*]${memberSegment(name)}`, type: collectionTerm(values), mode: undefined, preview: preview(values) })
    }
  }

  visit(sample, '$', 0)
  return { ok: true, suggestions, truncated }
}
