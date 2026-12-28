import { describe, expect, it } from 'vitest'
import type { BlockTypeDescriptor, WorkflowNode } from '@reeve-iot/workflow-core'
import type { DeviceModelFinding } from '../../../../contracts/alertContracts'
import { canvasOpening, storedBlockTypeId } from './findingCanvas'
import { groupModelFindingsByBlock } from './modelFindingGroups'

const node = (id: string, subCanvases?: WorkflowNode['subCanvases']) =>
  ({ id, blockTypeId: 'SetDeviceState', position: { x: 0, y: 0 }, configuration: {}, subCanvases }) as WorkflowNode

const root: WorkflowNode[] = [
  node('top'),
  node('if1', { Then: { nodes: [node('inner')], edges: [] } }),
]

const finding = (reference: string, severity: 'Error' | 'Warning', message = reference) => ({
  id: crypto.randomUUID(), deviceId: crypto.randomUUID(), objectType: 'workflow', objectId: crypto.randomUUID(), reference,
  code: 'device.channel.missing', message, severity, modelEventId: null, createdAtUtc: '2026-01-01T00:00:00Z', clearedAtUtc: null,
}) as DeviceModelFinding

describe('groupModelFindingsByBlock', () => {
  it('puts findings of one block together and locates the block on its own canvas', () => {
    const groups = groupModelFindingsByBlock([
      finding('node:inner:a', 'Warning'),
      finding('node:top:a', 'Warning'),
      finding('node:inner:b', 'Warning'),
    ], root)

    expect(groups.map((g) => [g.blockId, g.canvasPath, g.findings.length])).toEqual([
      ['inner', [{ nodeId: 'if1', branchName: 'Then' }], 2],
      ['top', [], 1],
    ])
  })

  it('reads a block id that itself contains a colon', () => {
    const colonRoot = [node('import:step'), node('import')]
    const groups = groupModelFindingsByBlock([finding('node:import:step:switch.isOn', 'Error'), finding('node:import:switch.isOn', 'Error')], colonRoot)

    expect(groups.map((g) => [g.blockId, g.findings.length]).sort()).toEqual([['import', 1], ['import:step', 1]])
  })

  it('reads a block id whose colon the backend wrote as a percent code', () => {
    const colonRoot = [node('import:step'), node('import')]
    const groups = groupModelFindingsByBlock([finding('node:import%3Astep:switch.isOn', 'Error'), finding('node:import:switch.isOn', 'Error')], colonRoot)

    expect(groups.map((g) => [g.blockId, g.findings.length]).sort()).toEqual([['import', 1], ['import:step', 1]])
  })

  it('reads a reference as the escaped form of an id even when another id is literally that form', () => {
    const lookalikes = [node('a:b'), node('a%3Ab')]
    const groups = groupModelFindingsByBlock([finding('node:a%3Ab:switch.isOn', 'Error'), finding('node:a%253Ab:switch.isOn', 'Error')], lookalikes)

    expect(groups.map((g) => [g.blockId, g.findings.length]).sort()).toEqual([['a%3Ab', 1], ['a:b', 1]])
  })

  it('names a block that is not in the open document by its unescaped id', () => {
    const [group] = groupModelFindingsByBlock([finding('node:gone%3Ablock:switch.isOn', 'Error')], root)

    expect(group).toMatchObject({ blockId: 'gone:block', canvasPath: null })
  })

  it('lists blocks with an error before blocks with only warnings', () => {
    const groups = groupModelFindingsByBlock([finding('node:top:a', 'Warning'), finding('node:inner:a', 'Error')], root)

    expect(groups.map((g) => g.blockId)).toEqual(['inner', 'top'])
  })

  it('keeps a finding whose block is not in the open document, unlocated', () => {
    const [group] = groupModelFindingsByBlock([finding('node:deleted-since-save:a', 'Error')], root)

    expect(group).toMatchObject({ blockId: 'deleted-since-save', canvasPath: null })
  })

  it('keeps a finding that names no block as its own group', () => {
    const [group] = groupModelFindingsByBlock([finding('input:Light', 'Error')], root)

    expect(group).toMatchObject({ blockId: null, canvasPath: null })
  })
})

describe('storedBlockTypeId', () => {
  const stored = JSON.stringify({ nodes: [node('top'), { ...node('if1'), blockTypeId: 'IfElse', subCanvases: { Then: { nodes: [{ ...node('inner'), blockTypeId: 'Delay' }], edges: [] } } }], edges: [] })

  it('finds a block on the root canvas and below it', () => {
    expect(storedBlockTypeId(stored, 'top')).toBe('SetDeviceState')
    expect(storedBlockTypeId(stored, 'inner')).toBe('Delay')
  })

  it('has no answer for a block the definition lacks or for text that is not a definition', () => {
    expect(storedBlockTypeId(stored, 'gone')).toBeNull()
    expect(storedBlockTypeId('not json', 'top')).toBeNull()
    expect(storedBlockTypeId(undefined, 'top')).toBeNull()
  })
})

describe('canvasOpening refusals', () => {
  const type = (blockTypeId: string, displayName: string) =>
    ({ blockTypeId, displayName, subCanvasNames: ['Then'] }) as unknown as BlockTypeDescriptor
  const container = (displayName?: string) => ({ ...node('if1'), blockTypeId: 'IfElse', displayName }) as WorkflowNode
  const reason = (root: WorkflowNode[], types: BlockTypeDescriptor[]) => {
    const opening = canvasOpening(root, [{ nodeId: 'if1', branchName: 'Else' }], types)
    return opening.opens ? null : opening.reason
  }

  it('names the block by its own name, and as before without one', () => {
    expect(reason([container('Night or day')], [type('IfElse', 'If / Else')])).toBe("'Night or day' declares no branch 'Else'")
    expect(reason([container()], [type('IfElse', 'If / Else')])).toBe("'If / Else' declares no branch 'Else'")
    expect(reason([container('Night or day')], [])).toContain("block 'Night or day' is of type 'IfElse'")
    expect(reason([container()], [])).toContain("block 'if1' is of type 'IfElse'")
  })
})
