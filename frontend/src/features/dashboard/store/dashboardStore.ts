import { create } from 'zustand'
import type { DashboardDefinition, Container, Widget } from '../types'

export interface DashboardStore {
  editingDashboardId: string | null
  isEditMode: boolean
  draftDefinition: DashboardDefinition | null
  isDirty: boolean

  enterEditMode: (dashboardId: string, definition: DashboardDefinition) => void
  exitEditMode: () => void
  splitContainer: (containerId: string, direction: 'rows' | 'columns') => void
  removeContainer: (containerId: string) => void
  resizeChildren: (parentId: string, sizes: number[]) => void
  addWidget: (containerId: string, widget: Widget) => void
  removeWidget: (containerId: string, widgetId: string) => void
  updateWidget: (containerId: string, widget: Widget) => void
  moveWidget: (srcContainerId: string, dstContainerId: string, widgetId: string, toIndex: number) => void
  moveContainer: (containerId: string, targetContainerId: string, position: 'before' | 'after') => void
  markSaved: () => void
}

export const useDashboardStore = create<DashboardStore>((set, get) => ({
  editingDashboardId: null,
  isEditMode: false,
  draftDefinition: null,
  isDirty: false,

  enterEditMode: (dashboardId, definition) => set({
    editingDashboardId: dashboardId,
    isEditMode: true,
    draftDefinition: JSON.parse(JSON.stringify(definition)),
    isDirty: false
  }),

  exitEditMode: () => set({
    editingDashboardId: null,
    isEditMode: false,
    draftDefinition: null,
    isDirty: false
  }),

  splitContainer: (containerId, direction) => {
    const { draftDefinition } = get()
    if (!draftDefinition) return

    const newDefinition = mutateContainer(draftDefinition, containerId, (container) => {
      if (container.layout !== 'leaf') return container

      const child1: Container = {
        id: crypto.randomUUID(),
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: container.widgets,
        ...(container.flow && { flow: container.flow })
      }

      const child2: Container = {
        id: crypto.randomUUID(),
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: []
      }

      return {
        ...container,
        flow: undefined,
        layout: direction,
        sizes: [50, 50],
        children: [child1, child2],
        widgets: []
      }
    })

    set({ draftDefinition: newDefinition, isDirty: true })
  },

  removeContainer: (containerId) => {
    const { draftDefinition } = get()
    if (!draftDefinition) return
    if (draftDefinition.rootContainer.id === containerId) return

    const newDefinition = removeContainerFromTree(draftDefinition, containerId)
    set({ draftDefinition: newDefinition, isDirty: true })
  },

  resizeChildren: (parentId, sizes) => {
    const { draftDefinition } = get()
    if (!draftDefinition) return

    const newDefinition = mutateContainer(draftDefinition, parentId, (container) => ({
      ...container,
      sizes
    }))

    set({ draftDefinition: newDefinition, isDirty: true })
  },

  addWidget: (containerId, widget) => {
    const { draftDefinition } = get()
    if (!draftDefinition) return

    const newDefinition = mutateContainer(draftDefinition, containerId, (container) => ({
      ...container,
      widgets: [...container.widgets, widget]
    }))

    set({ draftDefinition: newDefinition, isDirty: true })
  },

  removeWidget: (containerId, widgetId) => {
    const { draftDefinition } = get()
    if (!draftDefinition) return

    const newDefinition = mutateContainer(draftDefinition, containerId, (container) => ({
      ...container,
      widgets: container.widgets.filter(w => w.id !== widgetId)
    }))

    set({ draftDefinition: newDefinition, isDirty: true })
  },

  updateWidget: (containerId, widget) => {
    const { draftDefinition } = get()
    if (!draftDefinition) return

    const newDefinition = mutateContainer(draftDefinition, containerId, (container) => ({
      ...container,
      widgets: container.widgets.map(w => w.id === widget.id ? widget : w)
    }))

    set({ draftDefinition: newDefinition, isDirty: true })
  },

  moveWidget: (srcContainerId, dstContainerId, widgetId, toIndex) => {
    const { draftDefinition } = get()
    if (!draftDefinition) return

    let widgetToMove: Widget | undefined

    const tempDefinition = mutateContainer(draftDefinition, srcContainerId, (container) => {
      widgetToMove = container.widgets.find(w => w.id === widgetId)
      return {
        ...container,
        widgets: container.widgets.filter(w => w.id !== widgetId)
      }
    })

    if (!widgetToMove) return

    const newDefinition = mutateContainer(tempDefinition, dstContainerId, (container) => {
      const newWidgets = [...container.widgets]
      newWidgets.splice(toIndex, 0, widgetToMove!)
      return {
        ...container,
        widgets: newWidgets
      }
    })

    set({ draftDefinition: newDefinition, isDirty: true })
  },

  moveContainer: (containerId, targetContainerId, position) => {
    const { draftDefinition } = get()
    if (!draftDefinition) return
    if (draftDefinition.rootContainer.id === containerId) return

    let containerToMove: Container | undefined
    const tempDefinition = findAndRemoveContainer(draftDefinition, containerId, (found) => {
      containerToMove = found
    })

    if (!containerToMove || !tempDefinition) return

    const nextDefinition = insertContainerNearTarget(tempDefinition, targetContainerId, containerToMove, position)

    if (nextDefinition) {
      const cleanedDefinition = {
        ...nextDefinition,
        rootContainer: collapseTree(nextDefinition.rootContainer)
      }
      set({ draftDefinition: cleanedDefinition, isDirty: true })
    }
  },

  markSaved: () => set({ isDirty: false })
}))

