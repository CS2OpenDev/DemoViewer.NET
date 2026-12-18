## What's new in 0.12.0

Demos from the November 2026 game update play again in 2D, round numbers match the scoreboard on pro and
FACEIT demos, smoother 2D playback, and better reel clips.

**Demos recorded after the November 2026 game update work in 2D.** The update changed how the game writes
some of its values, and players and objects stopped moving in 2D playback partway through these demos. The
analysis engine moves to CS2DemoKit 0.15.1, which reads them.

**Round numbers match the scoreboard.** Pro and FACEIT demos open with warmup, a knife round and a second
warmup, and the app counted those, so round labels ran one or two rounds ahead of the scoreboard. Rounds are
now named as the scoreboard counts them across the app: the Stats tab and player details, highlight titles,
reels, Match Overview, Player Overview, the 2D round bands, timeline and export range, and in the Strat
Book the Scouting Report, Situations, strats, Suggested Tags, the Round Tagger, the Utility Book and the
Matrix. A warmup or knife round reads "demo round N". The Matrix's round filters leave them out.

**Smoother 2D playback.** Playback ran at about 87% speed on Windows and hitched several times a second. It
now keeps real time at every speed, players move along their path instead of surging between samples, and
tokens no longer vanish for a frame. Background analysis waits while a demo plays, which removes the
remaining hitches; turn that off with **Pause while a demo plays** in Settings. A new **2D playback** panel in
Diagnostics records a playback session and reports its frame timings.

**Better reel clips.** A multi-kill clip opens with your reels lead-in before its first kill instead of on
it. Clutch clips start at the first kill of the clutch rather than in the last seconds of the round, and a
player who wins clutches in consecutive rounds gets a clip for each. Highlights are scanned again once
after updating so existing demos pick this up.

**FACEIT.** The FACEIT anti-cheat stops CS2 from starting while it runs, so Live Sync and reels used to fail
with an access error. They now say FACEIT is running and wait until you close it.

**Fixes.** A review of the whole codebase fixed over 300 defects. Among the ones you may notice:

- Bookmarks are saved per demo. Bookmarks from earlier versions can't be matched to a demo, and the
  Bookmarks flyout says how many were left behind.
- Starting DemoViewer while it runs brings the open window forward, and a `.dem` you open goes to it.
- A settings save blocked by antivirus or a sync client retries instead of failing.
- Library export refuses a folder that already has files in it, and never deletes from it.
- A time zone or daylight saving change no longer re-analyses the whole library.
- A damaged annotation file is set aside and reported instead of being overwritten.
- The 2D view keeps the floor you picked across tab switches.
- GIF exports too large to buffer are refused up front, with a suggestion.
- The Rule Workbench refuses Save As over another ruleset and keeps unsaved edits per file.
- Turning Live Sync off stops a running session.
- A staged extension update that fails to load is removed at the next start.

**For extension authors.** The extension SDK is 2.4, built against CS2DemoKit 0.15.1. It adds
`IRoundFacts.MatchRound` and `RoundNumbers.ShownRound` for showing the scoreboard's round, and
`MarkerSmoothing.Interpolate` for markers in a scene. The Strat Book requires host 2.4.

<details>
<summary>What was new in 0.11.0 and earlier</summary>

**0.11.0** brought Data transfer, which moves a library's analysis and your Strat Book between computers;
the Scouting Report, one page per opponent with map layers and exports, in place of the Opponent Dossier;
and first-party extensions you can install, update and remove from Settings.

**0.10.0** brought Theme Customization, with your own copies of any theme and a live preview; a
warning before Live Sync or Reels launch CS2 with `-insecure`, and a restore banner on every profile
if a patched install was left behind; a first-run setup whose folders reach the Library straight
away; a walkthrough that follows your profile; and a switch to turn off automatic update checks.


**0.9.0** brought third-party extensions, loaded in their own context with a signature check and
an opt-in for unsigned ones, with faults contained and a `--safe-mode` launch; a library that knows
a demo by its SHA-256, so moved, renamed and remounted demos keep their analysis; network folders
that no longer prune themselves before they mount; one parse per demo for everything the app reads,
which made a library sweep 26 to 48% faster and opening a demo 21 to 38% faster on the benchmark
demos; a processing queue panel with Move to top; and an opt-in beta channel.

