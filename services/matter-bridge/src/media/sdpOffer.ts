import { WebRtcOfferUnsupportedError } from "../bridge/WebRtcMediaPort.js";

export interface OfferedFormat {
  readonly payloadType: number;
  readonly encoding: string;
  readonly fmtp: string | undefined;
}

export interface VideoAnswer {
  readonly mid: string;
  readonly payloadType: number;
  readonly fmtp: string | undefined;
}

export interface IdleAnswer {
  readonly kind: "audio" | "video";
  readonly mid: string;
  readonly format: OfferedFormat;
}

export interface AnswerPlan {
  readonly video: VideoAnswer;
  readonly idle: readonly IdleAnswer[];
}

type Direction = "sendrecv" | "sendonly" | "recvonly" | "inactive";

interface OfferedSection {
  readonly kind: string;
  readonly mid: string;
  readonly rejected: boolean;
  readonly direction: Direction;
  readonly formats: readonly OfferedFormat[];
}

const STATIC_ENCODINGS: Readonly<Record<number, string>> = { 0: "PCMU/8000", 8: "PCMA/8000", 9: "G722/8000" };

const PLACEHOLDER_ENCODINGS: Readonly<Record<"audio" | "video", string>> = { audio: "PCMU/8000", video: "VP8/90000" };

const DIRECTIONS = new Set<string>(["sendrecv", "sendonly", "recvonly", "inactive"]);

export function planAnswer(sdp: string): AnswerPlan {
  const sections = parseSections(sdp);
  const receivable = sections.filter(
    (s) => s.kind === "video" && !s.rejected && (s.direction === "recvonly" || s.direction === "sendrecv"),
  );

  let chosen: { section: OfferedSection; format: OfferedFormat } | undefined;
  for (const section of receivable) {
    const format = section.formats.find((f) => isH264(f) && packetizationMode(f) === 1);
    if (format !== undefined) {
      chosen = { section, format };
      break;
    }
  }

  if (chosen === undefined) {
    const modeZeroOnly = receivable.some((s) => s.formats.some(isH264));
    throw new WebRtcOfferUnsupportedError(
      modeZeroOnly
        ? "The offer carries H.264 only at packetization-mode 0; the bridge sends FU-A fragments (mode 1)."
        : "The offer carries no receivable H.264 video, the only codec the bridge sends.",
    );
  }

  const idle: IdleAnswer[] = [];
  for (const section of sections) {
    if (section === chosen.section || section.rejected) continue;
    if (section.kind !== "audio" && section.kind !== "video") continue;
    const named = section.formats.find((f) => f.encoding.length > 0);
    const first = section.formats[0];
    if (first === undefined) continue;
    const format = named ?? { payloadType: first.payloadType, encoding: PLACEHOLDER_ENCODINGS[section.kind], fmtp: undefined };
    idle.push({ kind: section.kind, mid: section.mid, format });
  }

  return {
    video: { mid: chosen.section.mid, payloadType: chosen.format.payloadType, fmtp: chosen.format.fmtp },
    idle,
  };
}

function isH264(format: OfferedFormat): boolean {
  const [name, clock] = format.encoding.split("/");
  return name?.toUpperCase() === "H264" && clock === "90000";
}

function packetizationMode(format: OfferedFormat): number {
  for (const parameter of (format.fmtp ?? "").split(";")) {
    const [key, value] = parameter.split("=").map((part) => part.trim());
    if (key?.toLowerCase() === "packetization-mode") return Number(value);
  }
  return 0;
}

interface SectionDraft {
  kind: string;
  mid: string;
  rejected: boolean;
  direction: Direction | undefined;
  readonly payloadTypes: number[];
  readonly encodings: Map<number, string>;
  readonly fmtps: Map<number, string>;
}

function newSectionDraft(line: string, index: number): SectionDraft {
  const [kind = "", port = "", , ...formats] = line.slice(2).split(/\s+/);
  return {
    kind,
    mid: String(index),
    rejected: port === "0",
    direction: undefined,
    payloadTypes: formats.map(Number).filter(Number.isInteger),
    encodings: new Map(),
    fmtps: new Map(),
  };
}

function applySectionAttribute(current: SectionDraft, key: string, value: string): void {
  if (key === "mid") {
    current.mid = value;
  } else if (key === "rtpmap" || key === "fmtp") {
    const [payloadType = "", rest = ""] = splitOnce(value, " ");
    (key === "rtpmap" ? current.encodings : current.fmtps).set(Number(payloadType), rest.trim());
  }
}

function parseSections(sdp: string): OfferedSection[] {
  const drafts: SectionDraft[] = [];
  let sessionDirection: Direction = "sendrecv";

  for (const raw of sdp.split(/\r?\n/)) {
    const line = raw.trim();
    if (line.startsWith("m=")) {
      drafts.push(newSectionDraft(line, drafts.length));
      continue;
    }
    if (!line.startsWith("a=")) continue;
    const [key = "", value = ""] = splitOnce(line.slice(2), ":");
    const current = drafts.at(-1);
    if (DIRECTIONS.has(key) && value === "") {
      if (current === undefined) sessionDirection = key as Direction;
      else current.direction = key as Direction;
    } else if (current !== undefined) {
      applySectionAttribute(current, key, value);
    }
  }

  return drafts.map((draft) => ({
    kind: draft.kind,
    mid: draft.mid,
    rejected: draft.rejected,
    direction: draft.direction ?? sessionDirection,
    formats: draft.payloadTypes.map((payloadType) => ({
      payloadType,
      encoding: draft.encodings.get(payloadType) ?? (draft.kind === "audio" ? STATIC_ENCODINGS[payloadType] : undefined) ?? "",
      fmtp: draft.fmtps.get(payloadType),
    })),
  }));
}

function splitOnce(text: string, separator: string): [string, string] {
  const at = text.indexOf(separator);
  return at < 0 ? [text, ""] : [text.slice(0, at), text.slice(at + separator.length)];
}
