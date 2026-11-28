const FINDINGS_CHANGED = 'reeve:deviceModelFindingsChanged'
const HUB_CONNECTED = 'reeve:deviceHubConnected'

export function relayDeviceModelFindingsChanged(payload: unknown) {
  window.dispatchEvent(new CustomEvent(FINDINGS_CHANGED, { detail: payload }))
}

export function relayDeviceHubConnected() {
  window.dispatchEvent(new CustomEvent(HUB_CONNECTED))
}

export function subscribeToDeviceModelFindings(onChanged: (payload: unknown) => void, onConnected: () => void): () => void {
  const changed = (event: Event) => onChanged((event as CustomEvent<unknown>).detail)
  window.addEventListener(FINDINGS_CHANGED, changed)
  window.addEventListener(HUB_CONNECTED, onConnected)
  return () => {
    window.removeEventListener(FINDINGS_CHANGED, changed)
    window.removeEventListener(HUB_CONNECTED, onConnected)
  }
}
