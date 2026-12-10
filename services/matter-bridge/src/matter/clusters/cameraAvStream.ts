import { CameraAvStreamManagementServer } from "@matter/main/behaviors/camera-av-stream-management";
import { CameraAvStreamManagement } from "@matter/main/clusters/camera-av-stream-management";
import { Status, StatusResponseError, StreamUsage } from "@matter/main/types";

import { getEndpointRuntime } from "../EndpointRuntime.js";

export const SNAPSHOT_RESOLUTION = { width: 1920, height: 1080 } as const;

const SNAPSHOT_STREAM_ID = 1;

export const MIN_VIDEO_RESOLUTION = { width: 320, height: 180 } as const;

export const MAX_VIDEO_RESOLUTION = { width: 1920, height: 1080 } as const;

export const MAX_FRAME_RATE = 30;

export const MIN_BIT_RATE = 64_000;

export const MAX_BIT_RATE = 4_000_000;

export const KEY_FRAME_INTERVAL_MS = 2000;

const MAX_CONTENT_BUFFER_SIZE = 1_048_576;

const SUPPORTED_STREAM_USAGES: readonly StreamUsage[] = [StreamUsage.LiveView];

export const DEFAULT_VIDEO_STREAM_REQUEST: CameraAvStreamManagement.VideoStreamAllocateRequest = {
  streamUsage: StreamUsage.LiveView,
  videoCodec: CameraAvStreamManagement.VideoCodec.H264,
  minFrameRate: 1,
  maxFrameRate: MAX_FRAME_RATE,
  minResolution: MIN_VIDEO_RESOLUTION,
  maxResolution: MAX_VIDEO_RESOLUTION,
  minBitRate: MIN_BIT_RATE,
  maxBitRate: MAX_BIT_RATE,
  keyFrameInterval: KEY_FRAME_INTERVAL_MS,
};

async function captureSnapshotThrough(endpointId: string): Promise<CameraAvStreamManagement.CaptureSnapshotResponse> {
  const runtime = getEndpointRuntime(endpointId);
  const source = runtime?.snapshotSource;
  if (runtime === undefined || source === undefined) {
    throw new StatusResponseError("no snapshot source for this endpoint", Status.Failure);
  }
  let frame;
  try {
    frame = await source.capture(runtime.member.reeveDeviceId, runtime.fabricIndex ?? 0);
  } catch (error) {
    console.warn("[matter-bridge] bridge.snapshot_failed", {
      endpoint: endpointId,
      error: error instanceof Error ? error.message : String(error),
    });
    throw new StatusResponseError("the camera could not produce a frame", Status.Failure);
  }
  return {
    data: frame.data,
    imageCodec: CameraAvStreamManagement.ImageCodec.Jpeg,
    resolution: { width: frame.width, height: frame.height },
  };
}

function validatedStreamPriorities(
  requested: readonly StreamUsage[],
  supported: readonly StreamUsage[],
  allocatedStreamCount: number,
): StreamUsage[] {
  if (allocatedStreamCount > 0) {
    throw new StatusResponseError("streams are allocated; stream priorities cannot be changed", Status.InvalidInState);
  }
  if (requested.length === 0) {
    throw new StatusResponseError("stream priorities cannot be empty", Status.ConstraintError);
  }
  const unsupported = requested.filter((usage) => !supported.includes(usage));
  if (unsupported.length > 0) {
    throw new StatusResponseError(
      `stream usage(s) ${unsupported.join(", ")} are not in SupportedStreamUsages`,
      Status.ConstraintError,
    );
  }
  return [...requested];
}

function sameVideoStream(
  stream: CameraAvStreamManagement.VideoStream,
  request: CameraAvStreamManagement.VideoStreamAllocateRequest,
): boolean {
  return (
    stream.streamUsage === request.streamUsage &&
    stream.videoCodec === request.videoCodec &&
    stream.minFrameRate === request.minFrameRate &&
    stream.maxFrameRate === request.maxFrameRate &&
    stream.minResolution.width === request.minResolution.width &&
    stream.minResolution.height === request.minResolution.height &&
    stream.maxResolution.width === request.maxResolution.width &&
    stream.maxResolution.height === request.maxResolution.height &&
    stream.minBitRate === request.minBitRate &&
    stream.maxBitRate === request.maxBitRate &&
    stream.keyFrameInterval === request.keyFrameInterval
  );
}

