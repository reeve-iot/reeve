import { beforeEach, describe, expect, it, vi } from "vitest";

const mediaModuleLoaded = vi.hoisted(() => vi.fn());

vi.mock("../src/media/NodeDataChannelMediaPort.js", () => {
  mediaModuleLoaded();
  return { NodeDataChannelMediaPort: class {} };
});

import { loadMediaModule } from "../src/media/loadMediaModule.js";

describe("loadMediaModule", () => {
  beforeEach(() => mediaModuleLoaded.mockClear());

  it("does not load the native media module without a backend URL", async () => {
    await expect(loadMediaModule(undefined)).resolves.toBeUndefined();
    expect(mediaModuleLoaded).not.toHaveBeenCalled();
  });

  it("loads the media module when a backend URL is configured", async () => {
    await expect(loadMediaModule("http://backend:8080")).resolves.toHaveProperty("NodeDataChannelMediaPort");
    expect(mediaModuleLoaded).toHaveBeenCalledOnce();
  });
});
