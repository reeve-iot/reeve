#!/usr/bin/env bash
set -euo pipefail

IMAGE_TAG="${1:?usage: build-candidate.sh <image-tag> <candidate-stamp> <roll-from>}"
STAMP="${2:?missing candidate stamp}"
ROLL_FROM="${3:?missing roll-from}"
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
  --build-arg "REEVE_ROLL_FROM=${ROLL_FROM}" -t "${IMAGE_TAG}")

echo "==> building ${IMAGE_TAG} (version ${STAMP}, roll-from ${ROLL_FROM})"
docker buildx build "${ARGS[@]}" "${SCRATCH}"