function mutateContainer(
  definition: DashboardDefinition,
  containerId: string,
  mutator: (c: Container) => Container
): DashboardDefinition {
  const traverse = (container: Container): Container => {
    if (container.id === containerId) {
      return mutator(container)
    }

    if (container.children.length > 0) {
      return {
        ...container,
        children: container.children.map(traverse)
      }
    }

    return container
  }

  return {
    ...definition,
    rootContainer: traverse(definition.rootContainer)
  }
}

function collapseTree(container: Container): Container {
  if (container.layout === 'leaf') return container

  const newChildren = container.children.map(collapseTree)

  if (newChildren.length === 1) {
    return newChildren[0]
  }

  return {
    ...container,
    children: newChildren
  }
}

function removeContainerFromTree(definition: DashboardDefinition, containerId: string): DashboardDefinition {
  return {
    ...definition,
    rootContainer: collapseTree(findAndRemoveContainer(definition, containerId, () => {})?.rootContainer ?? definition.rootContainer)
  }
}

function findAndRemoveContainer(
  definition: DashboardDefinition,
  containerId: string,
  onFound: (c: Container) => void
): DashboardDefinition | null {
  let found: Container | undefined

  const traverse = (container: Container): Container => {
    if (container.layout === 'leaf') return container

    const childIndex = container.children.findIndex(c => c.id === containerId)
    if (childIndex !== -1) {
      found = container.children[childIndex]
      const newChildren = container.children.filter((_, i) => i !== childIndex)

      return {
        ...container,
        children: newChildren,
        sizes: newChildren.map(() => 100 / Math.max(1, newChildren.length))
      }
    }

    return {
      ...container,
      children: container.children.map(traverse)
    }
  }

  const newRoot = traverse(definition.rootContainer)
  if (found) {
    onFound(found)
    return { ...definition, rootContainer: newRoot }
  }
  return null
}

function insertContainerNearTarget(
  definition: DashboardDefinition,
  targetId: string,
  movingContainer: Container,
  position: 'before' | 'after'
): DashboardDefinition | null {
  let inserted = false

  const traverse = (container: Container): Container => {
    if (container.layout === 'leaf') return container

    const targetIndex = container.children.findIndex(c => c.id === targetId)
    if (targetIndex !== -1) {
      inserted = true
      const newChildren = [...container.children]
      const insertIndex = position === 'before' ? targetIndex : targetIndex + 1
      newChildren.splice(insertIndex, 0, movingContainer)

      return {
        ...container,
        children: newChildren,
        sizes: newChildren.map(() => 100 / newChildren.length)
      }
    }

    return {
      ...container,
      children: container.children.map(traverse)
    }
  }

  const newRoot = traverse(definition.rootContainer)
  return inserted ? { ...definition, rootContainer: newRoot } : null
}
