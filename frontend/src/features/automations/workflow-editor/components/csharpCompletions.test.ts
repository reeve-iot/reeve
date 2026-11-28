import { describe, it, expect } from 'vitest'
import { resolveCompletions, type ScriptCompletionData } from './csharpCompletions'

const data: ScriptCompletionData = {
  globals: [
    { name: 'Input', typeName: 'IReadOnlyDictionary<string, object?>', description: 'Incoming values.' },
    { name: 'Host', typeName: 'IScriptHostServices', description: 'Curated host facade.' },
    { name: 'Logger', typeName: 'ILogger', description: 'Workflow logger.' },
  ],
  hostMembers: [
    { name: 'ControlDeviceAsync', signature: 'Task ControlDeviceAsync(Guid id, ...)', description: 'Send a command.' },
    { name: 'OwnerUserId', signature: 'Guid OwnerUserId', description: 'The owning user.' },
  ],
  variables: [
    { name: 'DoorSensor', type: 'Boolean' },
    { name: 'Temperature', type: 'Number' },
  ],
}

describe('resolveCompletions — Input/Output dictionary keys', () => {
  it('suggests variable names with no quote typed and inserts a full quoted key + closing bracket', () => {
    const before = 'var x = Input['
    const res = resolveCompletions(before, '', data, false)
    expect(res).not.toBeNull()
    expect(res!.from).toBe(before.length)
    expect(res!.options.map((o) => o.label)).toEqual(['DoorSensor', 'Temperature'])
    expect(res!.options[0].apply).toBe('"DoorSensor"]')
    expect(res!.options[0].kind).toBe('variable')
    expect(res!.options[0].detail).toBe('Boolean')
  })

  it('handles an already-typed opening quote + partial (from points at the partial, no leading quote re-inserted)', () => {
    const before = 'Input["Door'
    const res = resolveCompletions(before, '', data, false)
    expect(res!.from).toBe('Input["'.length)
    expect(res!.options[0].apply).toBe('DoorSensor"]')
  })

  it('does not duplicate an existing closing quote/bracket', () => {
    const res = resolveCompletions('Input[', '"]', data, false)
    expect(res!.options[0].apply).toBe('"DoorSensor')
  })

  it('works for Output[ too', () => {
    const res = resolveCompletions('Output[', '', data, false)
    expect(res!.options[0].apply).toBe('"DoorSensor"]')
  })
})

describe('resolveCompletions — Host. members', () => {
  it('suggests host members after Host.', () => {
    const before = 'await Host.'
    const res = resolveCompletions(before, '', data, false)
    expect(res!.from).toBe(before.length)
    expect(res!.options.map((o) => o.label)).toEqual(['ControlDeviceAsync', 'OwnerUserId'])
  })

  it('marks a member with parens in its signature as a method, otherwise property', () => {
    const res = resolveCompletions('Host.', '', data, false)
    expect(res!.options.find((o) => o.label === 'ControlDeviceAsync')!.kind).toBe('method')
    expect(res!.options.find((o) => o.label === 'OwnerUserId')!.kind).toBe('property')
  })

  it('puts the signature in detail and the description in info', () => {
    const res = resolveCompletions('Host.Cont', '', data, false)
    const m = res!.options.find((o) => o.label === 'ControlDeviceAsync')!
    expect(m.detail).toBe('Task ControlDeviceAsync(Guid id, ...)')
    expect(m.info).toBe('Send a command.')
    expect(res!.from).toBe('Host.'.length)
  })

  it('does NOT treat a non-standalone Host token as the facade (e.g. MyHost.)', () => {
    const res = resolveCompletions('MyHost.', '', data, false)
    expect(res).toBeNull()
  })
})

describe('resolveCompletions — bare identifier -> globals', () => {
  it('suggests globals when typing a bare identifier', () => {
    const before = 'var y = Inp'
    const res = resolveCompletions(before, '', data, false)
    expect(res!.from).toBe('var y = '.length)
    expect(res!.options.map((o) => o.label)).toEqual(['Input', 'Host', 'Logger'])
    expect(res!.options[0].kind).toBe('variable')
  })

  it('does not suggest globals immediately after a dot', () => {
    expect(resolveCompletions('something.Inp', '', data, false)).toBeNull()
  })

  it('offers all globals on an explicit request at a boundary', () => {
    const res = resolveCompletions('var z = ', '', data, true)
    expect(res!.from).toBe('var z = '.length)
    expect(res!.options.map((o) => o.label)).toEqual(['Input', 'Host', 'Logger'])
  })
})

describe('resolveCompletions — guards', () => {
  it('returns null when there is no trigger and not explicit', () => {
    expect(resolveCompletions('   ', '', data, false)).toBeNull()
  })

  it('returns null when the relevant data list is empty', () => {
    const empty: ScriptCompletionData = { globals: [], hostMembers: [], variables: [] }
    expect(resolveCompletions('Host.', '', empty, false)).toBeNull()
    expect(resolveCompletions('Input[', '', empty, false)).toBeNull()
    expect(resolveCompletions('Inp', '', empty, false)).toBeNull()
  })

  it('returns null on a digit-led token (not a valid C# identifier start)', () => {
    expect(resolveCompletions('var n = 123', '', data, false)).toBeNull()
  })

  it('returns null for member access on a global (e.g. Input.Foo)', () => {
    expect(resolveCompletions('Input.Foo', '', data, false)).toBeNull()
  })
})

import { makeCsharpCompletionSource } from './csharpCompletions'
import type { CompletionContext } from '@codemirror/autocomplete'

function fakeCtx(doc: string, pos: number, explicit = false): CompletionContext {
  return {
    pos,
    explicit,
    state: {
      doc: { length: doc.length },
      sliceDoc: (from: number, to: number) => doc.slice(from, to),
    },
  } as unknown as CompletionContext
}

describe('makeCsharpCompletionSource', () => {
  it('returns null when the data ref is empty (metadata not loaded yet)', () => {
    const source = makeCsharpCompletionSource({ current: null })
    expect(source(fakeCtx('Host.', 5))).toBeNull()
  })

  it('maps resolved options into a CM CompletionResult (kind -> type)', () => {
    const source = makeCsharpCompletionSource({ current: data })
    const doc = 'await Host.'
    const result = source(fakeCtx(doc, doc.length))
    expect(result).not.toBeNull()
    expect(result!.from).toBe(doc.length)
    expect(result!.options[0]).toMatchObject({
      label: 'ControlDeviceAsync',
      type: 'method',
      detail: 'Task ControlDeviceAsync(Guid id, ...)',
    })
  })

  it('returns null when nothing matches', () => {
    const source = makeCsharpCompletionSource({ current: data })
    expect(source(fakeCtx('   ', 3))).toBeNull()
  })
})
