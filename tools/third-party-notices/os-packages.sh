#!/bin/sh
set -eu

out="${1:?usage: os-packages.sh <output-file>}"
root="${OS_PACKAGES_ROOT:-/}"
root="${root%/}"
here="$(cd "$(dirname "$0")" && pwd)"
alpine_licences="${OS_PACKAGES_ALPINE_LICENSES:-$here/alpine-licenses}"
alpine_packages="${OS_PACKAGES_ALPINE_PACKAGES:-$here/alpine-packages}"
sources_reference="${OS_PACKAGES_SOURCES_REFERENCE:-}"
tab="$(printf '\t')"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

fail() {
    echo "os-packages: $*" >&2
    exit 1
}

fence_for() {
    awk 'BEGIN { longest = 2 }
    { rest = $0
      while (match(rest, /~+/)) {
          if (RLENGTH > longest) longest = RLENGTH
          rest = substr(rest, RSTART + RLENGTH)
      } }
    END { fence = ""; for (i = 0; i <= longest; i++) fence = fence "~"; print fence }' "$1"
}

print_text() {
    fence="$(fence_for "$1")"
    printf '%stext\n' "$fence"
    cat "$1"
    if [ -n "$(tail -c 1 "$1")" ]; then
        printf '\n'
    fi
    printf '%s\n' "$fence"
}

if [ -f "$root/lib/apk/db/installed" ]; then
    manager=apk
elif command -v dpkg-query > /dev/null 2>&1; then
    manager=dpkg
else
    fail "neither dpkg nor apk is available, so the installed packages cannot be listed"
fi

if [ "$manager" = dpkg ]; then
    dpkg-query -W -f='${Package}\t${Version}\t${source:Package}\t${source:Version}\n' \
        | awk -F'\t' 'BEGIN { OFS = "\t" } { print $1, $2, $3, $4, "/usr/share/doc/" $1 "/copyright" }' \
        | LC_ALL=C sort -u > "$work/packages"
else
    awk 'function flush() {
             if (p != "") {
                 if (o == "") o = p
                 print p "\t" v "\t" o "\t" v "\t" l
             }
             p = ""; v = ""; o = ""; l = ""
         }
         /^$/ { flush(); next }
         /^P:/ { p = substr($0, 3) }
         /^V:/ { v = substr($0, 3) }
         /^o:/ { o = substr($0, 3) }
         /^L:/ { l = substr($0, 3) }
         END { flush() }' "$root/lib/apk/db/installed" | LC_ALL=C sort -u > "$work/packages"
fi

if [ ! -s "$work/packages" ]; then
    fail "no installed package was listed, so there is nothing to document"
fi

cut -f1 "$work/packages" > "$work/names"
cut -f3,4 "$work/packages" | LC_ALL=C sort -u > "$work/sources"

if [ "$manager" = dpkg ]; then
    : > "$work/missing"
    while read -r package; do
        if [ ! -f "$root/usr/share/doc/$package/copyright" ]; then
            echo "$package" >> "$work/missing"
        fi
    done < "$work/names"
    if [ -s "$work/missing" ]; then
        fail "these packages have no /usr/share/doc/<package>/copyright file to reproduce: $(paste -sd' ' "$work/missing")"
    fi
    if ! ls "$root"/usr/share/common-licenses/* > /dev/null 2>&1; then
        fail "$root/usr/share/common-licenses is missing or empty"
    fi
    [ -f "$root/etc/os-release" ] || fail "$root/etc/os-release is missing, so the distribution of the sources is unknown"
    distro_id="$(. "$root/etc/os-release" && echo "${ID:-}")"
    case "$distro_id" in
        ubuntu) source_link='https://launchpad.net/ubuntu/+source/%s/%s' ;;
        debian) source_link='https://snapshot.debian.org/package/%s/%s/' ;;
        *) fail "the distribution '$distro_id' in $root/etc/os-release is neither ubuntu nor debian, so the source links are unknown" ;;
    esac
    distribution="$(. "$root/etc/os-release" && echo "${PRETTY_NAME:-$distro_id}")"
else
    cut -f5 "$work/packages" | sed 's/Public Domain/Public-Domain/g' | tr '()' '  ' | tr -s ' ' '\n' \
        | awk '$0 != "" && $0 != "custom" && tolower($0) != "and" && tolower($0) != "or" && tolower($0) != "with"' \
        | LC_ALL=C sort -u > "$work/licence-ids"
    : > "$work/custom"
    awk -F'\t' '$5 ~ /(^|[ ()])custom([ ()]|$)/ { print $1 }' "$work/packages" | while read -r package; do
        if [ ! -d "$alpine_packages/$package" ]; then
            echo "$package" >> "$work/custom"
        fi
    done
    if [ -s "$work/custom" ]; then
        fail "these packages declare a custom licence and $alpine_packages holds no notice for them: $(paste -sd' ' "$work/custom")"
    fi
    : > "$work/missing"
    while read -r id; do
        if [ ! -f "$alpine_licences/$id.txt" ]; then
            echo "$id" >> "$work/missing"
        fi
    done < "$work/licence-ids"
    if [ -s "$work/missing" ]; then
        fail "no licence text in $alpine_licences for: $(paste -sd' ' "$work/missing")"
    fi
    : > "$work/stale"
    if [ -d "$alpine_packages" ]; then
        for directory in "$alpine_packages"/*/; do
            [ -d "$directory" ] || continue
            name="$(basename "$directory")"
            if ! grep -qxF "$name" "$work/names"; then
                echo "$name" >> "$work/stale"
            fi
        done
    fi
    if [ -s "$work/stale" ]; then
        fail "$alpine_packages holds notices for packages that are not installed: $(paste -sd' ' "$work/stale")"
    fi
    if [ ! -f "$root/etc/alpine-release" ]; then
        fail "$root/etc/alpine-release is missing, so the release branch of the sources is unknown"
    fi
    release="$(cut -d. -f1,2 "$root/etc/alpine-release")"
    distribution="Alpine Linux $(cat "$root/etc/alpine-release")"
