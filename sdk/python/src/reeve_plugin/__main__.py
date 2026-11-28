"""`python -m reeve_plugin scaffold <world> [-o file]`

Generates a ready-to-edit entry ``plugin.py`` for the named Reeve plugin world.

Usage
-----
::

    # print to stdout
    python -m reeve_plugin scaffold notification-sink

    # write to a file
    python -m reeve_plugin scaffold workflow-block -o plugin.py

    # equivalently via the installed script
    reeve-plugin scaffold notification-sink
"""
from __future__ import annotations

import argparse
import sys

from . import scaffold


def main(argv=None) -> int:
    """CLI entry-point.  Pass *argv* for testing; defaults to ``sys.argv[1:]``."""
    parser = argparse.ArgumentParser(
        prog="reeve-plugin",
        description="Reeve plugin SDK tooling.",
    )
    sub = parser.add_subparsers(dest="cmd", required=True)

    sc = sub.add_parser(
        "scaffold",
        help="Generate an entry plugin.py for the given world.",
    )
    sc.add_argument(
        "world",
        choices=sorted(scaffold._WORLDS),
        metavar="world",
        help=(
            "Target plugin world. "
            f"Choices: {', '.join(sorted(scaffold._WORLDS))}"
        ),
    )
    sc.add_argument(
        "-o",
        "--out",
        default="-",
        help="Output file path. Use '-' (default) to write to stdout.",
    )

    args = parser.parse_args(argv)

    if args.cmd == "scaffold":
        src = scaffold.render(args.world)
        if args.out == "-":
            sys.stdout.write(src)
        else:
            with open(args.out, "w", encoding="utf-8") as fh:
                fh.write(src)
        return 0

    return 1  # pragma: no cover


if __name__ == "__main__":
    raise SystemExit(main())
