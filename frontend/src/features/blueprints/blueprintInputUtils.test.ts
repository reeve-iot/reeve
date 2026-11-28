import { describe, expect, it } from 'vitest'
import type { BlueprintInputDefinition } from '../../contracts/blueprintContracts'
import { areBindingsComplete, contentHoldsScriptBlock, scriptApprovalAsked } from './blueprintInputUtils'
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
