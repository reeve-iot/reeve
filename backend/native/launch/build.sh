#!/bin/sh
set -eu
exec "${CC:-cc}" -std=gnu17 -O2 -static -Wall -Wextra -Wconversion -Werror -o "$1" "$(dirname "$0")/launch.c"
