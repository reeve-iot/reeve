import { describe, expect, it } from 'vitest'
import {
  mediaPlaneAggregatesSchema,
  mediaPlaneCameraRowSchema,
  mediaPlaneCamerasResponseSchema,
  mediaPlaneDeploymentSchema,
  mediaPlaneHardwareProbeEntrySchema,
  mediaPlaneHardwareResponseSchema,
  mediaPlaneStatusResponseSchema,
  mediaPlaneSwitchSetSchema,
  mediaPlaneSwitchStateSchema,
  mediaPlaneTimeoutsSchema,
  mediaPlaneViewerFailureShareSchema,
  mediaPlaneViewerIceStatusSchema,
  updateMediaPlaneSwitchesRequestSchema,
} from './generated/plugins'
import { mediaPlaneViewerStatsBucketSchema, mediaPlaneViewerStatsResponseSchema } from './mediaPlaneContracts'

const MIRRORED_MEMBERS: ReadonlyArray<readonly [string, { shape: object }, readonly string[]]> = [
  ['MediaPlaneDeployment', mediaPlaneDeploymentSchema, ['planeConfigured', 'remuxConfigured', 'servesIngest', 'missingSettings']],
  ['MediaPlaneSwitchState', mediaPlaneSwitchStateSchema, ['declared', 'effective', 'disabledReason']],
  ['MediaPlaneSwitchSet', mediaPlaneSwitchSetSchema, ['webRtc', 'fmp4', 'transcoding', 'forceTranscode']],
  ['MediaPlaneAggregates', mediaPlaneAggregatesSchema, ['registeredPaths', 'webRtcSessions', 'rtspReaders', 'transcodedStreams', 'ingestSessionsOnThisReplica', 'ingestCapacityOnThisReplica']],
  ['MediaPlaneTimeouts', mediaPlaneTimeoutsSchema, ['planeReadTimeoutSeconds', 'ingestBudgetSeconds', 'whepWaitSeconds']],
  ['MediaPlaneStatusResponse', mediaPlaneStatusResponseSchema, ['deployment', 'controlApiReachable', 'remuxReachable', 'switches', 'aggregates', 'timeouts', 'encoderHardware', 'viewerIce']],
  ['MediaPlaneCameraRow', mediaPlaneCameraRowSchema, ['path', 'deviceId', 'deviceName', 'publishedVideoCodec', 'ready', 'readySinceUtc', 'readers', 'bytesReceived', 'bytesSent', 'transcoded', 'transcodeHardware']],
  ['MediaPlaneCamerasResponse', mediaPlaneCamerasResponseSchema, ['cameras', 'orphanPaths']],
  ['MediaPlaneHardwareProbeEntry', mediaPlaneHardwareProbeEntrySchema, ['codec', 'requestedAccelerator', 'available', 'reportedName']],
  ['MediaPlaneHardwareResponse', mediaPlaneHardwareResponseSchema, ['configuredEncoderHardware', 'remuxReachable', 'probedAtUtc', 'entries']],
  ['UpdateMediaPlaneSwitchesRequest', updateMediaPlaneSwitchesRequestSchema, ['webRtcEnabled', 'fmp4Enabled', 'transcodingEnabled', 'forceTranscodeEnabled']],
  ['MediaPlaneViewerIceStatus', mediaPlaneViewerIceStatusSchema, ['planeHasNoOffLanAddress']],
  ['MediaPlaneViewerFailureShare', mediaPlaneViewerFailureShareSchema, ['answered', 'iceFailed', 'fellBack', 'noFallback', 'unreported', 'share']],
  ['MediaPlaneViewerStatsBucket', mediaPlaneViewerStatsBucketSchema, ['viewerNetwork', 'result', 'pair', 'count']],
  ['MediaPlaneViewerStats', mediaPlaneViewerStatsResponseSchema, ['window', 'negotiations', 'answered', 'buckets', 'outside', 'noSrflx']],
]