**0.8.2** brought the Strat Room as the Strat Book extension: Situation Search, Round Tagger,
Strat Book, Utility Book, the Review Queue with reels, and the Opponent Dossier, all behind one
switch that gives back its memory when turned off. The analysis engine moved to the 0.13 line: a
weapon's clip reads the real magazine count, smokes decode their full state, and a round's winner
comes from the server's own verdict.

**0.8.1** rebuilt the Stats page: a scoreboard with per-column scales and a podium, fifteen
aim-quality columns and an Aim board measuring reaction, time to first damage and spray control from
what the demo records about every shot, a spray plot with your own bullets drawn over the recoil
pattern, collision geometry for all ten shipped maps so the seventeen sight-dependent columns
stopped reading a flat zero, a dash instead of a zero wherever a cell has no data, CS2's own icons
through the app and the kill feed, and an Analysis graph that draws the rules the engine really ran,
per player, instead of its shared scaffolding. Counter-strafe figures fell: the window had been too
long and was crediting shots taken after you had already stopped.

**0.8.0** rebuilt the 2D playback view on a new Skia compositor: annotations you can draw on the map
with their own time envelopes, saved beside the demo; video export straight out of the 2D view as
WebM, MP4 or GIF; maps with more than one floor, with the level switching as the action moves;
a scrubbable timeline with tracks for rounds, kills, the bomb and your annotations; following a
player by clicking their card; and a headless `dv2d` command for rendering, exporting and
benchmarking from a terminal. Drawing a frame became one Skia operation that allocates nothing per
frame and holds p99 2.5 ms at 1080p against an 8 ms budget.

**0.7.2** was a maintenance release. Demos that used to fail analysis outright started working
again: a frame sharing a tick with a checkpoint the analyzer had picked took out 6 of 15 demos
across a real matchmaking replays folder, and the more cores you had the more likely you were to hit
it. Analysis also got roughly 25% faster to parse and 13% faster to evaluate, with total allocation
down between a third and a half. A dead player's entity reference stopped resolving to whatever
happened to occupy that slot, and the "What's new" window stopped opening ahead of the main one.

**0.7.1** was a maintenance release: the parser and analysis engine moved out to
[CS2DemoKit](https://github.com/CS2OpenDev/CS2DemoKit) and are consumed from nuget.org as packages,
shrinking the source tree here by roughly a hundred thousand lines, and the editor schema file for
rule authors became `cs2demokit-rules.schema.json` (existing `dv-rules.schema.json` references keep
working).

**0.7.0** was the open-source debut: the source moved to a public repository under MIT, releases
and auto-updates began coming from it, damage stats stopped overcounting same-frame burst hits, and
analysis allocation dropped by roughly half.

**0.6.0** turned the update offer into a full release-notes window with a once-per-update "What's
new" screen, added a damaged-demo banner, made Settings navigable with a jump-chip strip, checked
for ffmpeg before reels start, extended every theme to all surfaces, and added keyboard shortcuts,
window-state memory, and humane error messages.

**0.5.2–0.5.4** brought the in-app updater, the Match Overview landing page with a bundled sample
match, a first-run walkthrough, roughly 24× lower memory after closing a demo, rich play-based
highlights with in-app reels, and a long list of scoring and roster correctness fixes.

</details>

---

## Install

Download the one installer for your platform. Nothing else is required:

- **Windows**: `…-win-Setup.exe`
- **macOS (Apple Silicon)**: `…-osx-Setup.pkg`
- **Linux (x64)**: the `…-linux…AppImage`

Each installer is **self-contained**: it bundles the .NET runtime **and** the map assets, so a single download has everything.

The macOS build is signed and notarized. The Windows and Linux builds are **unsigned** (signing is planned):
- **Windows**: at the SmartScreen prompt, click **More info → Run anyway**.

Every asset is listed in `SHA256SUMS` and carries a build provenance attestation:
`gh attestation verify <file> --repo CS2OpenDev/DemoViewer.NET`.

> The `.nupkg`, `RELEASES*`, and `releases.*.json` files below are what the in-app updater reads; you don't need to download them by hand.
