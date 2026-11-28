import { Alert } from '@mui/material'
import { describeStoredDocumentFault } from '@reeve-iot/workflow-core'
import type { LoadedDocumentFault } from '@reeve-iot/workflow-core'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'

function describeLoadedDocumentFault(fault: LoadedDocumentFault): string {
  const what = fault.rule === 'undrawable' ? 'The editor cannot draw this workflow' : 'The stored workflow cannot be read'
  return `${what}: ${describeStoredDocumentFault(fault)}.`
}

export function LoadedDocumentFaultNotice({ overlay = false }: { overlay?: boolean }) {
  const fault = useWorkflowEditorStore((state) => state.loadedDocumentFault)
  if (!fault) return null
  return (
    <Alert
      severity="error"
      data-testid="loaded-document-fault"
      sx={overlay ? { position: 'absolute', top: 8, left: 8, right: 8, zIndex: 5 } : { borderRadius: 0, flexShrink: 0 }}
    >
      {describeLoadedDocumentFault(fault)}
    </Alert>
  )
}
