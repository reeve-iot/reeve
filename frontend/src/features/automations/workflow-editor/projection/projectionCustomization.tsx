import type { ConfigProjectionControlContext, MappingCustomization, ProjectionControlContext } from '@reeve-iot/workflow-mui'
import { ExpressionProjectionControl } from './ExpressionProjectionControl'
import { WireProjectionControl } from './WireProjectionControl'

function renderMappingProjectionControl(context: ProjectionControlContext) {
  if (context.placement === 'wire') return <WireProjectionControl context={context} />
  return (
    <ExpressionProjectionControl
      nodeId={context.targetNodeId}
      portName={context.inputName}
      jsonOutputs={context.jsonOutputs.map((o) => ({ sourceNodeId: context.sourceNodeId, name: o.name, type: o.type }))}
      expressionBody={context.expressionBody}
      onExpressionChange={context.onExpressionChange}
      targetType={context.targetType}
    />
  )
}

export const REEVE_MAPPING_CUSTOMIZATION: MappingCustomization = {
  renderProjectionControl: renderMappingProjectionControl,
}

export function renderConfigProjectionControl(context: ConfigProjectionControlContext) {
  return (
    <ExpressionProjectionControl
      nodeId={context.node.id}
      portName={context.fieldName}
      jsonOutputs={context.jsonOutputs}
      expressionBody={context.expressionBody}
      onExpressionChange={context.onExpressionChange}
      targetType={context.targetType}
    />
  )
}
