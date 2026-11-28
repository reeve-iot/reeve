export interface MediaTicket {
  readonly ticket: string;
  readonly streamPath: string;
  readonly expiresAtUtc: string | undefined;
}

export interface MediaTicketSource {
  request(logicalDeviceId: string, fabricIndex: number): Promise<MediaTicket>;
}
