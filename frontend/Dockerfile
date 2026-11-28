# syntax=docker/dockerfile:1.29
# Build with --build-context repo=<repository root>: the licence and the OS notices tooling live outside this context.
ARG TARGETPLATFORM
ARG BUILDPLATFORM

FROM node:26.13.1-alpine AS build
WORKDIR /app

ARG VITE_API_BASE_URL=""
ENV VITE_API_BASE_URL=${VITE_API_BASE_URL}

RUN apk add --no-cache git

COPY package.json package-lock.json ./
RUN --mount=type=cache,target=/root/.npm \
    npm ci --no-audit --no-fund

COPY . .
RUN npm run build

RUN npx sentry-cli sourcemaps inject dist \
    && cp -r dist sourcemaps \
    && find dist -name '*.map' -delete

FROM scratch AS sourcemaps
COPY --from=build /app/sourcemaps /

FROM nginx:1.31.10-alpine-slim AS serve
LABEL org.opencontainers.image.licenses="MIT"
COPY --from=repo LICENSE /usr/share/licenses/reeve/LICENSE
RUN --mount=type=bind,from=repo,source=tools/third-party-notices,target=/tmp/notices \
    OS_PACKAGES_ALPINE_LICENSES=/tmp/notices/alpine-licenses OS_PACKAGES_ALPINE_PACKAGES=/tmp/notices/alpine-packages \
    sh /tmp/notices/os-packages.sh /usr/share/doc/reeve/OS-PACKAGES.md
COPY --from=build /app/dist /usr/share/nginx/html
RUN printf '\n\nOperating system packages\n\nThe operating system packages of this image, with their licences and the written offer for their source code, are listed in /usr/share/doc/reeve/OS-PACKAGES.md.\n' >> /usr/share/nginx/html/third-party-notices.txt
COPY nginx.conf /etc/nginx/templates/default.conf.template
ENV NGINX_ENTRYPOINT_LOCAL_RESOLVERS=1 \
    NGINX_ENVSUBST_OUTPUT_DIR=/var/cache/nginx \
    NGINX_ENVSUBST_FILTER="^(NGINX_LOCAL_RESOLVERS|REEVE_BACKEND_UPSTREAM)$" \
    REEVE_BACKEND_UPSTREAM=backend:8080
RUN printf 'include /var/cache/nginx/default.conf;\n' > /etc/nginx/conf.d/default.conf

EXPOSE 80

HEALTHCHECK --interval=10s --timeout=3s --start-period=5s --retries=3 \
    CMD wget -qO- http://127.0.0.1/healthz >/dev/null 2>&1 || exit 1

CMD ["nginx", "-g", "daemon off;"]
