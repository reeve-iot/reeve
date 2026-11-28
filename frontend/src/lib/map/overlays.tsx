import { useEffect, useLayoutEffect, useState, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import L from 'leaflet'
import { definedOptions, useLeafletContext } from './context'

function useOverlayLayer(kind: string): L.Layer {
  const { overlay } = useLeafletContext()
  if (overlay == null) {
    throw new Error(`<${kind}> must be rendered inside a Marker, Circle, CircleMarker or Polyline.`)
  }
  return overlay
}

export interface PopupProps extends Omit<L.PopupOptions, 'content'> {
  children?: ReactNode
}

export function Popup({ children, ...options }: PopupProps) {
  const layer = useOverlayLayer('Popup')
  const [content] = useState(() => document.createElement('div'))
  const [popup] = useState(() => L.popup(definedOptions(options)).setContent(content))
  useEffect(() => {
    layer.bindPopup(popup)
    return () => {
      popup.close()
      layer.unbindPopup()
    }
  }, [layer, popup])
  useLayoutEffect(() => {
    if (popup.isOpen()) popup.update()
  }, [popup, children])
  return createPortal(children, content)
}

export interface TooltipProps extends Omit<L.TooltipOptions, 'content'> {
  children?: ReactNode
}

export function Tooltip({ children, ...options }: TooltipProps) {
  const layer = useOverlayLayer('Tooltip')
  const [content] = useState(() => document.createElement('div'))
  const [tooltip] = useState(() => L.tooltip(definedOptions(options)).setContent(content))
  useEffect(() => {
    layer.bindTooltip(tooltip)
    return () => {
      layer.unbindTooltip()
    }
  }, [layer, tooltip])
  useLayoutEffect(() => {
    if (tooltip.isOpen()) tooltip.update()
  }, [tooltip, children])
  return createPortal(children, content)
}
