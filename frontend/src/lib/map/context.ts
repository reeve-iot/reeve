import { createContext, useContext, useEffect, useRef } from 'react'
import type { Evented, Layer, LeafletEventHandlerFnMap, Map as LeafletMap, Path, PathOptions } from 'leaflet'

export interface LeafletContextValue {
  map: LeafletMap
  overlay?: Layer
}

export const LeafletContext = createContext<LeafletContextValue | null>(null)

export function useLeafletContext(): LeafletContextValue {
  const context = useContext(LeafletContext)
  if (context == null) {
    throw new Error('A map component was rendered outside <MapContainer>.')
  }
  return context
}

export function useMap(): LeafletMap {
  return useLeafletContext().map
}

export function useMapEvents(handlers: LeafletEventHandlerFnMap): LeafletMap {
  const map = useMap()
  useEventHandlers(map, handlers)
  return map
}

export function useEventHandlers(target: Evented, handlers: LeafletEventHandlerFnMap | undefined) {
  useEffect(() => {
    if (handlers == null) return
    target.on(handlers)
    return () => {
      target.off(handlers)
    }
  }, [target, handlers])
}

export function useLayerLifecycle(layer: Layer) {
  const { map } = useLeafletContext()
  useEffect(() => {
    map.addLayer(layer)
    return () => {
      map.removeLayer(layer)
    }
  }, [map, layer])
}

function shallowEqual(a: object | undefined, b: object | undefined): boolean {
  if (a === b) return true
  if (a == null || b == null) return false
  const left = a as Record<string, unknown>
  const right = b as Record<string, unknown>
  const keys = Object.keys(left)
  if (keys.length !== Object.keys(right).length) return false
  return keys.every((key) => Object.is(left[key], right[key]))
}

export function usePathOptions(layer: Path, pathOptions: PathOptions | undefined) {
  const applied = useRef(pathOptions)
  useEffect(() => {
    if (shallowEqual(applied.current, pathOptions)) return
    applied.current = pathOptions
    layer.setStyle(definedOptions(pathOptions ?? {}))
  }, [layer, pathOptions])
}

export function definedOptions<T extends object>(options: T): Partial<T> {
  return Object.fromEntries(Object.entries(options).filter(([, value]) => value !== undefined)) as Partial<T>
}
