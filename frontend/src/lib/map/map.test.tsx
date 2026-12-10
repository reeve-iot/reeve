import {
  Activity,
  Component,
  StrictMode,
  Suspense,
  lazy,
  useEffect,
  useLayoutEffect,
  useState,
  type ReactNode,
} from 'react'
import { act, render as rtlRender, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import L from 'leaflet'
import { render } from '../../test/render'
import {
  Circle,
  CircleMarker,
  MapContainer,
  Marker,
  Polyline,
  Popup,
  TileLayer,
  Tooltip,
  useMap,
  useMapEvents,
} from './index'

vi.unmock('leaflet')
vi.unmock('./index')

const CENTER: L.LatLngTuple = [52.2297, 21.0122]
const ELSEWHERE: L.LatLngTuple = [50.0647, 19.945]

interface Handle {
  map: L.Map | null
  capture: (map: L.Map) => void
}

function newHandle(): Handle {
  const handle: Handle = {
    map: null,
    capture: (map) => {
      handle.map = map
    },
  }
  return handle
}

function MapProbe({ handle }: { handle: Handle }) {
  const map = useMap()
  useEffect(() => {
    handle.capture(map)
  }, [handle, map])
  return null
}

function TestMap({ handle, children }: { handle: Handle; children?: ReactNode }) {
  return (
    <MapContainer center={CENTER} zoom={13} renderer={L.svg()} fadeAnimation={false}>
      <MapProbe handle={handle} />
      {children}
    </MapContainer>
  )
}

class Fallback extends Component<{ children: ReactNode }, { failed: boolean }> {
  state = { failed: false }

  static getDerivedStateFromError() {
    return { failed: true }
  }

  render() {
    return this.state.failed ? <p>Failed</p> : this.props.children
  }
}

interface Controlled<T> {
  set: ((value: T) => void) | null
  bind: (set: (value: T) => void) => void
}

function Controlled<T>({ initial, control, view }: { initial: T; control: Controlled<T>; view: (value: T) => ReactNode }) {
  const [value, setValue] = useState(initial)
  useEffect(() => {
    control.bind(setValue)
  }, [control])
  return <>{view(value)}</>
}

function renderControlled<T>(initial: T, view: (value: T) => ReactNode) {
  const control: Controlled<T> = {
    set: null,
    bind: (set) => {
      control.set = set
    },
  }
  const result = render(<Controlled initial={initial} control={control} view={view} />)
  return {
    ...result,
    update: (value: T) => act(() => control.set!(value)),
  }
}

function layersOf<T extends L.Layer>(map: L.Map, type: abstract new (...args: never[]) => T): T[] {
  const found: T[] = []
  map.eachLayer((layer) => {
    if (layer instanceof type) found.push(layer)
  })
  return found
}

function onlyLayer<T extends L.Layer>(map: L.Map, type: abstract new (...args: never[]) => T): T {
  const found = layersOf(map, type)
  expect(found).toHaveLength(1)
  return found[0]
}

beforeEach(() => {
  vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(400)
  vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(300)
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('MapContainer', () => {
  it('creates one map with the initial view and removes it on unmount', () => {
    const handle = newHandle()
    const remove = vi.spyOn(L.Map.prototype, 'remove')
    const { container, unmount } = render(<TestMap handle={handle} />)

    const map = handle.map!
    expect(map.getZoom()).toBe(13)
    expect(map.getCenter().lat).toBeCloseTo(CENTER[0], 4)
    expect(container.querySelectorAll('.leaflet-map-pane')).toHaveLength(1)

    unmount()
    expect(remove).toHaveBeenCalledTimes(1)
  })

  it('frames the initial bounds when no center is given', () => {
    const handle = newHandle()
    render(
      <MapContainer bounds={[CENTER, ELSEWHERE]} boundsOptions={{ maxZoom: 16 }}>
        <MapProbe handle={handle} />
      </MapContainer>,
    )

    const view = handle.map!.getBounds()
    expect(view.contains(CENTER)).toBe(true)
    expect(view.contains(ELSEWHERE)).toBe(true)
  })

  it('keeps a single live map and a single layer under a root StrictMode', () => {
    const handle = newHandle()
    const created = vi.spyOn(L.Map.prototype, 'initialize')
    const removed = vi.spyOn(L.Map.prototype, 'remove')
    const { container, unmount } = rtlRender(
      <StrictMode>
        <TestMap handle={handle}>
          <Marker position={CENTER} />
        </TestMap>
      </StrictMode>,
    )

    expect(created.mock.calls.length - removed.mock.calls.length).toBe(1)
    expect(container.querySelectorAll('.leaflet-map-pane')).toHaveLength(1)
    expect(layersOf(handle.map!, L.Marker)).toHaveLength(1)
    expect(container.querySelectorAll('.leaflet-marker-icon')).toHaveLength(1)

    unmount()
    expect(removed.mock.calls).toHaveLength(created.mock.calls.length)
  })

  it('removes the map when a child fails on its first render', () => {
    vi.spyOn(console, 'error').mockImplementation(() => {})
    const created = vi.spyOn(L.Map.prototype, 'initialize')
    const removed = vi.spyOn(L.Map.prototype, 'remove')
    function Broken(): null {
      throw new Error('broken child')
    }
    rtlRender(
      <Fallback>
        <MapContainer center={CENTER} zoom={13}>
          <Broken />
        </MapContainer>
      </Fallback>,
    )

    expect(screen.getByText('Failed')).toBeInTheDocument()
    expect(created).toHaveBeenCalledTimes(1)
    expect(removed).toHaveBeenCalledTimes(1)
  })

  it('rebuilds a working map when an Activity boundary shows it again', () => {
    const handle = newHandle()
    const created = vi.spyOn(L.Map.prototype, 'initialize')
    const removed = vi.spyOn(L.Map.prototype, 'remove')
    const { container, update } = renderControlled(true, (visible) => (
      <Activity mode={visible ? 'visible' : 'hidden'}>
        <TestMap handle={handle}>
          <Marker position={CENTER} />
        </TestMap>
      </Activity>
    ))

    update(false)
    update(true)

    expect(created.mock.calls.length - removed.mock.calls.length).toBe(1)
    expect(container.querySelectorAll('.leaflet-map-pane')).toHaveLength(1)
    expect(layersOf(handle.map!, L.Marker)).toHaveLength(1)
    expect(container.querySelectorAll('.leaflet-marker-icon')).toHaveLength(1)
  })

  it('caps the initial bounds zoom with boundsOptions', () => {
    const handle = newHandle()
    const near: L.LatLngTuple = [CENTER[0] + 0.0001, CENTER[1] + 0.0001]
    render(
      <MapContainer bounds={[CENTER, near]} boundsOptions={{ maxZoom: 12 }}>
        <MapProbe handle={handle} />
      </MapContainer>,
    )

    expect(handle.map!.getZoom()).toBe(12)
  })

  it('keeps the map alive while child layout cleanups run on unmount', () => {
    const handle = newHandle()
    const seen: boolean[] = []
    function LayoutChild() {
      const map = useMap()
      useLayoutEffect(() => () => {
        seen.push(map.getPane('mapPane') != null)
      }, [map])
      return null
    }
    const { unmount } = render(
      <TestMap handle={handle}>
        <LayoutChild />
      </TestMap>,
    )

    unmount()
    expect(seen).toEqual([true])
  })

  it('keeps the same map and view when a Suspense boundary hides it again', async () => {
    const handle = newHandle()
    let finish: (module: { default: () => null }) => void = () => {}
    const Late = lazy(
      () =>
        new Promise<{ default: () => null }>((resolve) => {
          finish = resolve
        }),
    )
    const { update } = renderControlled(false, (late) => (
      <Suspense fallback={<p>Loading</p>}>
        <TestMap handle={handle} />
        {late ? <Late /> : null}
      </Suspense>
    ))
    const first = handle.map!
    act(() => {
      first.setView(ELSEWHERE, 6)
    })

    update(true)
    await act(async () => {
      finish({ default: () => null })
    })

    expect(handle.map).toBe(first)
    expect(first.getZoom()).toBe(6)
    expect(document.querySelectorAll('.leaflet-map-pane')).toHaveLength(1)
  })

  it('drops undefined map options so Leaflet keeps its defaults', () => {
    const { container } = render(
      <MapContainer center={CENTER} zoom={13} zoomControl={undefined} attributionControl={undefined} />,
    )

    expect(container.querySelector('.leaflet-control-zoom')).not.toBeNull()
    expect(container.querySelector('.leaflet-control-attribution')).not.toBeNull()
  })

  it('keeps the Leaflet classes when the className prop changes', () => {
    const { container, update } = renderControlled('first-map', (className) => (
      <MapContainer center={CENTER} zoom={13} className={className} />
    ))

    update('second-map')
    expect(container.firstElementChild!.classList).toContain('leaflet-container')
  })

  it('refuses a map hook outside the container', () => {
    vi.spyOn(console, 'error').mockImplementation(() => {})
    function Orphan() {
      useMap()
      return null
    }
    expect(() => render(<Orphan />)).toThrow(/outside <MapContainer>/)
  })
})

describe('Marker', () => {
  it('follows position, icon and draggable, and leaves the map on unmount', () => {
    const handle = newHandle()
    const icon = L.divIcon({ className: 'test-icon' })
    const other = L.divIcon({ className: 'other-icon' })
    const { update } = renderControlled(
      { show: true, position: CENTER, icon, draggable: false },
      ({ show, position, icon: current, draggable }) => (
        <TestMap handle={handle}>
          {show ? <Marker position={position} icon={current} draggable={draggable} /> : null}
        </TestMap>
      ),
    )
    const map = handle.map!
    const marker = onlyLayer(map, L.Marker)
    expect(marker.options.icon).toBe(icon)
    expect(marker.dragging?.enabled()).toBe(false)

    update({ show: true, position: ELSEWHERE, icon, draggable: true })
    expect(onlyLayer(map, L.Marker)).toBe(marker)
    expect(marker.getLatLng().equals(ELSEWHERE)).toBe(true)
    expect(marker.dragging?.enabled()).toBe(true)

    update({ show: true, position: ELSEWHERE, icon: other, draggable: true })
    expect(marker.options.icon).toBe(other)
    expect(map.getPane('markerPane')!.querySelector('.other-icon')).not.toBeNull()
    expect(marker.dragging?.enabled()).toBe(true)

    update({ show: true, position: ELSEWHERE, icon: other, draggable: false })
    expect(marker.dragging?.enabled()).toBe(false)

    update({ show: false, position: ELSEWHERE, icon: other, draggable: false })
    expect(layersOf(map, L.Marker)).toHaveLength(0)
    expect(map.getPane('markerPane')!.children).toHaveLength(0)
  })

  it('binds the current event handlers and unbinds them on unmount', () => {
    const handle = newHandle()
    const first = vi.fn()
    const second = vi.fn()
    const { update } = renderControlled({ show: true, click: first }, ({ show, click }) => (
      <TestMap handle={handle}>{show ? <Marker position={CENTER} eventHandlers={{ click }} /> : null}</TestMap>
    ))
    const marker = onlyLayer(handle.map!, L.Marker)

    marker.fire('click')
    expect(first).toHaveBeenCalledTimes(1)

    update({ show: true, click: second })
    marker.fire('click')
    expect(first).toHaveBeenCalledTimes(1)
    expect(second).toHaveBeenCalledTimes(1)

    update({ show: false, click: second })
    expect(marker.listens('click')).toBe(false)
  })

  it('delivers add for the initial mount and no remove on unmount', () => {
    const add = vi.fn()
    const remove = vi.fn()
    const { update } = renderControlled(true, (show) => (
      <TestMap handle={newHandle()}>
        {show ? <Marker position={CENTER} eventHandlers={{ add, remove }} /> : null}
      </TestMap>
    ))
    expect(add).toHaveBeenCalledTimes(1)

    update(false)
    expect(remove).not.toHaveBeenCalled()
  })
})

describe('vector layers', () => {
  it('updates a circle in place and restyles it only when the options change in value', () => {
    const handle = newHandle()
    const { update } = renderControlled({ radius: 100, color: '#111111' }, ({ radius, color }) => (
      <TestMap handle={handle}>
        <Circle center={CENTER} radius={radius} className="test-circle" pathOptions={{ color }} />
      </TestMap>
    ))
    const circle = onlyLayer(handle.map!, L.Circle)
    expect(circle.getElement()?.getAttribute('class')).toContain('test-circle')
    expect(circle.options.color).toBe('#111111')
    const setStyle = vi.spyOn(circle, 'setStyle')

    update({ radius: 100, color: '#111111' })
    expect(setStyle).not.toHaveBeenCalled()

    update({ radius: 250, color: '#222222' })
    expect(onlyLayer(handle.map!, L.Circle)).toBe(circle)
    expect(circle.getRadius()).toBe(250)
    expect(circle.options.color).toBe('#222222')
  })

  it('ignores undefined style values when restyling', () => {
    const handle = newHandle()
    const { update } = renderControlled<L.PathOptions>({ weight: 2 }, (pathOptions) => (
      <TestMap handle={handle}>
        <Circle center={CENTER} radius={100} pathOptions={pathOptions} />
      </TestMap>
    ))
    const circle = onlyLayer(handle.map!, L.Circle)
    const defaultColor = circle.options.color

    update({ weight: 4, color: undefined })
    expect(circle.options.weight).toBe(4)
    expect(circle.options.color).toBe(defaultColor)
    expect(circle.getElement()?.getAttribute('stroke')).toBe(defaultColor)
  })

  it('moves a circle marker and changes its pixel radius', () => {
    const handle = newHandle()
    const { update } = renderControlled({ center: CENTER, radius: 5 }, ({ center, radius }) => (
      <TestMap handle={handle}>
        <CircleMarker center={center} radius={radius} />
      </TestMap>
    ))
    const marker = layersOf(handle.map!, L.CircleMarker).find((layer) => !(layer instanceof L.Circle))!

    update({ center: ELSEWHERE, radius: 8 })
    expect(marker.getLatLng().equals(ELSEWHERE)).toBe(true)
    expect(marker.getRadius()).toBe(8)
  })

  it('replaces polyline points only when they differ', () => {
    const handle = newHandle()
    const { update } = renderControlled([CENTER, ELSEWHERE], (positions) => (
      <TestMap handle={handle}>
        <Polyline positions={positions} pathOptions={{ weight: 3 }} />
      </TestMap>
    ))
    const line = onlyLayer(handle.map!, L.Polyline)
    const setLatLngs = vi.spyOn(line, 'setLatLngs')

    update([[...CENTER], [...ELSEWHERE]])
    expect(setLatLngs).not.toHaveBeenCalled()

    update([CENTER, ELSEWHERE, CENTER])
    expect(line.getLatLngs()).toHaveLength(3)
  })
})

describe('TileLayer', () => {
  it('switches the url in place and replaces the layer when the attribution changes', () => {
    const handle = newHandle()
    const { container, update } = renderControlled(
      { url: 'https://a.example/{z}/{x}/{y}.png', attribution: 'First tiles' },
      ({ url, attribution }) => (
        <TestMap handle={handle}>
          <TileLayer url={url} attribution={attribution} />
        </TestMap>
      ),
    )
    const first = onlyLayer(handle.map!, L.TileLayer)
    expect(container.querySelector('.leaflet-control-attribution')?.textContent).toContain('First tiles')

    update({ url: 'https://b.example/{z}/{x}/{y}.png', attribution: 'First tiles' })
    expect(onlyLayer(handle.map!, L.TileLayer)).toBe(first)
    expect((first as unknown as { _url: string })._url).toBe('https://b.example/{z}/{x}/{y}.png')

    update({ url: 'https://b.example/{z}/{x}/{y}.png', attribution: 'Second tiles' })
    expect(onlyLayer(handle.map!, L.TileLayer)).not.toBe(first)
    const attribution = container.querySelector('.leaflet-control-attribution')?.textContent
    expect(attribution).toContain('Second tiles')
    expect(attribution).not.toContain('First tiles')
  })

  it('applies opacity and z-index changes in place', () => {
    const handle = newHandle()
    const { update } = renderControlled({ opacity: 1, zIndex: 1 }, ({ opacity, zIndex }) => (
      <TestMap handle={handle}>
        <TileLayer url="https://a.example/{z}/{x}/{y}.png" opacity={opacity} zIndex={zIndex} />
      </TestMap>
    ))
    const layer = onlyLayer(handle.map!, L.TileLayer)

    update({ opacity: 0.4, zIndex: 7 })
    expect(onlyLayer(handle.map!, L.TileLayer)).toBe(layer)
    expect(layer.options.opacity).toBe(0.4)
    expect(layer.getContainer()?.style.zIndex).toBe('7')
  })
})

describe('Popup and Tooltip', () => {
  it('renders popup children into the bound popup and unbinds it on unmount', () => {
    const handle = newHandle()
    const { update } = renderControlled({ show: true, text: 'Kitchen' }, ({ show, text }) => (
      <TestMap handle={handle}>
        <Marker position={CENTER}>{show ? <Popup>{text}</Popup> : null}</Marker>
      </TestMap>
    ))
    const marker = onlyLayer(handle.map!, L.Marker)

    act(() => {
      marker.openPopup()
    })
    expect(screen.getByText('Kitchen').closest('.leaflet-popup-content')).not.toBeNull()
    const relayout = vi.spyOn(marker.getPopup()!, 'update')

    update({ show: true, text: 'Garden' })
    expect(screen.getByText('Garden').closest('.leaflet-popup-content')).not.toBeNull()
    expect(relayout).toHaveBeenCalledTimes(1)

    update({ show: false, text: 'Garden' })
    expect(marker.getPopup()).toBeNull()
    expect(screen.queryByText('Garden')).toBeNull()
    expect(document.querySelector('.leaflet-popup')).toBeNull()
  })

  it('opens a permanent tooltip with the layer and removes it with the layer', () => {
    const handle = newHandle()
    const { container, update } = renderControlled(true, (show) => (
      <TestMap handle={handle}>
        {show ? (
          <CircleMarker center={CENTER} radius={5}>
            <Tooltip permanent direction="top">
              Home
            </Tooltip>
          </CircleMarker>
        ) : null}
      </TestMap>
    ))

    expect(screen.getByText('Home').closest('.leaflet-tooltip')).not.toBeNull()

    update(false)
    expect(container.querySelector('.leaflet-tooltip')).toBeNull()
  })

  it('does not relayout an open tooltip when its text is unchanged', () => {
    const handle = newHandle()
    const { update } = renderControlled(0, (tick) => (
      <TestMap handle={handle}>
        <CircleMarker center={CENTER} radius={tick + 5}>
          <Tooltip permanent>Home</Tooltip>
        </CircleMarker>
      </TestMap>
    ))
    const marker = layersOf(handle.map!, L.CircleMarker)[0]
    const relayout = vi.spyOn(marker.getTooltip()!, 'update')

    update(1)
    expect(relayout).not.toHaveBeenCalled()
  })

  it('refuses a popup directly under the map', () => {
    vi.spyOn(console, 'error').mockImplementation(() => {})
    expect(() =>
      render(
        <TestMap handle={newHandle()}>
          <Popup>Lost</Popup>
        </TestMap>,
      ),
    ).toThrow(/inside a Marker/)
  })
})

describe('useMapEvents', () => {
  it('delivers map events while mounted and stops after unmount', () => {
    const handle = newHandle()
    const click = vi.fn()
    function ClickListener() {
      useMapEvents({ click })
      return null
    }
    const { update } = renderControlled(true, (show) => (
      <TestMap handle={handle}>{show ? <ClickListener /> : null}</TestMap>
    ))
    const map = handle.map!
    const latlng = L.latLng(CENTER)

    map.fire('click', { latlng })
    expect(click).toHaveBeenCalledTimes(1)
    expect(click.mock.calls[0][0].latlng).toBe(latlng)

    update(false)
    map.fire('click', { latlng })
    expect(click).toHaveBeenCalledTimes(1)
  })
})
