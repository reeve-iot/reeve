export declare const FMP4_TIMESCALE: number;
export declare const FMP4_FRAME_DURATION_TICKS: number;
export declare const FMP4_SAMPLES_PER_FRAGMENT: number;
export declare const FMP4_WIDTH: number;
export declare const FMP4_HEIGHT: number;
export declare const FMP4_TRACK_ID: number;
export declare const FMP4_SPS: Uint8Array;
export declare const FMP4_PPS: Uint8Array;

export declare function initSegment(): Uint8Array;

export declare function fragment(sequenceNumber: number): Uint8Array;
