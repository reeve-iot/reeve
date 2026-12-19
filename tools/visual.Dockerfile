FROM node:26-bookworm@sha256:7c3962174e5880a36b74e44dccae51732f84818f4223577994084ffbcb2dc9da
ARG PLAYWRIGHT_VERSION
RUN npx --yes "playwright@${PLAYWRIGHT_VERSION}" install-deps chromium \
 && rm -rf /var/lib/apt/lists/* /root/.npm
USER node
