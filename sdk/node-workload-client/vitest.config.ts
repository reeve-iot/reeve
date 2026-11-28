import { defineConfig } from 'vitest/config';

const includeDotnet = process.env.RUN_DOTNET_CONFORMANCE === '1';

export default defineConfig({
  test: {
    include: ['tests/**/*.test.ts'],
    exclude: [
      '**/node_modules/**',
      '**/dist/**',
      ...(includeDotnet ? [] : ['**/*.dotnet.test.ts']),
    ],
    environment: 'node',
    globals: false,
    ...(includeDotnet ? { globalSetup: ['./tests/helpers/globalDotnetBuild.ts'] } : {}),
  },
});
