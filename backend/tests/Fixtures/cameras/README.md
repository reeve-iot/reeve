# Camera fixtures

`go2rtc-fmp4-head.bin` is the head of a real fMP4 stream, captured 2026-08-21 from a live Aqara G5
camera through go2rtc: the untouched `ftyp` and `moov`, the first `moof`, and an `mdat` trimmed to
its parameter sets and a truncated keyframe.

It is committed rather than synthesised because the thing under test is exactly what makes it
peculiar. The container declares a 128x96 Baseline level 1.0 track with a seven-byte placeholder
SPS; the samples are 2688x1520 Main level 5.0. A fixture built from a correct encoder would agree
with itself and prove nothing.
