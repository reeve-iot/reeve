import { useMemo, useState } from 'react'
import type { ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Typography from '@mui/material/Typography'
import { PortTypeRegistryContext, WorkflowEditorStoreContext } from '@reeve-iot/workflow-core'
import { portTypeVocabularyQuery } from './portTypes'
import {
  createWorkflowEditorStore, openWorkflowEditorSession, useEditorPortTypes,
} from '../store/workflowEditorStore'

export function PortTypeVocabularyGate({ children, onClose }: { children: ReactNode; onClose?: () => void }) {
  const vocabulary = useQuery(portTypeVocabularyQuery)
  const session = useMemo(() => (vocabulary.data ? openWorkflowEditorSession(vocabulary.data) : null), [vocabulary.data])

  if (session) {
    return (
      <WorkflowEditorStoreContext.Provider value={session.store}>
        <PortTypeRegistryContext.Provider value={session.portTypes}>{children}</PortTypeRegistryContext.Provider>
      </WorkflowEditorStoreContext.Provider>
    )
  }
  const wayBack = onClose ? (
    <Button color="inherit" size="small" onClick={onClose} data-testid="workflow-editor-close">Close</Button>
  ) : null
  if (vocabulary.isError) {
    return (
      <Alert
        severity="error"
        data-testid="workflow-editor-unavailable"
        action={
          <Box sx={{ display: 'flex', gap: 1 }}>
            {wayBack}
            <Button color="inherit" size="small" onClick={() => void vocabulary.refetch()} disabled={vocabulary.isFetching}>
              Retry
            </Button>
          </Box>
        }
      >
        <Typography variant="body2" sx={{ fontWeight: 600 }}>The workflow editor is unavailable</Typography>
        <Typography variant="body2">
          It could not read the port types this server accepts: {vocabulary.error.message}
        </Typography>
      </Alert>
    )
  }
  return (
    <Box
      data-testid="workflow-editor-vocabulary-loading"
      sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', gap: 2, p: 3 }}
    >
      <CircularProgress size={24} aria-label="Reading the port types this server accepts" />
      {wayBack}
    </Box>
  )
}

function OwnStore({ children }: { children: ReactNode }) {
  const portTypes = useEditorPortTypes()
  const [store] = useState(() => createWorkflowEditorStore(portTypes))
  return <WorkflowEditorStoreContext.Provider value={store}>{children}</WorkflowEditorStoreContext.Provider>
}

export function WorkflowEditorStoreProvider({ children }: { children: ReactNode }) {
  return (
    <PortTypeVocabularyGate>
      <OwnStore>{children}</OwnStore>
    </PortTypeVocabularyGate>
  )
}
