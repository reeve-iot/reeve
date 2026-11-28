import type { ComponentProps } from 'react'
import { BlockNode as LibraryBlockNode, NodePortCustomizationContext } from '@reeve-iot/workflow-mui'
import { EditorStoreBridge } from '../library/EditorStoreBridge'
import { REEVE_PORT_CUSTOMIZATION } from '../library/portCustomization'

export const BlockNode = (props: ComponentProps<typeof LibraryBlockNode>) => (
  <EditorStoreBridge>
    <NodePortCustomizationContext.Provider value={REEVE_PORT_CUSTOMIZATION}>
      <LibraryBlockNode {...props} />
    </NodePortCustomizationContext.Provider>
  </EditorStoreBridge>
)