function sameAudioStream(
  stream: CameraAvStreamManagement.AudioStream,
  request: CameraAvStreamManagement.AudioStreamAllocateRequest,
): boolean {
  return (
    stream.streamUsage === request.streamUsage &&
    stream.audioCodec === request.audioCodec &&
    stream.channelCount === request.channelCount &&
    stream.sampleRate === request.sampleRate &&
    stream.bitRate === request.bitRate &&
    stream.bitDepth === request.bitDepth
  );
}

function allocateStream<T extends { referenceCount: number }>(
  streams: readonly T[],
  idOf: (stream: T) => number,
  matches: (stream: T) => boolean,
  make: (id: number) => T,
): { streams: T[]; id: number } {
  const next = [...streams];
  const index = next.findIndex(matches);
  if (index >= 0) {
    const found = next[index]!;
    next[index] = { ...found, referenceCount: found.referenceCount + 1 };
    return { streams: next, id: idOf(found) };
  }
  const id = next.reduce((max, s) => Math.max(max, idOf(s)), 0) + 1;
  next.push(make(id));
  return { streams: next, id };
}

function deallocateStream<T extends { referenceCount: number }>(
  streams: readonly T[],
  idOf: (stream: T) => number,
  id: number,
  what: string,
): T[] {
  const next = [...streams];
  const index = next.findIndex((s) => idOf(s) === id);
  if (index < 0) {
    throw new StatusResponseError(`${what} stream ${id} not found`, Status.NotFound);
  }
  const found = next[index]!;
  if (found.referenceCount > 1) {
    next[index] = { ...found, referenceCount: found.referenceCount - 1 };
  } else {
    next.splice(index, 1);
  }
  return next;
}

export class ReeveSnapshotCameraServer extends CameraAvStreamManagementServer.with("Snapshot") {
  override snapshotStreamAllocate(): CameraAvStreamManagement.SnapshotStreamAllocateResponse {
    return { snapshotStreamId: SNAPSHOT_STREAM_ID };
  }

  override snapshotStreamDeallocate(): void {
    return;
  }

  override captureSnapshot(
    _request: CameraAvStreamManagement.CaptureSnapshotRequest,
  ): Promise<CameraAvStreamManagement.CaptureSnapshotResponse> {
    return captureSnapshotThrough(this.endpoint.id);
  }

  override setStreamPriorities(request: CameraAvStreamManagement.SetStreamPrioritiesRequest): void {
    this.state.streamUsagePriorities = validatedStreamPriorities(
      request.streamPriorities,
      this.state.supportedStreamUsages,
      this.state.allocatedSnapshotStreams.length,
    );
  }
}

export class ReeveFullCameraServer extends CameraAvStreamManagementServer.with("Snapshot", "Video", "Audio") {
  override snapshotStreamAllocate(): CameraAvStreamManagement.SnapshotStreamAllocateResponse {
    return { snapshotStreamId: SNAPSHOT_STREAM_ID };
  }

  override snapshotStreamDeallocate(): void {
    return;
  }

  override captureSnapshot(
    _request: CameraAvStreamManagement.CaptureSnapshotRequest,
  ): Promise<CameraAvStreamManagement.CaptureSnapshotResponse> {
    return captureSnapshotThrough(this.endpoint.id);
  }

  override videoStreamAllocate(
    request: CameraAvStreamManagement.VideoStreamAllocateRequest,
  ): CameraAvStreamManagement.VideoStreamAllocateResponse {
    const { streams, id } = allocateStream(
      this.state.allocatedVideoStreams,
      (s) => s.videoStreamId,
      (s) => sameVideoStream(s, request),
      (videoStreamId) => ({
        videoStreamId,
        streamUsage: request.streamUsage,
        videoCodec: request.videoCodec,
        minFrameRate: request.minFrameRate,
        maxFrameRate: request.maxFrameRate,
        minResolution: request.minResolution,
        maxResolution: request.maxResolution,
        minBitRate: request.minBitRate,
        maxBitRate: request.maxBitRate,
        keyFrameInterval: request.keyFrameInterval,
        referenceCount: 1,
      }),
    );
    this.state.allocatedVideoStreams = streams;
    return { videoStreamId: id };
  }

