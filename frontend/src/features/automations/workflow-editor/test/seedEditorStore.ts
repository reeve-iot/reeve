import { createInitialWorkflowEditorData } from '@reeve-iot/workflow-core'
import type { WorkflowEditorState } from '@reeve-iot/workflow-core'
import { queryClient } from '../../../../lib/queryClient'
import { SERVED_PORT_TYPE_VOCABULARY } from '../../../../test/portTypeVocabulary'
import { portTypeVocabularyQuery, readServedPortTypes } from '../library/portTypes'
import {
  currentWorkflowEditorSession, openWorkflowEditorSession, resetWorkflowEditorStore,
} from '../store/workflowEditorStore'

const SERVED_PORT_TYPES = readServedPortTypes(SERVED_PORT_TYPE_VOCABULARY)

let pristineActions: Partial<WorkflowEditorState> = {}

export function seedWorkflowEditorStore(state: Partial<WorkflowEditorState>): void {
  currentWorkflowEditorSession().store.setState(
    { ...createInitialWorkflowEditorData(), portTypes: SERVED_PORT_TYPES, ...pristineActions, ...state } as WorkflowEditorState,
    true,
  )
  if (state.blockTypes) pristineActions.setBlockTypes?.(state.blockTypes)
}

export function resetWorkflowEditorStoreForTests(): void {
  resetWorkflowEditorStore()
  queryClient.setQueryData(portTypeVocabularyQuery.queryKey, SERVED_PORT_TYPES)
  const { store } = openWorkflowEditorSession(SERVED_PORT_TYPES)
  pristineActions = Object.fromEntries(
    Object.entries(store.getState()).filter(([, value]) => typeof value === 'function'),
  ) as Partial<WorkflowEditorState>
}
