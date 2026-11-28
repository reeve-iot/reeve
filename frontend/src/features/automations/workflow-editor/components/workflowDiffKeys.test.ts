import { describe, expect, it } from 'vitest'
import {
  canvasPathKey, canvasStackToPath, computeCanvasDiffHighlights, describeCanvasPath, diffItemKey, sameCanvasPath,
} from './workflowDiffKeys'
import type { WorkflowDiffModifiedNode, WorkflowDiffNode } from '../../../../contracts/generated/automations'

const ROOT: never[] = []
const BRANCH = [{ nodeId: 'container-1', subCanvas: 'Then' }]
const OTHER_BRANCH = [{ nodeId: 'container-1', subCanvas: 'Else' }]

describe('canvasPathKey / sameCanvasPath', () => {
  it('says the root canvas and a sub-canvas are different canvases', () => {
    expect(sameCanvasPath(ROOT, BRANCH)).toBe(false)
  })

  it('says two branches of the same container are different canvases', () => {
    expect(sameCanvasPath(BRANCH, OTHER_BRANCH)).toBe(false)
  })

  it('says the same path, rebuilt, is the same canvas', () => {
    expect(sameCanvasPath(BRANCH, [{ nodeId: 'container-1', subCanvas: 'Then' }])).toBe(true)
  })

  it('does not fold a two-step path into a colliding one-step key', () => {
    const twoSteps = [{ nodeId: 'a', subCanvas: 'b' }, { nodeId: 'c', subCanvas: 'd' }]
    const oneStep = [{ nodeId: 'a', subCanvas: 'bc' }]
    expect(canvasPathKey(twoSteps)).not.toBe(canvasPathKey(oneStep))
  })

  it('does not fold a step\'s own id and sub-canvas into a colliding key by dropping the field separator', () => {
    expect(canvasPathKey([{ nodeId: 'a', subCanvas: 'bc' }])).not.toBe(canvasPathKey([{ nodeId: 'ab', subCanvas: 'c' }]))
  })
})

describe('diffItemKey', () => {
  it('gives two different canvases holding the same node id two different keys', () => {
    expect(diffItemKey(ROOT, 'n1')).not.toBe(diffItemKey(BRANCH, 'n1'))
  })

  it('gives the same canvas and id the same key', () => {
    expect(diffItemKey(BRANCH, 'n1')).toBe(diffItemKey([{ nodeId: 'container-1', subCanvas: 'Then' }], 'n1'))
  })
})

describe('canvasStackToPath', () => {
  it('reads the editor stack frames into the diff wire shape', () => {
    const stack = [{ parentNodeId: 'container-1', subCanvasName: 'Then' }]
    expect(canvasStackToPath(stack)).toEqual([{ nodeId: 'container-1', subCanvas: 'Then' }])
  })

  it('is empty at the root, same as an empty stack', () => {
    expect(canvasStackToPath([])).toEqual([])
  })
})

const diffNode = (overrides: Partial<WorkflowDiffNode> = {}): WorkflowDiffNode =>
  ({ id: 'n1', blockTypeId: 'SetDeviceState', name: '', canvasPath: [], ...overrides })

const modifiedNode = (overrides: Partial<WorkflowDiffModifiedNode> = {}): WorkflowDiffModifiedNode =>
  ({ id: 'n1', configChanges: {}, errorPolicyChanged: false, retryPolicyChanged: false, canvasPath: [], changedFields: [], ...overrides })

describe('computeCanvasDiffHighlights', () => {
  it('is empty with no diff yet', () => {
    expect(computeCanvasDiffHighlights(undefined, ROOT, 'A')).toEqual({})
  })

  it('does not let a sub-canvas node bleed into the root canvas view, even sharing an id with a root node', () => {
    const diff = {
      addedNodes: [],
      removedNodes: [diffNode({ id: 'n1', canvasPath: ROOT })],
      modifiedNodes: [modifiedNode({ id: 'n1', canvasPath: BRANCH })],
    }

    expect(computeCanvasDiffHighlights(diff, ROOT, 'A')).toEqual({ n1: 'removed' })
    expect(computeCanvasDiffHighlights(diff, BRANCH, 'A')).toEqual({ n1: 'modified' })
  })

  it('reads addedNodes for side B and removedNodes for side A', () => {
    const diff = { addedNodes: [diffNode({ id: 'n2' })], removedNodes: [diffNode({ id: 'n2' })], modifiedNodes: [] }
    expect(computeCanvasDiffHighlights(diff, ROOT, 'A')).toEqual({ n2: 'removed' })
    expect(computeCanvasDiffHighlights(diff, ROOT, 'B')).toEqual({ n2: 'added' })
  })

  it('leaves out a modified node on a canvas nothing is currently viewing', () => {
    const diff = { addedNodes: [], removedNodes: [], modifiedNodes: [modifiedNode({ canvasPath: OTHER_BRANCH })] }
    expect(computeCanvasDiffHighlights(diff, BRANCH, 'A')).toEqual({})
  })

  it('leaves out a removed or added node on a canvas nothing is currently viewing', () => {
    const diff = { addedNodes: [diffNode({ id: 'n2', canvasPath: BRANCH })], removedNodes: [diffNode({ id: 'n1', canvasPath: BRANCH })], modifiedNodes: [] }
    expect(computeCanvasDiffHighlights(diff, ROOT, 'A')).toEqual({})
    expect(computeCanvasDiffHighlights(diff, ROOT, 'B')).toEqual({})
  })
})

describe('describeCanvasPath', () => {
  it('names the root canvas', () => {
    expect(describeCanvasPath(ROOT)).toBe('the main canvas')
  })

  it('names a sub-canvas by its branch and container', () => {
    expect(describeCanvasPath(BRANCH)).toBe('Then of container-1')
  })

  it('names a nested sub-canvas step by step', () => {
    const nested = [{ nodeId: 'container-1', subCanvas: 'Then' }, { nodeId: 'container-2', subCanvas: 'Body' }]
    expect(describeCanvasPath(nested)).toBe('Then of container-1 → Body of container-2')
  })
})
