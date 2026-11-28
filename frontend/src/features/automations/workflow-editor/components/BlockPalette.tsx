import { useCallback } from 'react'
import type { BlockTypeDescriptor } from '@reeve-iot/workflow-core'
import type { BlockLock } from '@reeve-iot/workflow-mui'
import { BlockPalette as LibraryBlockPalette } from '@reeve-iot/workflow-mui'
import { EditorStoreBridge } from '../library/EditorStoreBridge'
import { hasPermission, useAuthStore, useIsCapabilityOn } from '../../../auth/authStore'
import { isScriptBlockId, SCRIPTING_SWITCHED_OFF_TOOLTIP } from '../../scriptingSwitch'

const SCRIPTING_PERMISSION = 'workflows.scripting'
const SCRIPTING_TOOLTIP =
  'This block requires the Scripting permission (workflows.scripting). Contact an administrator to have it granted.'
const EMPTY_PERMISSIONS: string[] = []

export const BlockPalette = () => {
  const permissions = useAuthStore((state) => state.user?.permissions ?? EMPTY_PERMISSIONS)
  const canUseScripting = hasPermission(SCRIPTING_PERMISSION, permissions)

  const scriptingSwitchedOn = useIsCapabilityOn('cSharpScripting')

  const isBlockLocked = useCallback(
    (blockType: BlockTypeDescriptor): BlockLock | null => {
      if (!isScriptBlockId(blockType.blockTypeId)) return null
      if (!scriptingSwitchedOn) return { reason: SCRIPTING_SWITCHED_OFF_TOOLTIP }
      return canUseScripting ? null : { reason: SCRIPTING_TOOLTIP }
    },
    [canUseScripting, scriptingSwitchedOn],
  )

  return (
    <EditorStoreBridge>
      <LibraryBlockPalette isBlockLocked={isBlockLocked} />
    </EditorStoreBridge>
  )
}
