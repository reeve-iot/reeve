import { useContext } from 'react'
import type { ReactNode } from 'react'
import {
  PortTypeRegistryContext, WorkflowEditorStoreContext, WorkflowReferenceResolverContext,
} from '@reeve-iot/workflow-core'
import { EditorColorsContext } from '@reeve-iot/workflow-mui'
import { currentWorkflowEditorSession, useEditorPortTypes } from '../store/workflowEditorStore'
import { useEditorColors } from '../components/editorColors'
import { useReeveWorkflowReference } from './workflowReferenceResolver'

export function EditorStoreBridge({ children }: { children: ReactNode }) {
  const store = useContext(WorkflowEditorStoreContext) ?? currentWorkflowEditorSession().store
  const portTypes = useEditorPortTypes()
  const colors = useEditorColors()
  return (
    <WorkflowEditorStoreContext.Provider value={store}>
      <PortTypeRegistryContext.Provider value={portTypes}>
        <EditorColorsContext.Provider value={colors}>
          <WorkflowReferenceResolverContext.Provider value={useReeveWorkflowReference}>
            {children}
          </WorkflowReferenceResolverContext.Provider>
        </EditorColorsContext.Provider>
      </PortTypeRegistryContext.Provider>
    </WorkflowEditorStoreContext.Provider>
  )
}
