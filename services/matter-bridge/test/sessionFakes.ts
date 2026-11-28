import type { SessionEnvelope } from "@reeve-iot/workload-client";
import type { SessionPublisher } from "../src/session/SessionBridgeClient.js";

export interface RecordedData {
  readonly envelope: SessionEnvelope;
}

export class FakeSessionPublisher implements SessionPublisher {
  readonly sent: SessionEnvelope[] = [];
  accept = true;

  publishData(envelope: SessionEnvelope): boolean {
    if (!this.accept) {
      return false;
    }
    this.sent.push(envelope);
    return true;
  }

  withDataKind(dataKind: string): SessionEnvelope[] {
    return this.sent.filter((e) => e.dataKind === dataKind);
  }
}
