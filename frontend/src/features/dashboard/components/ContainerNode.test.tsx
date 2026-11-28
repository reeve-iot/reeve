import { render } from '../../../test/render'
import { screen, fireEvent } from '@testing-library/react'
import { ContainerNode } from './ContainerNode'
import { RESIZE_HANDLE_TESTID } from './ResizeHandle'
import type { Container } from '../types'
import { describe, it, expect, vi } from 'vitest'

vi.mock('../store/dashboardStore', () => ({
  useDashboardStore: vi.fn((selector) => selector({
    splitContainer: vi.fn(),
    removeContainer: vi.fn(),
    removeWidget: vi.fn(),
    resizeChildren: vi.fn()
  }))
}))

describe('ContainerNode', () => {
  const leafContainer: Container = {
    id: 'c1',
    layout: 'leaf',
    sizes: [],
    children: [],
    widgets: [
      { id: 'w1', type: 'text', label: 'Test Widget', content: 'Hello', fontSize: 'medium', fontStyle: 'normal' }
    ]
  }

  const splitContainer: Container = {
    id: 'p1',
    layout: 'columns',
    sizes: [50, 50],
    children: [
      { id: 'c1', layout: 'leaf', sizes: [], children: [], widgets: [] },
      { id: 'c2', layout: 'leaf', sizes: [], children: [], widgets: [] }
    ],
    widgets: []
  }

  it('renders leaf container with widgets', () => {
    render(<ContainerNode container={leafContainer} isEditMode={false} />)
    expect(screen.getByText('Test Widget')).toBeInTheDocument()
  })

  it('shows edit controls in edit mode for leaf container', () => {
    render(<ContainerNode container={leafContainer} isEditMode={true} />)
    expect(screen.getByText('Add widget')).toBeInTheDocument()
    expect(screen.getByLabelText('Split vertically')).toBeInTheDocument()
    expect(screen.getByLabelText('Split horizontally')).toBeInTheDocument()
  })

  it('hides edit controls in view mode', () => {
    render(<ContainerNode container={leafContainer} isEditMode={false} />)
    expect(screen.queryByText('Add widget')).not.toBeInTheDocument()
    expect(screen.queryByLabelText('Split vertically')).not.toBeInTheDocument()
  })

  it('renders split container with multiple children', () => {
    render(<ContainerNode container={splitContainer} isEditMode={false} />)
    const emptyStates = screen.getAllByText('No widgets yet.')
    expect(emptyStates).toHaveLength(2)
  })

  it('flows a grid leaf into columns when viewing, and keeps a plain leaf and an edited grid leaf as one stack', () => {
    const grid: Container = { ...leafContainer, flow: 'grid' }
    const viewing = render(<ContainerNode container={grid} isEditMode={false} />)
    expect(screen.getByTestId('container-grid-flow')).toHaveTextContent('Test Widget')
    viewing.unmount()
    const editing = render(<ContainerNode container={grid} isEditMode={true} />)
    expect(screen.queryByTestId('container-grid-flow')).not.toBeInTheDocument()
    editing.unmount()
    render(<ContainerNode container={leafContainer} isEditMode={false} />)
    expect(screen.queryByTestId('container-grid-flow')).not.toBeInTheDocument()
  })

  it('calls onAddWidget when add button is clicked', () => {
    const onAddWidget = vi.fn()
    render(<ContainerNode container={leafContainer} isEditMode={true} onAddWidget={onAddWidget} />)

    fireEvent.click(screen.getByText('Add widget'))
    expect(onAddWidget).toHaveBeenCalledWith('c1')
  })

  describe('read-only (Basic) rendering', () => {
    const emptyLeaf: Container = { id: 'empty', layout: 'leaf', sizes: [], children: [], widgets: [] }

    it('drops the no-widgets placeholder in Basic and keeps it in Advanced', () => {
      const { unmount } = render(<ContainerNode container={emptyLeaf} isEditMode={false} readOnly={false} />)
      expect(screen.getByText('No widgets yet.')).toBeInTheDocument()
      unmount()

      render(<ContainerNode container={emptyLeaf} isEditMode={false} readOnly />)
      expect(screen.queryByText('No widgets yet.')).not.toBeInTheDocument()
    })

    it('drops the resize handle in Basic and keeps it in Advanced with edit mode OFF', () => {
      const { unmount } = render(<ContainerNode container={splitContainer} isEditMode={false} readOnly={false} />)
      expect(screen.getAllByTestId(RESIZE_HANDLE_TESTID)).toHaveLength(1)
      unmount()

      render(<ContainerNode container={splitContainer} isEditMode={false} readOnly />)
      expect(screen.queryAllByTestId(RESIZE_HANDLE_TESTID)).toHaveLength(0)
    })

    it('carries readOnly into nested children, not just the root container', () => {
      const nested: Container = {
        id: 'outer',
        layout: 'rows',
        sizes: [50, 50],
        children: [
          {
            id: 'inner',
            layout: 'columns',
            sizes: [50, 50],
            children: [
              { id: 'deep-a', layout: 'leaf', sizes: [], children: [], widgets: [] },
              { id: 'deep-b', layout: 'leaf', sizes: [], children: [], widgets: [] },
            ],
            widgets: [],
          },
          { id: 'other', layout: 'leaf', sizes: [], children: [], widgets: [] },
        ],
        widgets: [],
      }

      const { unmount } = render(<ContainerNode container={nested} isEditMode={false} readOnly={false} />)
      expect(screen.getAllByText('No widgets yet.')).toHaveLength(3)
      expect(screen.getAllByTestId(RESIZE_HANDLE_TESTID)).toHaveLength(2)
      unmount()

      render(<ContainerNode container={nested} isEditMode={false} readOnly />)
      expect(screen.queryAllByText('No widgets yet.')).toHaveLength(0)
      expect(screen.queryAllByTestId(RESIZE_HANDLE_TESTID)).toHaveLength(0)
    })
  })
})
