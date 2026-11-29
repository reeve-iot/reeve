#!/usr/bin/env node

import { existsSync, readFileSync, readdirSync, statSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const ROOT = join(dirname(fileURLToPath(import.meta.url)), "..");
const OUTPUT = join(ROOT, "THIRD-PARTY-NOTICES.md");

const EMBEDDED_IN_NATIVE_BINARY = [
  { name: "libdatachannel v0.24.6", license: "MPL-2.0", source: "https://github.com/paullouisageneau/libdatachannel" },
  { name: "libjuice", license: "MPL-2.0", source: "https://github.com/paullouisageneau/libjuice" },
  { name: "usrsctp", license: "BSD-3-Clause", source: "https://github.com/sctplab/usrsctp" },
  { name: "libsrtp", license: "BSD-3-Clause", source: "https://github.com/cisco/libsrtp" },
  { name: "plog", license: "MPL-2.0", source: "https://github.com/SergiusTheBest/plog" },
  { name: "OpenSSL 3.x (the image's own)", license: "Apache-2.0", source: "https://www.openssl.org/source/" },
];

const REMOVED_AT_IMAGE_BUILD = [/^@node-datachannel\//];

function productionTree() {
  const lock = JSON.parse(readFileSync(join(ROOT, "package-lock.json"), "utf8"));
  const names = new Map();
  for (const [path, entry] of Object.entries(lock.packages ?? {})) {
    if (!path.startsWith("node_modules/") || entry.dev) continue;
    const name = path.slice(path.lastIndexOf("node_modules/") + "node_modules/".length);
    if (!names.has(name)) names.set(name, entry.version);
  }
  return names;
}

function describe(name, declaredVersion) {
  const dir = join(ROOT, "node_modules", name);
  if (!existsSync(dir) || !statSync(dir).isDirectory()) {
    return undefined;
  }
  const pkg = JSON.parse(readFileSync(join(dir, "package.json"), "utf8"));
  const license =
    typeof pkg.license === "string"
      ? pkg.license
      : (pkg.license?.type ?? pkg.licenses?.map((l) => l.type).join(" OR ") ?? "UNKNOWN");
  const repository = typeof pkg.repository === "string" ? pkg.repository : pkg.repository?.url;
  const licenseFile = readdirSync(dir).find((f) => /^(LICEN[CS]E|COPYING)/i.test(f));
  return {
    name,
    version: pkg.version ?? declaredVersion,
    license,
    source: (pkg.homepage ?? repository ?? "").replace(/^git\+/, "").replace(/\.git$/, ""),
    hasLicenseFile: licenseFile !== undefined,
  };
}

function render() {
  const shipped = [];
  const notInstalled = [];
  const removedAtBuild = [];
  for (const [name, version] of productionTree()) {
    const entry = describe(name, version);
    if (entry === undefined) {
      notInstalled.push(name);
    } else if (REMOVED_AT_IMAGE_BUILD.some((re) => re.test(name))) {
      removedAtBuild.push(name);
    } else {
      shipped.push(entry);
    }
  }
  removedAtBuild.sort();
  shipped.sort((a, b) => a.name.localeCompare(b.name));
  notInstalled.sort();

  const tally = new Map();
  for (const s of shipped) tally.set(s.license, (tally.get(s.license) ?? 0) + 1);
  const tallyLine = [...tally.entries()]
    .sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))
    .map(([l, n]) => `${n} × ${l}`)
    .join(", ");

  const lines = [
    "# Third-party notices — `reeve-matter-bridge`",
    "",
    "This file is generated when the image is built, from the production dependency tree installed in it.",
    "",
    "It covers the **sidecar image only**. It lists what is actually installed in the production",
    "dependency tree, plus the C++ libraries compiled into the prebuilt native binary — those are",
    "invisible to npm and are listed by hand in the generator script.",
    "",
    `**Shipped npm packages:** ${shipped.length} (${tallyLine}).`,
    "",
    "## npm packages",
    "",
    "| Package | Version | Licence | Source |",
    "| --- | --- | --- | --- |",
    ...shipped.map((s) => `| \`${s.name}\` | ${s.version} | ${s.license} | ${s.source || "—"} |`),
    "",
    "## Compiled into the native binary",
    "",
    "`node-datachannel` is **built from source** in the image (see the Dockerfile): its published",
    "prebuilt binaries statically link OpenSSL **1.1.1w**, which has been end-of-life since 2023-09-11,",
    "and that binary sits in the DTLS/SRTP path. Building it here links the image's own OpenSSL 3",
    "instead, and every prebuilt is deleted before the runtime stage — the image build asserts both.",
    "",
    "The single `node_datachannel.node` that results statically links the libraries below. None of them",
    "appear anywhere in the npm tree.",
    "",
    "| Library | Licence | Source |",
    "| --- | --- | --- |",
    ...EMBEDDED_IN_NATIVE_BINARY.map((e) => `| ${e.name} | ${e.license} | ${e.source} |`),
    "",
    "### Obtaining the sources of the MPL-covered components",
    "",
    "MPL-2.0 §3.2 requires that a recipient of an executable be told how to obtain the source of the",
    "covered files. Reeve distributes these components **unmodified**, so the upstream repositories",
    "linked above are the source, at the version pinned in `package-lock.json`. If Reeve ever patches",
    "`node-datachannel` or `libdatachannel` and ships the result, MPL-2.0 §3.2 requires the modified",
    "files themselves to be published under MPL-2.0 — vendoring a local fix is exactly the case that",
    "clause covers.",
    "",
    "MPL-2.0 §3.3 permits combining these components with a Larger Work under other terms, which is why",
    "the rest of Reeve is unaffected. The obligation is per-file and attaches only to files we modify.",
    "",
    "## Not distributed",
    "",
    `These appear in \`package-lock.json\` but are **not installed** on the image's platform (\`linux-${process.arch}-gnu\`), so`,
    "they are not distributed and no notice is owed for them:",
    "",
    ...notInstalled.map((n) => `- \`${n}\``),
    "",
    "These ARE installed in a development tree but are **deleted before the runtime stage**, because",
    "they are the prebuilt binaries the source build replaces:",
    "",
    ...removedAtBuild.map((n) => `- \`${n}\``),
    "- `node-datachannel/npm-artifacts/` (four further prebuilts bundled inside the main tarball)",
    "",
  ];
  return `${lines.join("\n")}\n`;
}

writeFileSync(OUTPUT, render());
console.log(`Wrote ${OUTPUT}`);
