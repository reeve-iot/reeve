import { useEffect, useMemo, useState, type ReactNode } from 'react'
import L from 'leaflet'
import {
  LeafletContext,
  definedOptions,
  useEventHandlers,
  useLayerLifecycle,
  useLeafletContext,
  usePathOptions,
} from './context'

type Handlers = L.LeafletEventHandlerFnMap

function OverlayProvider({ layer, children }: { layer: L.Layer; children?: ReactNode }) {
  const { map } = useLeafletContext()
  const value = useMemo(() => ({ map, overlay: layer }), [map, layer])
  if (children == null) return null
  return <LeafletContext.Provider value={value}>{children}</LeafletContext.Provider>
}

function useLatLng(layer: { getLatLng(): L.LatLng; setLatLng(latlng: L.LatLngExpression): unknown }, latlng: L.LatLngExpression) {
  useEffect(() => {
    if (!layer.getLatLng().equals(latlng)) layer.setLatLng(latlng)
  }, [layer, latlng])
}

export interface TileLayerProps extends L.TileLayerOptions {
  url: string
}

function TileLayerInstance({ url, opacity, zIndex, ...options }: TileLayerProps) {
  const [layer] = useState(() => L.tileLayer(url, definedOptions({ ...options, opacity, zIndex })))
  useLayerLifecycle(layer)
  useEffect(() => {
    layer.setUrl(url)
  }, [layer, url])
  useEffect(() => {
    if (opacity != null && layer.options.opacity !== opacity) layer.setOpacity(opacity)
  }, [layer, opacity])
  useEffect(() => {
    if (zIndex != null && layer.options.zIndex !== zIndex) layer.setZIndex(zIndex)
  }, [layer, zIndex])
  return null
}

export function TileLayer(props: TileLayerProps) {
  return <TileLayerInstance key={props.attribution ?? ''} {...props} />
}

export interface MarkerProps {
  position: L.LatLngExpression
  icon?: L.Icon | L.DivIcon
  draggable?: boolean
  eventHandlers?: Handlers
  children?: ReactNode
}

export function Marker({ position, icon, draggable = false, eventHandlers, children }: MarkerProps) {
  const [marker] = useState(() => L.marker(position, definedOptions({ icon, draggable })))
  useEventHandlers(marker, eventHandlers)
  useLayerLifecycle(marker)
  useLatLng(marker, position)
  useEffect(() => {
    if (icon != null && marker.options.icon !== icon) marker.setIcon(icon)
  }, [marker, icon])
  useEffect(() => {
    if (draggable) marker.dragging?.enable()
    else marker.dragging?.disable()
  }, [marker, draggable])
  return <OverlayProvider layer={marker}>{children}</OverlayProvider>
}

export interface PathProps {
  pathOptions?: L.PathOptions
  className?: string
  eventHandlers?: Handlers
  children?: ReactNode
}

export interface CircleProps extends PathProps {
  center: L.LatLngExpression
  radius: number
}

export function Circle({ center, radius, pathOptions, className, eventHandlers, children }: CircleProps) {
  const [circle] = useState(() => L.circle(center, definedOptions({ ...pathOptions, radius, className })))
  useEventHandlers(circle, eventHandlers)
  useLayerLifecycle(circle)
  useLatLng(circle, center)
  usePathOptions(circle, pathOptions)
  useEffect(() => {
    if (circle.getRadius() !== radius) circle.setRadius(radius)
  }, [circle, radius])
  return <OverlayProvider layer={circle}>{children}</OverlayProvider>
}

export interface CircleMarkerProps extends PathProps {
  center: L.LatLngExpression
  radius?: number
}

export function CircleMarker({ center, radius = 10, pathOptions, className, eventHandlers, children }: CircleMarkerProps) {
  const [marker] = useState(() => L.circleMarker(center, definedOptions({ ...pathOptions, radius, className })))
  useEventHandlers(marker, eventHandlers)
  useLayerLifecycle(marker)
  useLatLng(marker, center)
  usePathOptions(marker, pathOptions)
  useEffect(() => {
    if (marker.getRadius() !== radius) marker.setRadius(radius)
  }, [marker, radius])
  return <OverlayProvider layer={marker}>{children}</OverlayProvider>
}

export interface PolylineProps extends PathProps {
  positions: L.LatLngExpression[]
}

function samePositions(current: L.LatLng[], next: L.LatLngExpression[]): boolean {
  return (
    current.length === next.length
    && next.every((point, index) => current[index].equals(point))
  )
}

export function Polyline({ positions, pathOptions, className, eventHandlers, children }: PolylineProps) {
  const [line] = useState(() => L.polyline(positions, definedOptions({ ...pathOptions, className })))
  useEventHandlers(line, eventHandlers)
  useLayerLifecycle(line)
  usePathOptions(line, pathOptions)
  useEffect(() => {
    if (!samePositions(line.getLatLngs() as L.LatLng[], positions)) line.setLatLngs(positions)
  }, [line, positions])
  return <OverlayProvider layer={line}>{children}</OverlayProvider>
}