describe('media plane contract mirror', () => {
  it('keeps a switch turned off by the deployment apart from one an operator turned off', () => {
    const parsed = mediaPlaneSwitchSetSchema.parse({
      webRtc: { declared: true, effective: false, disabledReason: 'the plane is not configured' },
      fmp4: { declared: false, effective: false, disabledReason: null },
      transcoding: { declared: true, effective: true, disabledReason: null },
      forceTranscode: { declared: true, effective: false, disabledReason: 'the remux is not configured' },
    })

    expect(parsed.forceTranscode.declared).toBe(true)
    expect(parsed.forceTranscode.effective).toBe(false)
    expect(parsed.webRtc.declared).toBe(true)
    expect(parsed.webRtc.effective).toBe(false)
    expect(parsed.webRtc.disabledReason).toBe('the plane is not configured')
    expect(parsed.fmp4.disabledReason).toBeNull()
  })

  it('rejects a status payload missing a member the backend records', () => {
    const status = {
      deployment: {
        planeConfigured: true,
        remuxConfigured: true,
        servesIngest: false,
        missingSettings: [],
      },
      controlApiReachable: true,
      remuxReachable: true,
      switches: {
        webRtc: { declared: true, effective: true, disabledReason: null },
        fmp4: { declared: true, effective: true, disabledReason: null },
        transcoding: { declared: false, effective: false, disabledReason: null },
        forceTranscode: { declared: false, effective: false, disabledReason: null },
      },
      aggregates: {
        registeredPaths: 3,
        webRtcSessions: 1,
        rtspReaders: 2,
        transcodedStreams: 0,
        ingestSessionsOnThisReplica: 1,
        ingestCapacityOnThisReplica: 8,
      },
      timeouts: { planeReadTimeoutSeconds: 2.5, ingestBudgetSeconds: 10, whepWaitSeconds: 5 },
      encoderHardware: 'vaapi',
      viewerIce: null,
    }

    expect(mediaPlaneStatusResponseSchema.parse(status).encoderHardware).toBe('vaapi')

    const withoutTimeouts: Record<string, unknown> = { ...status }
    delete withoutTimeouts.timeouts
    expect(() => mediaPlaneStatusResponseSchema.parse(withoutTimeouts)).toThrow()
  })

  it.each(MIRRORED_MEMBERS)('mirrors every %s member, and no invented ones', (_type, schema, members) => {
    expect(Object.keys(schema.shape).sort()).toEqual([...members].sort())
  })

  it('refuses a statistics bucket whose class is an address', () => {
    const bucket = { viewerNetwork: 'outside', result: 'connected', pair: 'stun', count: 1 }

    expect(mediaPlaneViewerStatsBucketSchema.parse(bucket).pair).toBe('stun')
    expect(() => mediaPlaneViewerStatsBucketSchema.parse({ ...bucket, viewerNetwork: '203.0.113.1' })).toThrow()
    expect(() => mediaPlaneViewerStatsBucketSchema.parse({ ...bucket, pair: '203.0.113.1:5000' })).toThrow()
  })

  it('keeps a transcoded camera row intact, orphan paths beside it', () => {
    const parsed = mediaPlaneCamerasResponseSchema.parse({
      cameras: [
        {
          path: 'front-door',
          deviceId: '44444444-4444-4444-8444-444444444444',
          deviceName: 'Front door',
          publishedVideoCodec: 'H264',
          ready: true,
          readySinceUtc: '2026-09-02T08:14:00Z',
          readers: 2,
          bytesReceived: 918273645,
          bytesSent: 1029384756,
          transcoded: true,
          transcodeHardware: 'vaapi',
        },
      ],
      orphanPaths: ['someones-handwritten-path'],
    })

    expect(parsed.cameras[0].deviceName).toBe('Front door')
    expect(parsed.cameras[0].transcodeHardware).toBe('vaapi')
    expect(parsed.orphanPaths).toEqual(['someones-handwritten-path'])
  })

  it('keeps an unavailable probe entry intact through the hardware schema', () => {
    const parsed = mediaPlaneHardwareResponseSchema.parse({
      configuredEncoderHardware: null,
      remuxReachable: true,
      probedAtUtc: '2026-09-02T08:14:00Z',
      entries: [
        { codec: 'h264', requestedAccelerator: 'vaapi', available: false, reportedName: null },
        { codec: 'h264', requestedAccelerator: 'cpu', available: true, reportedName: 'libx264' },
      ],
    })

    expect(parsed.configuredEncoderHardware).toBeNull()
    expect(parsed.entries[0].available).toBe(false)
    expect(parsed.entries[1].reportedName).toBe('libx264')
  })
})
