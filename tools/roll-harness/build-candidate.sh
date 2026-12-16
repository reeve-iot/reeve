#!/usr/bin/env bash
set -euo pipefail

IMAGE_TAG="${1:?usage: build-candidate.sh <image-tag> <candidate-stamp> <roll-from> <pool-image-tag> <fixtures-dir>}"
STAMP="${2:?missing candidate stamp}"
ROLL_FROM="${3:?missing roll-from}"
POOL_TAG="${4:?missing pool image tag}"
FIXTURES="${5:?missing fixtures directory}"
COMMIT="${ROLL_CANDIDATE_COMMIT:-HEAD}"

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${HERE}/../.." && pwd)"
SCRATCH="$(mktemp -d)"
trap 'rm -rf "${SCRATCH}"' EXIT

echo "==> exporting ${COMMIT}"
git -C "${REPO_ROOT}" archive "${COMMIT}" | tar -x -C "${SCRATCH}"

CORE="${STAMP%%[-+]*}"
PIPELINE="${STAMP##*roll.}"
if [[ "${STAMP}" == *"+roll."* && "${PIPELINE}" =~ ^[0-9]+$ ]]; then FILE_VERSION="${CORE}.${PIPELINE}"; else FILE_VERSION="${CORE}.0"; fi

ARGS=(--builder default --load -f "${SCRATCH}/backend/Dockerfile"
  --build-arg "VERSION=${STAMP}" --build-arg "FILE_VERSION=${FILE_VERSION}"
  --build-arg "REEVE_ROLL_FROM=${ROLL_FROM}")

echo "==> building ${IMAGE_TAG} (version ${STAMP}, roll-from ${ROLL_FROM})"
docker buildx build "${ARGS[@]}" -t "${IMAGE_TAG}" "${SCRATCH}"

echo "==> building ${POOL_TAG}, the plugin pool of the same build"
docker buildx build "${ARGS[@]}" --target plugin-pool -t "${POOL_TAG}" "${SCRATCH}"

SDK_IMAGE="$(sed -n 's/^ARG DOTNET_SDK_IMAGE=//p' "${SCRATCH}/backend/Dockerfile")"
[[ -n "${SDK_IMAGE}" ]] || { echo "backend/Dockerfile names no DOTNET_SDK_IMAGE" >&2; exit 1; }
echo "==> building the fixture plugins into ${FIXTURES}"
docker buildx build --builder default --build-arg "DOTNET_SDK_IMAGE=${SDK_IMAGE}" \
  -f "${SCRATCH}/tools/roll-harness/plugins/Dockerfile" --output "type=local,dest=${FIXTURES}" "${SCRATCH}"