fi

{
    printf '## Operating system packages\n\n'
    printf 'The image contains the whole userland of %s: every package below is installed in it, the base image'"'"'s\n' "$distribution"
    printf 'packages included. Each is a separate program or library that runs alongside the application; none is linked\n'
    printf 'into Reeve'"'"'s code. The tables give the binary and source package of each with its exact versions and the licence\n'
    printf 'it declares; the licence texts follow them.\n\n'
    printf '| Package | Version | Source package | Source version | Licence |\n| --- | --- | --- | --- | --- |\n'
    awk -F'\t' '{ print "| " $1 " | " $2 " | " $3 " | " $4 " | " $5 " |" }' "$work/packages"

    printf '\n### Written offer for the source code\n\n'
    printf 'Written offer for source code. Some of the packages listed above are licensed under the GNU GPL or LGPL. For at least three years after the last distribution of this image version, the Reeve project will provide the complete corresponding source code of those packages, at the exact source versions listed above, to anyone who asks, for no more than the cost of physically performing the distribution. Ask by opening an issue at https://github.com/reeve-iot/reeve/issues. For convenience the sources are also published by the distribution:'
    if [ "$manager" = dpkg ]; then
        printf '\n\n'
        while IFS="$tab" read -r source version; do
            link="$(printf "$source_link" "$source" "$version")"
            printf -- '- `%s` %s: %s\n' "$source" "$version" "$link"
        done < "$work/sources"
    else
        printf ' `https://gitlab.alpinelinux.org/alpine/aports/-/tree/%s-stable/main/<origin>` (the origin is the source package named above) and the source tarballs at https://distfiles.alpinelinux.org/distfiles/v%s/.\n' "$release" "$release"
    fi
    if [ -n "$sources_reference" ]; then
        printf '\nThe same sources are stored next to this image version in the registry as %s.\n' "$sources_reference"
    fi

    if [ "$manager" = dpkg ]; then
        printf '\n### Copyright files\n'
        while read -r package; do
            printf '%s %s\n' "$(sha256sum "$root/usr/share/doc/$package/copyright" | cut -d' ' -f1)" "$package"
        done < "$work/names" > "$work/hashes"
        cut -d' ' -f1 "$work/hashes" | awk '!seen[$0]++' | while read -r hash; do
            packages="$(awk -v h="$hash" '$1 == h { print $2 }' "$work/hashes")"
            first="$(echo "$packages" | head -n 1)"
            printf '\n#### %s\n\nApplies to: %s\n\n' "$first" "$(echo "$packages" | paste -sd, - | sed 's/,/, /g')"
            print_text "$root/usr/share/doc/$first/copyright"
        done

        printf '\n### Common licence texts\n'
        for licence in "$root"/usr/share/common-licenses/*; do
            printf '%s %s\n' "$(readlink -f "$licence")" "$(basename "$licence")"
        done | LC_ALL=C sort > "$work/common"
        cut -d' ' -f1 "$work/common" | awk '!seen[$0]++' | while read -r licence; do
            names="$(awk -v l="$licence" '$1 == l { print $2 }' "$work/common" | paste -sd, - | sed 's/,/, /g')"
            printf '\n#### %s\n\n' "$names"
            print_text "$licence"
        done
    else
        printf '\n### Licence texts\n'
        while read -r id; do
            printf '\n#### %s\n\n' "$id"
            print_text "$alpine_licences/$id.txt"
        done < "$work/licence-ids"

        if [ -d "$alpine_packages" ]; then
            first=1
            for directory in "$alpine_packages"/*/; do
                [ -d "$directory" ] || continue
                if [ "$first" = 1 ]; then
                    printf '\n### Package notices\n'
                    first=0
                fi
                printf '\n#### %s\n' "$(basename "$directory")"
                find "$directory" -type f | LC_ALL=C sort | while read -r file; do
                    printf '\n`%s`\n\n' "${file#"$directory"}"
                    print_text "$file"
                done
            done
        fi
    fi
} > "$work/out.md"

mkdir -p "$(dirname "$out")"
cp "$work/out.md" "$out"
