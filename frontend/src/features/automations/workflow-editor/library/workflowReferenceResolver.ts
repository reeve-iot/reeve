import type { WorkflowParameterPorts, WorkflowReferenceResolver } from '@reeve-iot/workflow-core'
import { useSubWorkflowInputPorts } from '../hooks/useSubWorkflowInputPorts'
import { useSubWorkflowOutputPorts } from '../hooks/useSubWorkflowOutputPorts'

export const useReeveWorkflowReference: WorkflowReferenceResolver = (workflowId): WorkflowParameterPorts => ({
  inputs: useSubWorkflowInputPorts(workflowId),
  outputs: useSubWorkflowOutputPorts(workflowId),
})
