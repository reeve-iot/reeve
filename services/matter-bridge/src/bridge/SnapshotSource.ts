export interface CapturedSnapshot {
  readonly data: Uint8Array;
  readonly width: number;
  readonly height: number;
}

export interface SnapshotSource {
  capture(logicalDeviceId: string, fabricIndex?: number): Promise<CapturedSnapshot>;
}
