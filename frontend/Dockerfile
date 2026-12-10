# syntax=docker/dockerfile:1.29@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183
# Build with --build-context repo=<repository root>: the licence and the OS notices tooling live outside this context.
ARG TARGETPLATFORM
ARG BUILDPLATFORM

FROM node:26.15.0-alpine@sha256:86e5f875d14818ce8131f24a3e8936c20694140045b8f03b645e60534852424e AS build
WORKDIR /app

ARG VITE_API_BASE_URL=""
ENV VITE_API_BASE_URL=${VITE_API_BASE_URL}

RUN apk add --no-cache git

COPY package.json package-lock.json ./
RUN --mount=type=cache,target=/root/.npm \
    npm ci --ignore-scripts --no-audit --no-fund

COPY . .
RUN npm run build

RUN node_modules/.bin/sentry sourcemaps inject dist \
    && cp -r dist sourcemaps \
    && find dist -name '*.map' -delete

FROM scratch AS sourcemaps
COPY --from=build /app/sourcemaps /

FROM nginx:1.31.11-alpine-slim@sha256:4914b6d4001f5e5b0543ff428395c5ed68f636cd0316559d5f510bc2ec07f8ca AS serve
LABEL org.opencontainers.image.licenses="MIT"
COPY --from=repo LICENSE /usr/share/licenses/reeve/LICENSE
RUN --mount=type=bind,from=repo,source=tools/third-party-notices,target=/tmp/notices \
    OS_PACKAGES_ALPINE_LICENSES=/tmp/notices/alpine-licenses OS_PACKAGES_ALPINE_PACKAGES=/tmp/notices/alpine-packages \
    sh /tmp/notices/os-packages.sh /usr/share/doc/reeve/OS-PACKAGES.md
COPY --from=build /app/dist /usr/share/nginx/html
RUN printf '\n\nOperating system packages\n\n%s %s %s\n' \
      'The operating system packages of this image, with their licences' \
      'and the written offer for their source code, are listed in' \
      '/usr/share/doc/reeve/OS-PACKAGES.md.' >> /usr/share/nginx/html/third-party-notices.txt \
    && install -d -m 0755 /etc/nginx/templates
COPY --chmod=0644 nginx.conf /etc/nginx/templates/default.conf.template
ENV NGINX_ENTRYPOINT_LOCAL_RESOLVERS=1 \
    NGINX_ENVSUBST_OUTPUT_DIR=/var/cache/nginx \
    NGINX_ENVSUBST_FILTER="^(NGINX_LOCAL_RESOLVERS|REEVE_BACKEND_UPSTREAM)$" \
    REEVE_BACKEND_UPSTREAM=backend:8080
RUN printf 'include /var/cache/nginx/default.conf;\n' > /etc/nginx/conf.d/default.conf \
    && sed -i -e '/^user /d' -e 's|^pid .*|pid /tmp/nginx.pid;|' /etc/nginx/nginx.conf \
    && grep -qx 'pid /tmp/nginx.pid;' /etc/nginx/nginx.conf \
    && ! grep -q '^user ' /etc/nginx/nginx.conf \
    && chown -R 101:0 /var/cache/nginx \
    && chmod -R g+w /var/cache/nginx

USER 101
EXPOSE 8080

HEALTHCHECK --interval=10s --timeout=3s --start-period=5s --retries=3 \
    CMD wget -qO- http://127.0.0.1:8080/healthz >/dev/null 2>&1 || exit 1

CMD ["nginx", "-g", "daemon off;"]
