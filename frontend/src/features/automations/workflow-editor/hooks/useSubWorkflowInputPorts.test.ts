import { describe, it, expect, beforeEach } from 'vitest'
import { renderHook } from '@testing-library/react'
import { QueryClientProvider } from '@tanstack/react-query'
import React from 'react'
import { queryClient } from '../../../../lib/queryClient'
import { queryKeys } from '../../../../lib/queryKeys'
import { useSubWorkflowInputPorts } from './useSubWorkflowInputPorts'

const wrapper = ({ children }: { children: React.ReactNode }) =>
  React.createElement(QueryClientProvider, { client: queryClient }, children)

describe('useSubWorkflowInputPorts', () => {
  beforeEach(() => {
    queryClient.clear()
  })

  it('returns [] when workflowId is null', () => {
    const { result } = renderHook(() => useSubWorkflowInputPorts(null), { wrapper })
    expect(result.current).toEqual([])
  })

  it('returns [] when workflowId is an empty string', () => {
    const { result } = renderHook(() => useSubWorkflowInputPorts(''), { wrapper })
    expect(result.current).toEqual([])
  })

  it('maps inputParametersJson params to PortInfo, canonicalizing the type', () => {
    const childId = 'child-in-1'
    queryClient.setQueryData(queryKeys.workflow(childId), {
      id: childId,
      name: 'Set a cover',
      inputParametersJson: JSON.stringify([
        { name: 'Cover', displayName: 'Cover', type: 'Device', isRequired: true },
        { name: 'Position', displayName: 'Position', type: 'number', isRequired: true },
      ]),
    })

    const { result } = renderHook(() => useSubWorkflowInputPorts(childId), { wrapper })

    expect(result.current).toHaveLength(2)
    expect(result.current[0]).toMatchObject({ name: 'Cover', type: 'Device', isRequired: true })
    expect(result.current[1]).toMatchObject({ name: 'Position', displayName: 'Position', isRequired: true, type: 'Number' })
  })

  it('keeps a missing, null or blank param type blank, for the validator to report', () => {
    const childId = 'child-in-2'
    queryClient.setQueryData(queryKeys.workflow(childId), {
      id: childId,
      name: 'Untyped input',
      inputParametersJson: JSON.stringify([
        { name: 'absent', displayName: 'Absent', isRequired: false },
        { name: 'null', displayName: 'Null', type: null, isRequired: false },
        { name: 'blank', displayName: 'Blank', type: '', isRequired: false },
      ]),
    })

    const { result } = renderHook(() => useSubWorkflowInputPorts(childId), { wrapper })
    expect(result.current.map((p) => [p.name, p.type])).toEqual([['absent', ''], ['null', ''], ['blank', '']])
  })

  it('returns [] when inputParametersJson is absent', () => {
    const childId = 'child-in-3'
    queryClient.setQueryData(queryKeys.workflow(childId), { id: childId, name: 'No inputs' })

    const { result } = renderHook(() => useSubWorkflowInputPorts(childId), { wrapper })
    expect(result.current).toEqual([])
  })
})
