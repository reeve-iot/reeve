FROM node:26-bookworm
ARG PLAYWRIGHT_VERSION
RUN npx --yes playwright@${PLAYWRIGHT_VERSION} install-deps chromium \
 && rm -rf /var/lib/apt/lists/* /root/.npm
