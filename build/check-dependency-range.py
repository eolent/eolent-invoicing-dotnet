#!/usr/bin/env python3
"""The dependency of this module on Parties is written in two places: the versionRange of "parties" in module.json (what the kernel checks when the
application starts) and EolentPartiesVersion in Directory.Packages.props (the package version Invoicing is built and tested against). They must agree:
the built version must satisfy the range, or an application would install a pair that the kernel refuses at start (hub plan, add-on modules: the
two places and the check). Ranges are the subset the manifests use: space-separated comparators (>=, >, <=, <, =) of SemVer versions.
Usage: build/check-dependency-range.py            (exit 0 when they agree)
       build/check-dependency-range.py --self-test"""
import json
import re
import sys

SEMVER = re.compile(r"^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?$")


def key(version):
    match = SEMVER.match(version)
    if not match:
        raise ValueError(f"not a SemVer version: {version!r}")
    major, minor, patch, pre = match.groups()
    # SemVer precedence: a version without a prerelease ranks above all of its prereleases; identifiers compare numerically when numeric, numbers before text.
    pre_key = (1,) if pre is None else (0, *[(0, int(p), "") if p.isdigit() else (1, 0, p) for p in pre.split(".")])
    return (int(major), int(minor), int(patch), pre_key)


def satisfies(version, version_range):
    for comparator in version_range.split():
        match = re.match(r"^(>=|<=|>|<|=)?(.+)$", comparator)
        op, bound = match.group(1) or "=", match.group(2)
        a, b = key(version), key(bound)
        ok = {">=": a >= b, ">": a > b, "<=": a <= b, "<": a < b, "=": a == b}[op]
        if not ok:
            return False
    return True


def self_test():
    cases = [
        ("0.2.0-alpha.1", ">=0.2.0-alpha.1 <0.3.0", True),
        ("0.2.0-alpha.2", ">=0.2.0-alpha.1 <0.3.0", True),
        ("0.2.0", ">=0.2.0-alpha.1 <0.3.0", True),
        ("0.2.5-beta.1", ">=0.2.0-alpha.1 <0.3.0", True),
        ("0.1.0-alpha.1", ">=0.2.0-alpha.1 <0.3.0", False),
        ("0.3.0-alpha.1", ">=0.2.0-alpha.1 <0.3.0", True),  # a prerelease of 0.3.0 ranks below 0.3.0 (plain SemVer order)
        ("0.3.0", ">=0.2.0-alpha.1 <0.3.0", False),
        ("0.2.0-alpha.10", ">0.2.0-alpha.9", True),
        ("0.2.0-alpha.1", "=0.2.0-alpha.1", True),
    ]
    failed = [c for c in cases if satisfies(c[0], c[1]) != c[2]]
    for c in failed:
        print(f"FAIL: {c[0]} in {c[1]!r} expected {c[2]}", file=sys.stderr)
    if not failed:
        print("The range check behaves as written.")
    return 1 if failed else 0


def main():
    if sys.argv[1:] == ["--self-test"]:
        return self_test()
    manifest = json.load(open("src/Eolent.Invoicing/Eolent.Invoicing.Api/module.json", encoding="utf-8"))
    ranges = [d.get("versionRange") for d in manifest.get("dependencies", []) if d.get("name") == "parties"]
    props = open("Directory.Packages.props", encoding="utf-8").read()
    built = re.search(r"<EolentPartiesVersion[^>]*>([^<]+)</EolentPartiesVersion>", props)
    if len(ranges) != 1 or not ranges[0]:
        print("module.json must declare the dependency on parties once, with a versionRange.", file=sys.stderr)
        return 1
    if not built:
        print("Directory.Packages.props has no EolentPartiesVersion.", file=sys.stderr)
        return 1
    if not satisfies(built.group(1), ranges[0]):
        print(f"EolentPartiesVersion {built.group(1)} is outside the versionRange {ranges[0]!r} of parties in module.json: change them together.", file=sys.stderr)
        return 1
    print(f"Parties {built.group(1)} satisfies {ranges[0]!r}.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