  override videoStreamDeallocate(request: CameraAvStreamManagement.VideoStreamDeallocateRequest): void {
    this.state.allocatedVideoStreams = deallocateStream(
      this.state.allocatedVideoStreams,
      (s) => s.videoStreamId,
      request.videoStreamId,
      "video",
    );
  }

  override audioStreamAllocate(
    request: CameraAvStreamManagement.AudioStreamAllocateRequest,
  ): CameraAvStreamManagement.AudioStreamAllocateResponse {
    const { streams, id } = allocateStream(
      this.state.allocatedAudioStreams,
      (s) => s.audioStreamId,
      (s) => sameAudioStream(s, request),
      (audioStreamId) => ({
        audioStreamId,
        streamUsage: request.streamUsage,
        audioCodec: request.audioCodec,
        channelCount: request.channelCount,
        sampleRate: request.sampleRate,
        bitRate: request.bitRate,
        bitDepth: request.bitDepth,
        referenceCount: 1,
      }),
    );
    this.state.allocatedAudioStreams = streams;
    return { audioStreamId: id };
  }

  override audioStreamDeallocate(request: CameraAvStreamManagement.AudioStreamDeallocateRequest): void {
    this.state.allocatedAudioStreams = deallocateStream(
      this.state.allocatedAudioStreams,
      (s) => s.audioStreamId,
      request.audioStreamId,
      "audio",
    );
  }

  override setStreamPriorities(request: CameraAvStreamManagement.SetStreamPrioritiesRequest): void {
    this.state.streamUsagePriorities = validatedStreamPriorities(
      request.streamPriorities,
      this.state.supportedStreamUsages,
      this.state.allocatedVideoStreams.length +
        this.state.allocatedAudioStreams.length +
        this.state.allocatedSnapshotStreams.length,
    );
  }
}

function commonDefaults(): Record<string, unknown> {
  return {
    maxConcurrentEncoders: 1,
    maxEncodedPixelRate: MAX_VIDEO_RESOLUTION.width * MAX_VIDEO_RESOLUTION.height * MAX_FRAME_RATE,
    snapshotCapabilities: [
      {
        resolution: SNAPSHOT_RESOLUTION,
        maxFrameRate: 1,
        imageCodec: CameraAvStreamManagement.ImageCodec.Jpeg,
        requiresEncodedPixels: false,
      },
    ],
    maxNetworkBandwidth: 8192,
    allocatedSnapshotStreams: [],
    supportedStreamUsages: [...SUPPORTED_STREAM_USAGES],
    streamUsagePriorities: [...SUPPORTED_STREAM_USAGES],
  };
}

export function snapshotCameraDefaults(): Record<string, unknown> {
  return commonDefaults();
}

export function fullCameraDefaults(): Record<string, unknown> {
  return {
    ...commonDefaults(),
    maxContentBufferSize: MAX_CONTENT_BUFFER_SIZE,
    videoSensorParams: {
      sensorWidth: MAX_VIDEO_RESOLUTION.width,
      sensorHeight: MAX_VIDEO_RESOLUTION.height,
      maxFps: MAX_FRAME_RATE,
    },
    minViewportResolution: MIN_VIDEO_RESOLUTION,
    rateDistortionTradeOffPoints: [
      {
        codec: CameraAvStreamManagement.VideoCodec.H264,
        resolution: MAX_VIDEO_RESOLUTION,
        minBitRate: MIN_BIT_RATE,
      },
    ],
    currentFrameRate: 0,
    allocatedVideoStreams: [],
    viewport: { x1: 0, y1: 0, x2: MAX_VIDEO_RESOLUTION.width, y2: MAX_VIDEO_RESOLUTION.height },
    microphoneCapabilities: {
      maxNumberOfChannels: 1,
      supportedCodecs: [CameraAvStreamManagement.AudioCodec.Opus],
      supportedSampleRates: [48_000],
      supportedBitDepths: [16],
    },
    allocatedAudioStreams: [],
    microphoneMuted: false,
    microphoneVolumeLevel: 0,
    microphoneMaxLevel: 0,
    microphoneMinLevel: 0,
  };
}
