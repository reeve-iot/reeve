import { PortValueEditor as LibraryPortValueEditor } from '@reeve-iot/workflow-mui'
import { portValueEditorSeams } from '../library/portValueEditorSeams'

export type { PortEditorMode } from '@reeve-iot/workflow-mui'

export interface PortValueEditorProps {
  fieldName: string
  label: string
  rawValue: unknown
  fieldType?: string
  description?: string
  required?: boolean
  onChange: (value: string | number | boolean | null) => void
  hasConnection: boolean
  contextScope?: string
}

export const PortValueEditor = ({ contextScope, ...props }: PortValueEditorProps) => (
  <LibraryPortValueEditor {...props} {...portValueEditorSeams(contextScope)} />
)
