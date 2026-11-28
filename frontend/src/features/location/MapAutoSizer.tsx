import { useEffect } from 'react'
import { useMap } from '../../lib/map'

export function MapAutoSizer() {
  const map = useMap()

  useEffect(() => {
    const invalidate = () => map.invalidateSize()
    const immediate = window.setTimeout(invalidate, 0)
    const settled = window.setTimeout(invalidate, 300)
    const container = map.getContainer()
    const observer =
      typeof ResizeObserver !== 'undefined' ? new ResizeObserver(() => invalidate()) : null
    observer?.observe(container)
    return () => {
      window.clearTimeout(immediate)
      window.clearTimeout(settled)
      observer?.disconnect()
    }
  }, [map])

  return null
}
