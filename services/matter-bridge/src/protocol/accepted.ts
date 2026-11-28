export const ACCEPTED_STATUS_VALUES = ["Accepted", "Queued", "Completed", "Succeeded"] as const;

export type AcceptedStatus = (typeof ACCEPTED_STATUS_VALUES)[number];

export const ACCEPTED_STATUS_SET: ReadonlySet<string> = new Set(ACCEPTED_STATUS_VALUES);
