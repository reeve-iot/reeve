import { useDashboardStore } from '../store/dashboardStore'

export function useEditMode() {
  const isEditMode = useDashboardStore((state) => state.isEditMode)
  const enterEditMode = useDashboardStore((state) => state.enterEditMode)
  const exitEditMode = useDashboardStore((state) => state.exitEditMode)
  const isDirty = useDashboardStore((state) => state.isDirty)

  return {
    isEditMode,
    enterEditMode,
    exitEditMode,
    isDirty,
  }
}
