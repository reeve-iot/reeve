import { act, renderHook } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import {
  currentWorkflowEditorSession, openWorkflowEditorSession, resetWorkflowEditorStore, useWorkflowEditorFindings,
  useWorkflowEditorStore,
} from './workflowEditorStore'
import { readServedPortTypes } from '../library/portTypes'
import { SERVED_PORT_TYPE_VOCABULARY } from '../../../../test/portTypeVocabulary'

describe('the editor session', () => {
  it('opens on the first vocabulary, keeps it through a later open, and closes on reset', () => {
    resetWorkflowEditorStore()
    expect(() => currentWorkflowEditorSession()).toThrow(/port-type vocabulary/)

    const served = readServedPortTypes(SERVED_PORT_TYPE_VOCABULARY)
    const opened = openWorkflowEditorSession(served)
    expect(opened.portTypes).toBe(served)
    expect(openWorkflowEditorSession(readServedPortTypes(SERVED_PORT_TYPE_VOCABULARY))).toBe(opened)
    expect(useWorkflowEditorStore.getState()).toBe(opened.store.getState())

    resetWorkflowEditorStore()
    expect(() => useWorkflowEditorStore.getState()).toThrow(/port-type vocabulary/)
    expect(openWorkflowEditorSession(served).store).not.toBe(opened.store)
  })
})

describe('the editor findings', () => {
  it('are graded again when the document changes, and not when only the view does', () => {
    resetWorkflowEditorStore()
    openWorkflowEditorSession(readServedPortTypes(SERVED_PORT_TYPE_VOCABULARY))
    const grade = vi.fn(() => [])
    useWorkflowEditorStore.setState({ validateWorkflowFindings: grade })
    const { result } = renderHook(() => useWorkflowEditorFindings())
    const first = result.current
    const graded = grade.mock.calls.length

    act(() => useWorkflowEditorStore.setState({ pan: { x: 40, y: 10 }, zoom: 2, selectedNodeId: 'any' }))
    expect(grade).toHaveBeenCalledTimes(graded)
    expect(result.current).toBe(first)

    act(() => useWorkflowEditorStore.setState({
      nodes: [{ id: 'added', blockTypeId: 'Log', position: { x: 0, y: 0 }, configuration: {} }],
    }))
    expect(grade.mock.calls.length).toBeGreaterThan(graded)
    expect(result.current).not.toBe(first)
    resetWorkflowEditorStore()
  })

  it('are not graded again when a drag moves only a position, and are when the node itself changes', () => {
    resetWorkflowEditorStore()
    openWorkflowEditorSession(readServedPortTypes(SERVED_PORT_TYPE_VOCABULARY))
    const grade = vi.fn(() => [])
    useWorkflowEditorStore.setState({
      validateWorkflowFindings: grade,
      nodes: [{ id: 'dragged', blockTypeId: 'Log', position: { x: 0, y: 0 }, configuration: {} }],
    })
    const { result } = renderHook(() => useWorkflowEditorFindings())
    const first = result.current
    const graded = grade.mock.calls.length

    act(() => useWorkflowEditorStore.getState().updateNodePosition('dragged', { x: 30, y: 40 }))
    act(() => useWorkflowEditorStore.getState().updateNodePosition('dragged', { x: 31, y: 42 }))
    expect(grade).toHaveBeenCalledTimes(graded)
    expect(result.current).toBe(first)

    act(() => useWorkflowEditorStore.getState().updateNodeConfig('dragged', { message: 'changed' }))
    expect(grade.mock.calls.length).toBeGreaterThan(graded)
    expect(result.current).not.toBe(first)
    resetWorkflowEditorStore()
  })
})
