# Matter-bridge protocol — shared golden fixture

`matter-bridge-protocol.golden.json` is the **single shared source of truth** for the OUTBOUND
Matter-bridge wire contract. It is round-tripped by **both**:

- **C# parity test** — `Reeve.MatterBridge.Protocol.Tests` (`ProtocolParityTests`), in this repo. The
  test deserialises each fixture entry into the matching `Reeve.MatterBridge.Protocol` record using the
  base adapter's shared `MqttExtensions` `JsonSerializerOptions` (camelCase + `WhenWritingNull`,
  no extra enum converter), re-serialises, and asserts structural equality with the golden JSON.
- **TS sidecar parity test** — the Matter bridge's TypeScript protocol types, which must read **this exact
  file** at the stable path below and assert its interfaces round-trip 1:1.

## Stable path (do not move)

```
services/adapter-protocol/Reeve.MatterBridge.Protocol/fixtures/matter-bridge-protocol.golden.json
```

The TS sidecar consumes it from this repo path (e.g. a relative import or a copy step in the sidecar
build). If the file ever moves, update both parity tests in lockstep.

## Format / conventions

- Each top-level key is a **record-type name**; its value is **one representative wire instance**.
  Keys prefixed with `_` (e.g. `_README`, `_comment_*`) are documentation, not records, and are
  skipped by the tests.
- Several records appear in **two variants** — a full one (all optional fields populated) and a
  `…Minimal` / `…Closed` / `…Failure` / `…Unlabelled` one (optionals omitted) — so the
  `WhenWritingNull` omit-discipline is exercised in both directions.
- **Enum wire form:** `DeviceType`, `CapabilityKind`, and `UnmappedPropertyValueType` serialise as
  their **member-name string** (`"Light"`, `"Number"`, …). `ColorModel` serialises as its **numeric
  ordinal** (`0` = `Rgb`) because it deliberately carries no string converter — the TS twin must mirror
  this asymmetry.
- A `null` **value** inside a `canonicalState` map means "key present per descriptor, currently no
  value" — it is meaningful and must survive the round-trip as an explicit JSON `null`.

## Adding / changing a record

1. Edit the record (C#) and its TS twin.
2. Add or update its fixture entry here.
3. Run both parity tests; they follow the fixture.

---

# Matter-bridge mapping-coverage — shared conformance fixture

`canonical-catalog.conformance.json` is the **GENERATED, committed** source of truth for the
mapping-coverage gate. It is **not hand-edited** — it is emitted from
the real generated catalog (`CanonicalCapabilityCatalog.All` in `Reeve.Contracts`) by the
`tools/gen-matter-conformance` console, so it is guaranteed to be the live catalog and not a transcription.

It carries, with deterministic ordering:

- `deviceTypes` — every `DeviceType` member name (enum order).
- `capabilityKinds` — every `CapabilityKind` member name (enum order).
- `catalog` — per `DeviceType`: its ordered `[{ key, kind, allowedTokens? }]` capability list. `allowedTokens`
  is the closed-`Enum` token set (so the TS gate can feed a real token when probing coverage); `OpenEnum`
  carries none.
- `distinctKeyCount` — the **computed** number of distinct keys across the catalog (159 today). Never
  hard-coded in the consuming tests.

It is read by **both**:

- **C# drift gate** — `Reeve.MatterBridge.Protocol.Tests` (`MatterMappingCoverageTests`): asserts the
  committed fixture EXACTLY equals the live `CanonicalCapabilityCatalog.All` projection (count computed from
  the catalog). A catalog change that isn't regenerated FAILS here.
- **TS coverage gate** — `services/matter-bridge` (`test/mappingCoverage.test.ts`): for every type, asserts
  the registered mapper covers EVERY key — by executing `stateToAttributes` (Direction-A / raw carriage) and,
  for the few genuine write-only command keys, driving the real Matter command. An uncovered key FAILS,
  naming the offending `deviceType.key`.

## Regenerate (after ANY catalog change)

```
dotnet run --project tools/gen-matter-conformance
```

This rewrites the fixture at the stable path
`services/adapter-protocol/Reeve.MatterBridge.Protocol/fixtures/canonical-catalog.conformance.json`
and prints the computed device-type count and distinct-key count.
