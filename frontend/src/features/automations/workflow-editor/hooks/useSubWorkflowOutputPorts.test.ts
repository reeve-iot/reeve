import { describe, it, expect, beforeEach } from 'vitest'
import { renderHook } from '@testing-library/react'
import { QueryClientProvider } from '@tanstack/react-query'
import React from 'react'
import { queryClient } from '../../../../lib/queryClient'
import { queryKeys } from '../../../../lib/queryKeys'
import { useSubWorkflowOutputPorts } from './useSubWorkflowOutputPorts'

const wrapper = ({ children }: { children: React.ReactNode }) =>
  React.createElement(QueryClientProvider, { client: queryClient }, children)

describe('useSubWorkflowOutputPorts', () => {
  beforeEach(() => {
    queryClient.clear()
  })

  it('returns [] when workflowId is null', () => {
    const { result } = renderHook(() => useSubWorkflowOutputPorts(null), { wrapper })
    expect(result.current).toEqual([])
  })

  it('returns [] when workflowId is undefined', () => {
    const { result } = renderHook(() => useSubWorkflowOutputPorts(undefined), { wrapper })
    expect(result.current).toEqual([])
  })

  it('returns [] when workflowId is an empty string', () => {
    const { result } = renderHook(() => useSubWorkflowOutputPorts(''), { wrapper })
    expect(result.current).toEqual([])
  })

  it('maps outputParametersJson params to PortInfo, canonicalizing the type', () => {
    const childId = 'child-wf-1'
    queryClient.setQueryData(queryKeys.workflow(childId), {
      id: childId,
      name: 'Child Workflow',
      outputParametersJson: JSON.stringify([
        { name: 'result', displayName: 'Result', type: 'number', isRequired: false },
      ]),
    })

    const { result } = renderHook(() => useSubWorkflowOutputPorts(childId), { wrapper })

    expect(result.current).toHaveLength(1)
    expect(result.current[0]).toMatchObject({
      name: 'result',
      displayName: 'Result',
      isRequired: false,
      type: 'Number',
    })
  })

  it('handles multiple params and fills in displayName from name when absent', () => {
    const childId = 'child-wf-2'
    queryClient.setQueryData(queryKeys.workflow(childId), {
      id: childId,
      name: 'Multi-output Child',
      outputParametersJson: JSON.stringify([
        { name: 'score', displayName: 'Score', type: 'Number', isRequired: false },
        { name: 'label', displayName: 'Label', type: 'String', isRequired: true },
        { name: 'raw', type: 'Any', isRequired: false },
      ]),
    })

    const { result } = renderHook(() => useSubWorkflowOutputPorts(childId), { wrapper })

    expect(result.current).toHaveLength(3)
    expect(result.current[0]).toMatchObject({ name: 'score', displayName: 'Score', type: 'Number' })
    expect(result.current[1]).toMatchObject({ name: 'label', displayName: 'Label', type: 'String', isRequired: true })
    expect(result.current[2]).toMatchObject({ name: 'raw', displayName: 'raw', type: 'Any' })
  })

  it('returns [] when outputParametersJson is null', () => {
    const childId = 'child-wf-3'
    queryClient.setQueryData(queryKeys.workflow(childId), {
      id: childId,
      name: 'No outputs',
      outputParametersJson: null,
    })

    const { result } = renderHook(() => useSubWorkflowOutputPorts(childId), { wrapper })
    expect(result.current).toEqual([])
  })

  it('returns [] when outputParametersJson is absent (input-only workflow)', () => {
    const childId = 'child-wf-4'
    queryClient.setQueryData(queryKeys.workflow(childId), {
      id: childId,
      name: 'Input-only workflow',
      inputParametersJson: JSON.stringify([{ name: 'x', displayName: 'X', type: 'Number', isRequired: false }]),
    })

    const { result } = renderHook(() => useSubWorkflowOutputPorts(childId), { wrapper })
    expect(result.current).toEqual([])
  })

  it('keeps a missing, null or blank param type blank, for the validator to report', () => {
    const childId = 'child-wf-5'
    queryClient.setQueryData(queryKeys.workflow(childId), {
      id: childId,
      name: 'Untyped output',
      outputParametersJson: JSON.stringify([
        { name: 'absent', displayName: 'Absent', isRequired: false },
        { name: 'null', displayName: 'Null', type: null, isRequired: false },
        { name: 'blank', displayName: 'Blank', type: '', isRequired: false },
      ]),
    })

    const { result } = renderHook(() => useSubWorkflowOutputPorts(childId), { wrapper })
    expect(result.current.map((p) => [p.name, p.type])).toEqual([['absent', ''], ['null', ''], ['blank', '']])
  })
})
