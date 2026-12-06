import React, { useCallback, useRef } from 'react'
import { Box } from '@mui/material'
import { useDashboardStore } from '../store/dashboardStore'

interface ResizeHandleProps {
  direction: 'rows' | 'columns'
  parentId: string
  index: number
  sizes: number[]
}

export const RESIZE_HANDLE_TESTID = 'dashboard-resize-handle'

export const ResizeHandle: React.FC<ResizeHandleProps> = ({ direction, parentId, index, sizes }) => {
  const resizeChildren = useDashboardStore((s) => s.resizeChildren)
  const isResizing = useRef(false)
  const containerRef = useRef<HTMLElement | null>(null)

  const handlePointerDown = (e: React.PointerEvent) => {
    e.preventDefault()
    e.stopPropagation()
    isResizing.current = true
    const handle = e.currentTarget as HTMLElement
    handle.setPointerCapture(e.pointerId)
    containerRef.current = handle.parentElement
  }

  const handlePointerMove = useCallback((e: PointerEvent) => {
    if (!isResizing.current || !containerRef.current) return

    const rect = containerRef.current.getBoundingClientRect()
    const newSizes = [...sizes]

    const containerSize = direction === 'columns' ? rect.width : rect.height
    const containerStart = direction === 'columns' ? rect.left : rect.top
    const pointerPos = direction === 'columns' ? e.clientX : e.clientY

    const pointerPercent = ((pointerPos - containerStart) / containerSize) * 100

    const beforeSum = sizes.slice(0, index).reduce((a, b) => a + b, 0)

    const targetSizeA = pointerPercent - beforeSum

    const minSize = 10
    const totalAvailable = sizes[index] + sizes[index + 1]

    const newSizeA = Math.min(Math.max(minSize, targetSizeA), totalAvailable - minSize)
    const newSizeB = totalAvailable - newSizeA

    if (newSizeA !== sizes[index]) {
      newSizes[index] = newSizeA
      newSizes[index + 1] = newSizeB
      resizeChildren(parentId, newSizes)
    }
  }, [direction, index, parentId, resizeChildren, sizes])

  const handlePointerUp = (e: React.PointerEvent) => {
    isResizing.current = false
    const handle = e.currentTarget as HTMLElement
    handle.releasePointerCapture(e.pointerId)
  }

  return (
    <Box
      data-testid={RESIZE_HANDLE_TESTID}
      onPointerDown={handlePointerDown}
      onPointerMove={(e) => handlePointerMove(e.nativeEvent)}
      onPointerUp={handlePointerUp}
      sx={{
        width: direction === 'columns' ? '8px' : '100%',
        height: direction === 'rows' ? '8px' : '100%',
        cursor: direction === 'columns' ? 'col-resize' : 'row-resize',
        backgroundColor: 'transparent',
        zIndex: 10,
        '&:hover': {
          backgroundColor: 'primary.main',
          opacity: 0.3
        },
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
        '&::after': {
          content: '""',
          width: direction === 'columns' ? '2px' : '20px',
          height: direction === 'columns' ? '20px' : '2px',
          backgroundColor: 'divider',
          borderRadius: '1px'
        }
      }}
    />
  )
}
