export async function loadMediaModule(backendUrl: string | undefined) {
  if (backendUrl === undefined) return undefined;
  return import("./NodeDataChannelMediaPort.js");
}
