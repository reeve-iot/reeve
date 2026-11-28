import type { WorkflowNode } from '@reeve-iot/workflow-core'
import { useSubWorkflowInputPorts } from '../hooks/useSubWorkflowInputPorts'
import { channelAtomOfTerm, propertyArgumentOfTerm } from '../../propertyTargets'
import { PropertyLiteralInput } from './PropertyTargetSection'

export function SubWorkflowPropertyArguments({ node }: { node: WorkflowNode }) {
  const workflowId = node.configuration['WorkflowId']
  const inputs = useSubWorkflowInputPorts(typeof workflowId === 'string' ? workflowId : null)

  return inputs.flatMap((port) => {
    const argument = propertyArgumentOfTerm(port.type)
    return argument === null ? [] : [
      <PropertyLiteralInput
        key={port.name}
        node={node}
        input={port.name}
        label={port.displayName}
        fixedArgument={argument}
        channel={channelAtomOfTerm(port.type)}
        testIdPrefix={`subworkflow-argument-${port.name}`}
        sectionTestId={`subworkflow-argument-${port.name}-section`}
      />,
    ]
  })
}
