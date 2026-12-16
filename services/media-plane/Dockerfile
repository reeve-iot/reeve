# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183
# Build from the repository root: docker build -f services/media-plane/Dockerfile .

FROM bluenviron/mediamtx:1.22.1@sha256:6f34ff2cb70de9822abf090b51e9a99cebf90f763b764e2364931df9cc27219a AS mediamtx

FROM alexxit/go2rtc:1.10.0@sha256:1908d097d1747e52abc5d17b337869d8bc7c3929938b7d26606550b23287752f AS runtime
ARG VERSION=0.0.0-dev
LABEL org.opencontainers.image.licenses="MIT"
ENV REEVE_APP_VERSION=$VERSION

COPY LICENSE /usr/share/licenses/reeve/LICENSE
RUN --mount=type=bind,source=tools/third-party-notices/os-packages.sh,target=/tmp/os-packages.sh \
    --mount=type=bind,source=services/media-plane/notices,target=/tmp/notices \
    OS_PACKAGES_ALPINE_LICENSES=/tmp/notices/licenses OS_PACKAGES_ALPINE_PACKAGES=/tmp/notices/packages \
    sh /tmp/os-packages.sh /usr/share/doc/reeve/OS-PACKAGES.md

COPY --from=mediamtx /mediamtx /usr/local/bin/mediamtx
COPY --from=mediamtx /LICENSE /usr/share/licenses/mediamtx/LICENSE
COPY services/media-plane/THIRD-PARTY-NOTICES.md /usr/share/doc/reeve/THIRD-PARTY-NOTICES.md
COPY services/media-plane/mediamtx.yml /etc/media-plane/mediamtx.yml
COPY --chmod=0755 services/media-plane/entrypoint.sh /usr/local/bin/media-plane

RUN chmod 0444 /etc/media-plane/mediamtx.yml

EXPOSE 8189/udp 8189/tcp 8889/tcp 9997/tcp 1984/tcp

USER 1000:1000
WORKDIR /config
ENTRYPOINT ["/sbin/tini", "--", "/usr/local/bin/media-plane"]
CMD []
