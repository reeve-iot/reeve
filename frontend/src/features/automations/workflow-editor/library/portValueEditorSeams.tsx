import type { PortValueEditorProps } from '@reeve-iot/workflow-mui'
import { ReeveExpressionEditor } from './ReeveExpressionEditor'
import { SceneValueEditor } from './SceneValueEditor'
import { DeviceValueEditor } from './DeviceValueEditor'
import { isDeviceTerm } from '../../deviceSubtypes'

export type PortValueEditorSeams = Pick<PortValueEditorProps, 'renderTypeEditor' | 'renderExpressionEditor'>

export function portValueEditorSeams(contextScope = 'global'): PortValueEditorSeams {
  return {
    renderTypeEditor: (context) => {
      if (context.fieldType === 'Scene') return <SceneValueEditor {...context} />
      return isDeviceTerm(context.fieldType) ? <DeviceValueEditor {...context} /> : null
    },
    renderExpressionEditor: (context) => <ReeveExpressionEditor {...context} contextScope={contextScope} />,
  }
}
