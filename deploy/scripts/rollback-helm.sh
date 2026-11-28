#!/usr/bin/env bash

set -euo pipefail

DEFAULT_RELEASE="reeve"
DEFAULT_NAMESPACE="default"

usage() {
  cat <<'EOF'
Usage:
  rollback-helm.sh --revision N [--release NAME] [--namespace NS] [--dry-run | --no-dry-run]

Rolls the release back to revision N with helm rollback. Helm restores the chart
and values stored with that revision; nothing is rendered from this checkout.

Options:
  --revision N      Revision to roll back to (required)
                    List the revisions with: helm history <release> --namespace <ns>
  --release NAME    Helm release name (default: reeve)
  --namespace NS    Namespace of the release (default: default)
  --dry-run         Ask helm for a dry-run rollback and change nothing (default)
  --no-dry-run      Roll back for real
  -h, --help        Show this help and exit 0

Both modes need a reachable cluster (KUBECONFIG or a current kubectl context).

Exit codes:
  0   success
  64  usage error (missing required argument or unknown flag)
  65  pre-flight failure (helm or kubectl not found, no cluster)
  67  helm rollback returned non-zero

Examples:
  # Dry run of a rollback to revision 2 of the release "reeve" in namespace "reeve":
  ./deploy/scripts/rollback-helm.sh --revision 2 --namespace reeve

  # The rollback itself:
  ./deploy/scripts/rollback-helm.sh --revision 2 --namespace reeve --no-dry-run
EOF
}

require_command() {
  local cmd="$1"
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "Error: required command not found: ${cmd}" >&2
    exit 65
  fi
}

RELEASE="$DEFAULT_RELEASE"
REVISION=""
NAMESPACE="$DEFAULT_NAMESPACE"
DRY_RUN=true

while [[ $# -gt 0 ]]; do
  case "$1" in
    --release)
      [[ $# -ge 2 ]] || { echo "Error: --release needs a value." >&2; usage >&2; exit 64; }
      RELEASE="$2"
      shift 2
      ;;
    --revision)
      [[ $# -ge 2 ]] || { echo "Error: --revision needs a value." >&2; usage >&2; exit 64; }
      REVISION="$2"
      shift 2
      ;;
    --namespace)
      [[ $# -ge 2 ]] || { echo "Error: --namespace needs a value." >&2; usage >&2; exit 64; }
      NAMESPACE="$2"
      shift 2
      ;;
    --dry-run)
      DRY_RUN=true
      shift
      ;;
    --no-dry-run)
      DRY_RUN=false
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Error: unknown argument: $1" >&2
      usage >&2
      exit 64
      ;;
  esac
done

if [[ -z "$REVISION" ]]; then
  echo "Error: --revision is required." >&2
  echo "  List the revisions with:  helm history ${RELEASE} --namespace ${NAMESPACE}" >&2
  usage >&2
  exit 64
fi

if ! [[ "$REVISION" =~ ^[1-9][0-9]*$ ]]; then
  echo "Error: --revision must be a positive integer, got: ${REVISION}" >&2
  exit 64
fi

require_command helm
require_command kubectl

if [[ -z "${KUBECONFIG:-}" ]] && ! kubectl config current-context >/dev/null 2>&1; then
  echo "Error: no reachable cluster." >&2
  echo "  Set KUBECONFIG or make  kubectl config current-context  return a context." >&2
  exit 65
fi

echo "--- Revision history ---"
if ! helm history "$RELEASE" --namespace "$NAMESPACE" --max 10; then
  echo "Error: cannot read the history of release ${RELEASE} in namespace ${NAMESPACE}." >&2
  exit 65
fi
echo "------------------------"

echo ""
if [[ "$DRY_RUN" == true ]]; then
  echo "[DRY-RUN] helm rollback ${RELEASE} ${REVISION} --namespace ${NAMESPACE} --dry-run"
  echo ""
  rollback_args=(--dry-run)
else
  echo "[LIVE] helm rollback ${RELEASE} ${REVISION} --namespace ${NAMESPACE}"
  echo ""
  rollback_args=()
fi

if ! helm rollback "$RELEASE" "$REVISION" --namespace "$NAMESPACE" ${rollback_args[@]+"${rollback_args[@]}"}; then
  echo "" >&2
  echo "Error: helm rollback returned non-zero exit code. Inspect the error above." >&2
  exit 67
fi

echo ""
echo "Check the result with:  helm history ${RELEASE} --namespace ${NAMESPACE} --max 5"

exit 0
