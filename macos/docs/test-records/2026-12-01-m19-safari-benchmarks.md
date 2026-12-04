# Milestone 19 test record: Saker against Safari

- Date: 2026-12-01
- Build: `main` after merging milestone 18 (8effc34), optimised (`-O`) with `swiftc` from the Command Line Tools,
  ad-hoc signed. Safari 27.2. macOS 27.2.1, Apple Silicon.
- Method: each benchmark opened from browserbench.org with `startAutomatically=true` (the same parameter in both
  browsers, so JetStream shows its "non-standard parameters" note in both); one run each, one browser at a time,
  Saker first. Scores read from the finished page.
- Conditions: both browsers as the user has them, with their extensions on (Saker: uBlock Origin Lite, No Youtube
  Shorts, SponsorBlock; Safari: PiPifier, uBlock Origin Lite, 1Password, Userscripts). Saker's window was
  1200×800, Safari's 1800×1041. The Mac was in normal use, not idle.

| Benchmark | Saker | Safari |
| --- | --- | --- |
| Speedometer 3.1 | 38.3 ± 2.6 | 33.4 ± 3.0 |
| JetStream 3.0 | 333.45 | 257.69 |
| MotionMark 1.3.1 | 8,971.89 at 60 fps ± 5.09% (milestone 18, full screen) | 9,154.76 at 60 fps ± 2.78% (started by the user; 1800×1041 window) |

Both use the same system WebKit, so the gap is likely conditions (Safari's extensions, notably Userscripts and
1Password, which inject into every page; window size; background activity) rather than Saker being faster. MotionMark,
which mostly measures graphics, is within the margin of error. One run each is not enough to call a winner; the
results do show Saker adds no measurable cost over Safari.

Saker's Speedometer with extensions on (38.3) against milestone 18's run with them off (41.9 ± 4.4) is within the
margin of error.

## Extensions' cost in Saker

Back to back on the same build, Saker in front, Speedometer 3.1:

| Extensions | Score |
| --- | --- |
| On (uBlock Origin Lite, No Youtube Shorts, SponsorBlock) | 38.5 ± 3.4 |
| Off | 44.2 ± 3.0 |

About 13% slower with them on. On browserbench.org only uBlock Origin Lite acts: SponsorBlock and No Youtube Shorts
declare content scripts for youtube.com only, while uBlock has 51 network rule sets and injects its page scripts into
every frame, and Speedometer loads each test in a frame. The extension settings were backed up and restored.

This Mac is an M2 Pro (16 GB). Published Safari scores for Speedometer 3 on M2-class Macs are about 30–35, so
Saker's 38–44 is in line with the hardware.

## Both browsers with extensions off

Safari's extensions were switched off by the user in Safari's settings; Safari in front, one run each.

| Benchmark | Saker, extensions off | Safari, extensions off |
| --- | --- | --- |
| Speedometer 3.1 | 44.2 ± 3.0 | 39.7 ± 3.4 |
| JetStream 3.0 | 318.84 (milestone 18) | 233.14 |

Speedometer: Safari gained about 19% with its extensions off (33.4 to 39.7), Saker about 15% (38.5 to 44.2); the
two are within each other's margins. JetStream: Safari's run with extensions off (233.14) came in below its run with
them on (257.69), so JetStream varies by tens of points between runs on this Mac; Saker was ahead in all its runs
(318.84, 333.45), but the cause of that gap was not found.
