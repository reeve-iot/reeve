import type { Stop } from '../contract/sdk'
import { helloSchema } from './messageSchemas'

const frames = new Map<HTMLIFrameElement, (target: Window) => void>()

function receive(event: MessageEvent) {
  const source = event.source as Window | null
  if (source === null || !helloSchema.safeParse(event.data).success) return
  for (const [iframe, hello] of frames) {
    if (iframe.contentWindow === source) {
      hello(source)
      return
    }
  }
}

export function listenForFrame(iframe: HTMLIFrameElement, hello: (target: Window) => void): Stop {
  if (frames.size === 0) window.addEventListener('message', receive)
  frames.set(iframe, hello)
  return () => {
    if (frames.get(iframe) !== hello) return
    frames.delete(iframe)
    if (frames.size === 0) window.removeEventListener('message', receive)
  }
}
