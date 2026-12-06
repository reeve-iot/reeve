# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183
# Build from the repository root: docker build -f services/matter-bridge/Dockerfile .

FROM node:26-bookworm-slim@sha256:c54438ba7af5c051f986abcbd084d07111a0c442343f3c27941806a4dddcb57c AS toolchain
WORKDIR /src
ENV REEVE_BASE_DIR=/opt/reeve-base
RUN apt-get update -qq && apt-get install -y -qq --no-install-recommends \
      cmake g++ make git ca-certificates libssl-dev pkg-config python3 \
 && rm -rf /var/lib/apt/lists/*

FROM toolchain AS workload-client
WORKDIR /src/sdk/node-workload-client
COPY sdk/node-workload-client/package.json sdk/node-workload-client/package-lock.json ./
RUN npm ci --ignore-scripts --no-audit --no-fund
COPY sdk/node-workload-client/tsconfig.json sdk/node-workload-client/tsconfig.build.json ./
COPY sdk/node-workload-client/src ./src
RUN npm run build

FROM toolchain AS build
ENV REEVE_APP_DIR=/src/services/matter-bridge
COPY --from=workload-client /src/sdk/node-workload-client/package.json /src/sdk/node-workload-client/package.json
COPY --from=workload-client /src/sdk/node-workload-client/dist /src/sdk/node-workload-client/dist
WORKDIR /src/services/matter-bridge

COPY services/matter-bridge/package.json services/matter-bridge/package-lock.json ./
RUN npm ci --ignore-scripts --no-audit --no-fund

COPY services/matter-bridge/scripts ./scripts
RUN --mount=type=secret,id=github_token,env=GITHUB_TOKEN sh scripts/build-native.sh

COPY services/matter-bridge/tsconfig.json ./
COPY services/matter-bridge/src ./src
RUN npm run build

RUN npm prune --omit=dev \
 && node scripts/generate-third-party-notices.mjs \
 && rm node_modules/@reeve-iot/workload-client \
 && mkdir -p node_modules/@reeve-iot/workload-client \
 && cp -r /src/sdk/node-workload-client/package.json /src/sdk/node-workload-client/dist node_modules/@reeve-iot/workload-client/

RUN rm -rf node_modules/@node-datachannel \
           node_modules/node-datachannel/npm-artifacts \
           node_modules/node-addon-api \
           node_modules/node-datachannel/build/_deps \
           node_modules/node-datachannel/build/CMakeFiles \
           node_modules/node-datachannel/build/Makefile \
           node_modules/node-datachannel/build/CMakeCache.txt

FROM node:26-bookworm-slim@sha256:c54438ba7af5c051f986abcbd084d07111a0c442343f3c27941806a4dddcb57c AS runtime
ARG VERSION=0.0.0-dev
LABEL org.opencontainers.image.licenses="MIT"
ENV NODE_ENV=production \
    REEVE_APP_VERSION=$VERSION
WORKDIR /app

COPY LICENSE /usr/share/licenses/reeve/LICENSE
RUN --mount=type=bind,source=tools/third-party-notices/os-packages.sh,target=/tmp/os-packages.sh \
    sh /tmp/os-packages.sh /usr/share/doc/reeve/OS-PACKAGES.md

COPY --from=build --chown=node:node /src/services/matter-bridge/node_modules ./node_modules

RUN set -eu; \
    BIN=/app/node_modules/node-datachannel/build/Release/node_datachannel.node; \
    test -f "$BIN" || { echo "FATAL: node-datachannel was not built from source"; exit 1; }; \
    test ! -d /app/node_modules/@node-datachannel || { echo "FATAL: a prebuilt platform package is in the image"; exit 1; }; \
    ! grep -rlq "OpenSSL 1\." /app/node_modules 2>/dev/null || { \
      echo "FATAL: an OpenSSL 1.x is present in the shipped node_modules:"; \
      grep -rl "OpenSSL 1\." /app/node_modules 2>/dev/null | head -5; exit 1; }; \
    OSSL="$(grep -aoE 'OpenSSL 3\.[0-9.]+' "$BIN" | sort -u | head -1)"; \
    test -n "$OSSL" || { echo "FATAL: the binary declares no OpenSSL 3.x — is it linked at all?"; exit 1; }; \
    echo "media stack: $OSSL, built from source"
COPY --from=build --chown=node:node /src/services/matter-bridge/dist ./dist
COPY --chown=node:node services/matter-bridge/package.json ./
COPY --from=build --chown=node:node /src/services/matter-bridge/THIRD-PARTY-NOTICES.md ./
RUN printf '\n## Operating system packages\n\nThe operating system packages of this image, with their licences and the written offer for their source code, are listed in `/usr/share/doc/reeve/OS-PACKAGES.md`.\n' >> /app/THIRD-PARTY-NOTICES.md

EXPOSE 5540/udp
EXPOSE 5353/udp

RUN mkdir -p /data/matter-bridge && chown node:node /data/matter-bridge

USER node
ENV MATTER_LOG_LEVEL=notice \
    MATTER_LOG_FORMAT=plain \
    NODE_OPTIONS="--max-old-space-size-percentage=35"
CMD ["node", "dist/main.js"]
