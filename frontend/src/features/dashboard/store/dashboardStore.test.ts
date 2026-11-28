import { describe, it, expect, beforeEach } from 'vitest'
import { useDashboardStore } from './dashboardStore'
import type { DashboardDefinition, Widget } from '../types'

if (!globalThis.crypto) {
  Object.defineProperty(globalThis, 'crypto', {
    value: {
      randomUUID: () => 'test-uuid-' + Math.random().toString(36).substring(2, 9)
    },
    configurable: true
  })
} else if (!globalThis.crypto.randomUUID) {
  Object.defineProperty(globalThis.crypto, 'randomUUID', {
    value: () => 'test-uuid-' + Math.random().toString(36).substring(2, 9),
    configurable: true
  })
}

const initialDefinition: DashboardDefinition = {
  version: 1,
  rootContainer: {
    id: 'root',
    layout: 'leaf',
    sizes: [],
    children: [],
    widgets: []
  }
}

describe('dashboardStore', () => {
  beforeEach(() => {
    useDashboardStore.setState({
      editingDashboardId: null,
      isEditMode: false,
      draftDefinition: null,
      isDirty: false
    })
  })

  it('enters edit mode with a clone of definition', () => {
    const store = useDashboardStore.getState()
    store.enterEditMode('dashboard-1', initialDefinition)

    const state = useDashboardStore.getState()
    expect(state.isEditMode).toBe(true)
    expect(state.editingDashboardId).toBe('dashboard-1')
    expect(state.draftDefinition).toEqual(initialDefinition)
    expect(state.draftDefinition).not.toBe(initialDefinition)
  })

  it('splits leaf container into columns', () => {
    const store = useDashboardStore.getState()
    store.enterEditMode('dashboard-1', initialDefinition)
    store.splitContainer('root', 'columns')

    const state = useDashboardStore.getState()
    const root = state.draftDefinition!.rootContainer
    expect(root.layout).toBe('columns')
    expect(root.children).toHaveLength(2)
    expect(root.sizes).toEqual([50, 50])
    expect(state.isDirty).toBe(true)
  })

  it('moves a leaf\'s grid flow to the child that receives its widgets when it is split', () => {
    const store = useDashboardStore.getState()
    store.enterEditMode('dashboard-1', {
      ...initialDefinition,
      rootContainer: { ...initialDefinition.rootContainer, flow: 'grid' },
    })
    store.splitContainer('root', 'rows')

    const root = useDashboardStore.getState().draftDefinition!.rootContainer
    expect(root.flow).toBeUndefined()
    expect(root.children[0].flow).toBe('grid')
    expect(root.children[1].flow).toBeUndefined()
  })

  it('adds widget to leaf container', () => {
    const store = useDashboardStore.getState()
    store.enterEditMode('dashboard-1', initialDefinition)

    const widget: Widget = {
      id: 'w1',
      type: 'text',
      label: 'Test',
      content: 'Hello',
      fontSize: 'medium',
      fontStyle: 'normal'
    }

    store.addWidget('root', widget)

    const state = useDashboardStore.getState()
    expect(state.draftDefinition!.rootContainer.widgets).toHaveLength(1)
    expect(state.draftDefinition!.rootContainer.widgets[0]).toEqual(widget)
  })

  it('removes container and collapses parent', () => {
    const store = useDashboardStore.getState()
    store.enterEditMode('dashboard-1', initialDefinition)
    store.splitContainer('root', 'columns')

    const stateBefore = useDashboardStore.getState()
    const child1Id = stateBefore.draftDefinition!.rootContainer.children[0].id
    const child2Id = stateBefore.draftDefinition!.rootContainer.children[1].id

    store.removeContainer(child1Id)

    const stateAfter = useDashboardStore.getState()
    expect(stateAfter.draftDefinition!.rootContainer.layout).toBe('leaf')
    expect(stateAfter.draftDefinition!.rootContainer.id).toBe(child2Id)
  })

  it('moves widget between containers', () => {
    const store = useDashboardStore.getState()
    store.enterEditMode('dashboard-1', initialDefinition)
    store.splitContainer('root', 'columns')

    const state1 = useDashboardStore.getState()
    const c1 = state1.draftDefinition!.rootContainer.children[0].id
    const c2 = state1.draftDefinition!.rootContainer.children[1].id

    const widget: Widget = { id: 'w1', type: 'image', label: null, url: 'test.jpg' }
    store.addWidget(c1, widget)

    store.moveWidget(c1, c2, 'w1', 0)

    const state2 = useDashboardStore.getState()
    const root = state2.draftDefinition!.rootContainer
    expect(root.children[0].widgets).toHaveLength(0)
    expect(root.children[1].widgets).toHaveLength(1)
    expect(root.children[1].widgets[0].id).toBe('w1')
  })

  it('moves container within layout', () => {
    const store = useDashboardStore.getState()
    store.enterEditMode('dashboard-1', initialDefinition)
    store.splitContainer('root', 'columns')

    const state1 = useDashboardStore.getState()
    const aId = state1.draftDefinition!.rootContainer.children[0].id
    const bId = state1.draftDefinition!.rootContainer.children[1].id

    store.moveContainer(aId, bId, 'after')

    const state2 = useDashboardStore.getState()
    const children = state2.draftDefinition!.rootContainer.children
    expect(children[0].id).toBe(bId)
    expect(children[1].id).toBe(aId)
  })
})
