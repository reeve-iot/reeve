import type { CompletionContext, CompletionResult } from '@codemirror/autocomplete'

export interface ScriptCompletionData {
  globals: { name: string; typeName: string; description: string }[]
  hostMembers: { name: string; signature: string; description: string }[]
  variables: { name: string; type: string }[]
}

export type CompletionKind = 'variable' | 'method' | 'property'

export interface ResolvedOption {
  label: string
  kind: CompletionKind
  detail?: string
  info?: string
  apply?: string
}

export interface ResolvedCompletions {
  from: number
  options: ResolvedOption[]
}

const DICT_KEY = /(?:^|[^\w.])(?:Input|Output)\[("?)(\w*)$/
const HOST_MEMBER = /(?:^|[^\w.])Host\.(\w*)$/
const IDENT_TAIL = /(?:^|[^\w.])([A-Za-z_]\w*)$/

function globalOptions(data: ScriptCompletionData): ResolvedOption[] {
  return data.globals.map((g) => ({
    label: g.name,
    kind: 'variable' as const,
    detail: g.typeName,
    info: g.description,
    apply: g.name,
  }))
}

export function resolveCompletions(
  before: string,
  after: string,
  data: ScriptCompletionData,
  explicit: boolean,
): ResolvedCompletions | null {
  const dict = DICT_KEY.exec(before)
  if (dict) {
    const quoteBefore = dict[1] === '"'
    const partial = dict[2] ?? ''
    const from = before.length - partial.length
    const quoteAfter = after.startsWith('"')
    const bracketAfter = /^"?\s*\]/.test(after)
    const options: ResolvedOption[] = data.variables.map((v) => ({
      label: v.name,
      kind: 'variable',
      detail: v.type,
      apply:
        (quoteBefore ? '' : '"') +
        v.name +
        (quoteAfter ? '' : '"') +
        (bracketAfter ? '' : ']'),
    }))
    return options.length ? { from, options } : null
  }

  const host = HOST_MEMBER.exec(before)
  if (host) {
    const partial = host[1] ?? ''
    const from = before.length - partial.length
    const options: ResolvedOption[] = data.hostMembers.map((m) => ({
      label: m.name,
      kind: m.signature.includes('(') ? 'method' : 'property',
      detail: m.signature,
      info: m.description,
      apply: m.name,
    }))
    return options.length ? { from, options } : null
  }

  const ident = IDENT_TAIL.exec(before)
  if (ident) {
    const from = before.length - ident[1].length
    const options = globalOptions(data)
    return options.length ? { from, options } : null
  }

  if (explicit) {
    const options = globalOptions(data)
    return options.length ? { from: before.length, options } : null
  }

  return null
}

export function makeCsharpCompletionSource(
  dataRef: { current: ScriptCompletionData | null },
) {
  return (ctx: CompletionContext): CompletionResult | null => {
    const data = dataRef.current
    if (!data) return null
    const before = ctx.state.sliceDoc(0, ctx.pos)
    const after = ctx.state.sliceDoc(ctx.pos, Math.min(ctx.state.doc.length, ctx.pos + 3))
    const resolved = resolveCompletions(before, after, data, ctx.explicit)
    if (!resolved || resolved.options.length === 0) return null
    return {
      from: resolved.from,
      options: resolved.options.map((o) => ({
        label: o.label,
        type: o.kind,
        detail: o.detail,
        info: o.info,
        apply: o.apply,
      })),
    }
  }
}
