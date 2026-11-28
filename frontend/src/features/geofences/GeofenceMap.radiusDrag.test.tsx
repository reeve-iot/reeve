import { useState } from 'react'
import { waitFor } from '@testing-library/react'
import { beforeEach, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import { GeofenceMap } from './GeofenceMap'

vi.unmock('leaflet')
vi.unmock('../../lib/map')

const GEOFENCE = {
  id: 'b1a7c6d4-0000-4000-8000-000000000001',
  name: 'dom',
  latitude: 55.111165,
  longitude: 18.110795,
  radiusMeters: 100,
}

beforeEach(() => {
  vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(400)
  vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(300)
})

function press(target: EventTarget, type: string, x: number) {
  target.dispatchEvent(new MouseEvent(type, { bubbles: true, cancelable: true, clientX: x, clientY: 100, button: 1, buttons: 1 }))
}

function Editor({ onRadiusChange }: { onRadiusChange: (radius: number) => void }) {
  const [radius, setRadius] = useState(GEOFENCE.radiusMeters)
  return (
    <GeofenceMap
      geofences={[{ ...GEOFENCE, radiusMeters: radius }] as never}
      editableGeofenceId={GEOFENCE.id}
      onRadiusChange={(next) => {
        onRadiusChange(next)
        setRadius(next)
      }}
    />
  )
}

it('keeps following the radius handle while the map re-renders during the drag', async () => {
  const onRadiusChange = vi.fn()
  const { container } = render(<Editor onRadiusChange={onRadiusChange} />)
  const handle = container.querySelector('.leaflet-marker-icon')!
  expect(handle).not.toBeNull()

  press(handle, 'mousedown', 100)
  for (let step = 1; step <= 5; step += 1) {
    press(document.body, 'mousemove', 100 + step * 10)
    await waitFor(() => expect(onRadiusChange.mock.calls.length).toBeGreaterThanOrEqual(step))
  }
  press(document.body, 'mouseup', 150)

  expect(onRadiusChange.mock.calls.length).toBeGreaterThanOrEqual(5)
})
