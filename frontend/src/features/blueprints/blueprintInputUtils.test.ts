import { describe, expect, it } from 'vitest'
import type { BlueprintInputDefinition } from '../../contracts/blueprintContracts'
import { areBindingsComplete, contentHoldsScriptBlock, initialBindings, scriptApprovalAsked } from './blueprintInputUtils'
import { ApiError } from '../../lib/apiErrors'

const OPTIONAL_RATE: BlueprintInputDefinition = {
  name: 'rate',
  label: 'Rate',
  required: false,
  selector: { type: 'number' },
}

describe('areBindingsComplete', () => {
  it('refuses a number input whose text is not a number, even an optional one', () => {
    expect(areBindingsComplete([OPTIONAL_RATE], { rate: Number.NaN })).toBe(false)
  })

  it('accepts an optional number input left empty', () => {
    expect(areBindingsComplete([OPTIONAL_RATE], { rate: null })).toBe(true)
  })
})

describe('contentHoldsScriptBlock', () => {
  const content = (definition: unknown) =>
    JSON.stringify({ name: 'x', definitionJson: JSON.stringify(definition) })

  it('finds a C# script node in a nested canvas', () => {
    expect(contentHoldsScriptBlock(content({
      nodes: [{ id: 'loop', blockTypeId: 'ForEach', subCanvases: { body: { nodes: [{ id: 's', blockTypeId: 'CSharpScript' }] } } }],
    }))).toBe(true)
  })

  it('finds a C# script node written in PascalCase or under the type alias', () => {
    expect(contentHoldsScriptBlock(content({
      Nodes: [{ Id: 'loop', BlockTypeId: 'ForEach', SubCanvases: { body: { Nodes: [{ Id: 's', Type: 'CSharpScript' }] } } }],
    }))).toBe(true)
  })

  it('does not count a privileged plugin block as a C# script', () => {
    expect(contentHoldsScriptBlock(content({ nodes: [{ id: 'p', blockTypeId: 'acme.shell' }] }))).toBe(false)
  })

  it('answers false for content it cannot read', () => {
    expect(contentHoldsScriptBlock('not json')).toBe(false)
    expect(contentHoldsScriptBlock(null)).toBe(false)
  })
})

describe('scriptApprovalAsked', () => {
  it('reads the script nodes from an approval-required refusal', () => {
    expect(scriptApprovalAsked(new ApiError('Forbidden', 403, 'script_approval_required', { scriptNodeIds: ['chosen'] })))
      .toEqual(['chosen'])
  })

  it('answers null for any other refusal', () => {
    expect(scriptApprovalAsked(new ApiError('Forbidden', 403))).toBeNull()
    expect(scriptApprovalAsked(new Error('boom'))).toBeNull()
  })
})

describe('initialBindings', () => {
  const inputs: BlueprintInputDefinition[] = [
    { name: 'on', label: 'On', default: true, selector: { type: 'boolean' } },
    { name: 'off', label: 'Off', default: false, selector: { type: 'boolean' } },
    { name: 'level', label: 'Level', default: 0, selector: { type: 'number' } },
    { name: 'window', label: 'Window', default: { start: '08:00', end: '09:00' }, selector: { type: 'time_range' } },
    { name: 'flag', label: 'Flag', required: true, selector: { type: 'boolean' } },
    { name: 'plain', label: 'Plain', selector: { type: 'room' } },
    { name: 'nulled', label: 'Nulled', default: null, selector: { type: 'room' } },
  ]

  it('takes every declared default with its native type and leaves inputs without one unset', () => {
    expect(initialBindings(inputs)).toEqual({
      on: true,
      off: false,
      level: 0,
      window: { start: '08:00', end: '09:00' },
      flag: false,
    })
  })

  it('treats a prior null as missing', () => {
    expect(initialBindings(inputs, { on: null, flag: null, level: null })).toMatchObject({ on: true, flag: false, level: 0 })
  })

  it('lets a prior value win over the default, including a falsy one', () => {
    expect(initialBindings(inputs, { on: false, level: 3, plain: 'x' })).toMatchObject({
      on: false,
      level: 3,
      plain: 'x',
    })
  })
})
