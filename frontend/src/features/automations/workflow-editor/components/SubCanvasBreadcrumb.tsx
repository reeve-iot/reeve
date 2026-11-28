import { SubCanvasBreadcrumb as LibrarySubCanvasBreadcrumb } from '@reeve-iot/workflow-mui'
import { EditorStoreBridge } from '../library/EditorStoreBridge'

export const SubCanvasBreadcrumb = () => (
  <EditorStoreBridge>
    <LibrarySubCanvasBreadcrumb />
  </EditorStoreBridge>
)
