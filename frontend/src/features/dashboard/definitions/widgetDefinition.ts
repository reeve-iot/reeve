import type { ComponentType } from 'react'
import type { SvgIconProps } from '@mui/material/SvgIcon'
import type { SvgIconComponent } from '@mui/icons-material'
import type { apiClient } from '../../../lib/api'
import type { RemovedTarget } from '../removedTargets'
import type { Widget } from '../types'

export type WidgetCategory = 'Energy' | 'Climate' | 'Security' | 'Status' | 'Helpers' | 'Custom'

export type PermissionCheck = (...codes: string[]) => boolean

export interface PickerSources {
  scenes: Awaited<ReturnType<typeof apiClient.scenes.list>> | undefined
  rooms: Awaited<ReturnType<typeof apiClient.rooms.list>> | undefined
  helpers: Awaited<ReturnType<typeof apiClient.helpers.list>> | undefined
}

export interface WidgetPickerTile<W extends Widget> {
  name: string
  icon: SvgIconComponent
  color?: SvgIconProps['color']
  category: WidgetCategory
  create: (id: string, sources: PickerSources) => W
}

export interface SettingsFormProps<W extends Widget> {
  draft: W
  onChange: (next: W) => void
  removedDeviceIds?: ReadonlySet<string>
}

export interface WidgetDefinition<W extends Widget> {
  picker: WidgetPickerTile<W> | null
  Component: ComponentType<{ widget: W; isEditMode: boolean; readOnly: boolean }>
  SettingsForm: ComponentType<SettingsFormProps<W>>
  names: (widget: W, target: RemovedTarget) => boolean
  describeRemoved: (widget: W, targets: readonly RemovedTarget[]) => string
  visibleTo?: (can: PermissionCheck) => boolean
}
