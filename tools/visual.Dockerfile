FROM node:26-bookworm@sha256:9f86aa4ebc43c4d83c6c53ed61ec5b969a5204c6c59af9ff36a1d566b9b6218f
ARG PLAYWRIGHT_VERSION
RUN npx --yes playwright@${PLAYWRIGHT_VERSION} install-deps chromium \
 && rm -rf /var/lib/apt/lists/* /root/.npm
USER node
