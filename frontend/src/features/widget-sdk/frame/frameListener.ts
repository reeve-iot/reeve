import type { Stop } from '../contract/sdk'
import { helloSchema } from './messageSchemas'

const frames = new Map<HTMLIFrameElement, (port: MessagePort) => void>()

function receive(event: MessageEvent) {
  const source = event.source as Window | null
  const [port, ...others] = event.ports
  if (event.origin !== 'null' || source === null || !port || others.length > 0) return
  if (!helloSchema.safeParse(event.data).success) return
  for (const [iframe, hello] of frames) {
    if (iframe.contentWindow === source) {
      hello(port)
      return
    }
  }
}

export function listenForFrame(iframe: HTMLIFrameElement, hello: (port: MessagePort) => void): Stop {
  if (frames.size === 0) window.addEventListener('message', receive)
  frames.set(iframe, hello)
  return () => {
    if (frames.get(iframe) !== hello) return
    frames.delete(iframe)
    if (frames.size === 0) window.removeEventListener('message', receive)
  }
}
