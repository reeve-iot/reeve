export interface NegotiatedCodecs {
  video: string | null
  audio: string | null
}

const NONE: NegotiatedCodecs = { video: null, audio: null }

const STATIC_PAYLOADS = new Map([
  ['0', 'PCMU'],
  ['8', 'PCMA'],
  ['9', 'G722'],
])

const NOT_MEDIA = new Set(['rtx', 'red', 'ulpfec', 'flexfec-03', 'cn', 'telephone-event'])

const CANONICAL = new Map([
  ['opus', 'Opus'],
  ['h264', 'H264'],
  ['h265', 'H265'],
  ['vp8', 'VP8'],
  ['vp9', 'VP9'],
  ['av1', 'AV1'],
])

interface Section {
  media: string
  payloads: string[]
  rejected: boolean
  rtpmap: Map<string, string>
}

function parseSections(sdp: string): Section[] {
  const sections: Section[] = []
  let current: Section | null = null

  for (const raw of sdp.split(/\r\n|\r|\n/)) {
    const line = raw.trim()
    if (line.startsWith('m=')) {
      const fields = line.slice(2).split(/\s+/)
      current = { media: fields[0], payloads: fields.slice(3), rejected: fields[1] === '0', rtpmap: new Map() }
      sections.push(current)
      continue
    }

    if (!current) continue
    if (line === 'a=inactive') {
      current.rejected = true
      continue
    }

    const rtpmap = /^a=rtpmap:(\S+)\s+([^/\s]+)/.exec(line)
    if (rtpmap) current.rtpmap.set(rtpmap[1], rtpmap[2])
  }

  return sections
}

function chosen(section: Section): string | null {
  if (section.rejected) return null

  for (const payload of section.payloads) {
    const name = section.rtpmap.get(payload) ?? STATIC_PAYLOADS.get(payload)
    if (name && !NOT_MEDIA.has(name.toLowerCase())) return CANONICAL.get(name.toLowerCase()) ?? name
  }

  return null
}

export function codecsFromSdp(sdp: string | null | undefined): NegotiatedCodecs {
  if (!sdp) return NONE

  const sections = parseSections(sdp)
  const first = (media: string) => {
    const section = sections.find((candidate) => candidate.media === media)
    return section ? chosen(section) : null
  }

  return { video: first('video'), audio: first('audio') }
}

function described(codec: string): { name: string; audio: boolean } {
  const lower = codec.toLowerCase()
  if (lower.startsWith('avc1') || lower.startsWith('avc3')) return { name: 'H264', audio: false }
  if (lower.startsWith('hvc1') || lower.startsWith('hev1')) return { name: 'H265', audio: false }
  if (lower.startsWith('av01')) return { name: 'AV1', audio: false }
  if (lower.startsWith('vp09') || lower === 'vp9') return { name: 'VP9', audio: false }
  if (lower.startsWith('mp4a.40')) return { name: 'AAC', audio: true }
  if (lower.startsWith('opus')) return { name: 'Opus', audio: true }
  return { name: codec, audio: false }
}

export function codecsFromMimeType(mimeType: string | null | undefined): NegotiatedCodecs {
  if (!mimeType) return NONE

  const listed = /codecs\s*=\s*"?([^"]+)"?/i.exec(mimeType)
  if (!listed) return NONE

  const codecs = listed[1].split(',').map((codec) => codec.trim()).filter(Boolean).map(described)

  return {
    video: codecs.find((codec) => !codec.audio)?.name ?? null,
    audio: codecs.find((codec) => codec.audio)?.name ?? null,
  }
}
