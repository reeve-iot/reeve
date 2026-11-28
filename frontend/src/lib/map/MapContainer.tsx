import { useCallback, useEffect, useMemo, useRef, useState, type CSSProperties, type ReactNode } from 'react'
import L from 'leaflet'
import { LeafletContext, definedOptions } from './context'

export interface MapContainerProps extends Omit<L.MapOptions, 'center' | 'zoom'> {
  center?: L.LatLngExpression
  zoom?: number
  bounds?: L.LatLngBoundsExpression
  boundsOptions?: L.FitBoundsOptions
  className?: string
  style?: CSSProperties
  children?: ReactNode
}

export function MapContainer({
  center,
  zoom,
  bounds,
  boundsOptions,
  className,
  style,
  children,
  ...options
}: MapContainerProps) {
  const [map, setMap] = useState<L.Map | null>(null)
  const [initialClassName] = useState(className)
  const initial = useRef({ center, zoom, bounds, boundsOptions, options })
  const owned = useRef<L.Map | null>(null)

  const containerRef = useCallback((node: HTMLDivElement | null) => {
    if (node == null || owned.current?.getContainer() === node) return
    const { center: c, zoom: z, bounds: b, boundsOptions: bo, options: o } = initial.current
    const created = L.map(node, definedOptions(o))
    if (c != null && z != null) {
      created.setView(c, z)
    } else if (b != null) {
      created.fitBounds(b, bo)
    }
    owned.current = created
    setMap(created)
  }, [])

  useEffect(
    () => () => {
      const current = owned.current
      owned.current = null
      current?.remove()
      setMap(null)
    },
    [],
  )

  const context = useMemo(() => (map ? { map } : null), [map])

  return (
    <div ref={containerRef} className={initialClassName} style={style}>
      {context ? <LeafletContext.Provider value={context}>{children}</LeafletContext.Provider> : null}
    </div>
  )
}
