import { describe, it, expect } from 'vitest'
import { parseCallStack, callBlockSite } from './callStack'

const frame = { node: 'outer/inner@branch', workflowId: 'wf-2', versionId: 'v-2' }

describe('parseCallStack', () => {
  it('reads the calls of an engine run, outermost first', () => {
    const inner = { ...frame, workflowId: 'wf-3' }

    expect(parseCallStack(JSON.stringify([frame, inner]))).toEqual({ kind: 'frames', frames: [frame, inner] })
  })

  it('reads the names of a 1.x run', () => {
    expect(parseCallStack('["Parent","Child"]')).toEqual({ kind: 'names', names: ['Parent', 'Child'] })
  })

  it.each([null, undefined, '', 'not json', '{"node":"a"}', '[{"node":"a"}]', '[1]'])(
    'answers null for %s',
    (text) => {
      expect(parseCallStack(text)).toBeNull()
    },
  )
})

describe('callBlockSite', () => {
  it('reads the canvas of a call block from its path', () => {
    expect(callBlockSite('call')).toEqual({ canvasPath: [], id: 'call' })
    expect(callBlockSite('loop/call@Body')).toEqual({ canvasPath: [{ nodeId: 'loop', branchName: 'Body' }], id: 'call' })
  })

  it('reads a call made inside a called workflow by the canvas of that workflow', () => {
    expect(callBlockSite('loop/outer@Body/branch@callee/call@Then'))
      .toEqual({ canvasPath: [{ nodeId: 'branch', branchName: 'Then' }], id: 'call' })
  })
})
