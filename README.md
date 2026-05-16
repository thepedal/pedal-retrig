# Pedal ReTrig

A managed C# port for ReBuzz of the original Buzz machine **Intoxicat
GenRe — General Retrigger Machine** by **Karl Nilsson** (online handles:
*intoxicat* on the [Jeskola forums](https://forums.jeskola.net/),
*intoxicated* on [Buzz Machines](https://buzz.robotplanet.dk/machineinfo.php?id=7735)),
released 2005.

> All the interesting ideas in this machine — the capture-and-retrigger
> concept, the parameter layout, the tracker-style effect-command
> vocabulary, the per-retrigger modulation system — are Karl's. This
> port adapts his work to ReBuzz's managed-machine SDK; it is not a
> new design.

Buffers incoming audio on a Trigger event and loops the captured chunk
at a period of *N* sixteenths of a tick, with a tracker-style command
vocabulary for offset / reverse / pan / pitch.

> Like the original GenRe, this effect really needs to be **tracked in a
> pattern**. Just plugging it in and moving sliders is unlikely to yield
> usable results.

---

## Install

1. Build the project (`dotnet build -c Release`). The post-build target
   copies `Pedal ReTrig.NET.dll` to `C:\Program Files\ReBuzz\Gear\Effects\`.
2. Restart ReBuzz (or rescan the gear folder).
3. Add **Pedal ReTrig** to your song as an effect, route signal through
   it, and drive it from a pattern.

---

## Parameters

| # | Name           | Range       | Default | Meaning |
|---|----------------|-------------|---------|---------|
| 0 | ReTrigLength   | 0..256      | 12      | Retrigger period, in 16ths of a tick. **0 wraps to 256** (= 16 ticks), matching the original genre quirk. |
| 1 | Trigger        | 0 / 1       | 0       | **1** = capture incoming audio and start retriggering. **0** = stop retrigger. |
| 2 | Retrigger Vol  | 0..254      | 128     | Linear gain on the retriggered audio. 128 = unity (0 dB). |
| 3 | BufferMode     | New / Add   | New     | On Trigger=1: **New** overwrites the buffer, **Add** mixes input into existing buffer. *Add has no auto-gain reduction — repeated triggers compound and clip.* |
| 4 | Effect Command | 0..254      | 0       | Tracker-style command code. See table below. |
| 5 | Argument       | 0..254      | 0       | Argument for the Effect Command. Sticky: writing Argument alone updates the stored value without firing a command. |
| 6 | Attack         | 0..254      | 0       | Per-retrigger fade-in. Length expressed as a fraction of the retrigger period (0 = instant). |
| 7 | Decay          | 0..254      | 0       | Per-retrigger fade-out. Same scaling as Attack. |
| 8 | Dry Volume     | 0..254      | 0       | Linear gain on the dry (unprocessed) input. Default **0 = mute** (-inf dB), matching genre. 128 = unity. |
| 9 | Clear          | 0 / 1       | 0       | **Master reset.** Writing `1` wipes the capture buffer, clears all persistent FX, stops any current retrigger, and snaps Trigger back to 0. Auto-reverts to 0 after firing. User-set parameter values (Retrigger Vol, Attack, Decay, etc.) are **not** reset — only runtime state. |

---

## Effect commands

### Implemented in v1.0

| Code | Action | Argument |
|------|--------|----------|
| `00` | Rewind buffer to start. Also revives a buffer stopped by `Trigger=0`. | ignored |
| `03` | Manual offset — start playback `arg/16` ticks into the buffer. Persistent until cleared. | offset |
| `05` | Reverse playback direction. Persistent. | ignored |
| `06` | Manual pan. `80` ≈ centre, `00` = full L, `FE` = full R. Persistent. | pan position |
| `0A` | Manual pitch — linear playback rate. `80` = 1×, `40` = 0.5× (octave down), `C0` = 1.5×. Persistent. | rate |
| `A0` | Turn **all** persistent effects off (reverse, offset, pan, pitch). | ignored |

### Deferred to a future version

| Code | Planned action |
|------|----------------|
| `01` | Increase/decrease the volume each retrigger (`80` = no change) |
| `02` | Increase/decrease the retrigger length each retrigger |
| `04` | Increase/decrease the offset each retrigger |
| `07` | Move pan position each retrigger |
| `08` | Random pan, argument = amount |
| `09` | Random volume |
| `0B` | Increase/decrease the pitch each retrigger |
| `0C` | Random pitch, argument = amount |
| `0D` | Manual pitch in semitones (`80` = root) |
| `0E` | Random retrigger length |
| `0F` | Manual end-declicker, argument is fraction of tick to ramp down |
| `A1`..`AF` | Per-effect turn-offs (`A5` clears reverse only, `AA` clears manual pitch only, etc.) |

These slots are present as commented `case` labels in `PedalReTrig.cs`
near `ApplyCommand`; adding them is mechanical once the per-iteration
modulation hook (already in the playback loop) is wired up.

---

## Usage patterns

### Basic stutter
Pattern a Trigger=1 on the rows you want a new capture-and-loop, and
Trigger=0 on the rows you want it to stop:

```
Row  Trigger  ReTrigLength
00   1        4               ← grab the next 4/16 of a tick and loop it
04   .        .
08   0        .               ← stop. dry passes through (if Dry Volume > 0)
0C   1        2               ← shorter loop, half the period
```

### Glitch march
Hold the trigger and vary the length per row:

```
Row  Trigger  ReTrigLength
00   1        16              ← full tick loop
04   .        8               ← halve mid-loop
08   .        4               ← quarter
0C   .        2               ← rapid stutter
```

Length changes mid-loop take effect on the **next** capture; if you want
an immediate change, re-trigger (Trigger=1) on the same row.

### Reverse-and-pan tricks
Persistent effects layer additively. To get a reversed, panned-right
stutter that runs at half speed:

```
Row  Trigger  Effect  Argument
00   1        .       .         ← grab the input
01   .        05      00        ← reverse on
02   .        06      FE        ← pan hard right
03   .        0A      40        ← pitch ×0.5 (octave down)
...
20   .        A0      00        ← clear all FX → back to normal forward stutter
```

### Buffer mode = Add
Set BufferMode to **Add** before a row of Trigger=1 to layer the new
input on top of whatever's already in the buffer rather than overwriting
it. **There is no automatic gain reduction**, so each successive Add
trigger grows louder — drop Retrigger Vol to compensate or expect clipping.

---

## Design notes / caveats

- **Clear vs. Effect Command `A0`.** Two different operations: `A0` clears
  only the persistent FX flags (reverse / offset / pan / pitch) so the
  current retrigger keeps playing but without effects. `Clear` (slot 9)
  is a full master reset — buffer wiped, retrigger stopped, FX flags
  cleared, Trigger snapped to 0. Use `A0` for "drop the effects mid-loop";
  use `Clear` for "back to a fresh machine".
- **Trigger=1 on consecutive rows.** The setter fires once per non-empty
  pattern row, so writing 1 on row 0 and 1 on row 4 will fire two fresh
  captures. If ReBuzz happens to deduplicate identical consecutive values
  for global parameters (this depends on ReBuzz internals), insert a `0`
  or `Effect 00` between two `1`s to be safe.
- **Argument stickiness.** Writing only Argument on a row updates the
  stored value but doesn't fire a command. A subsequent Effect-without-
  Argument row uses whatever Argument was last written. This matches
  genre's behaviour.
- **Dry Volume default = 0.** Genre's default is "-inf dB" — only the
  retriggered audio plays. Raise Dry Volume to 128 if you want
  unity-gain passthrough mixed with the stutter.
- **Capture window cap.** The internal buffer is 4 seconds at 96 kHz
  stereo. At sub-60 BPM with very long retrigger periods the capture
  could in theory exceed this; periods that would are clamped to the
  buffer size.

---

## Credits

This machine is a port of **Intoxicat GenRe — A General Retrigger
Machine**, an original Jeskola Buzz effect machine by:

**Karl Nilsson** — *kjnilsson [at] gmail.com*
Online handles:
- **intoxicat** on the Jeskola Forums — <https://forums.jeskola.net/>
- **intoxicated** on Buzz Machines — <https://buzz.robotplanet.dk/machineinfo.php?id=7735>

Released 2005 (`Intoxicat Genre.dll`, dated 17 April 2006, with help
file dated 24 September 2005 by the author).

All design credit belongs to Karl — the capture-and-retrigger concept,
the nine-parameter layout, the effect-command vocabulary (00 rewind, 03
manual offset, 05 reverse, 06 manual pan, 0A manual pitch, A0 clear-all,
plus per-retrigger and random commands), the New/Add buffer modes, and
the Attack/Decay declicker envelopes are all from his original. This
port faithfully reproduces them on top of ReBuzz's managed-machine SDK.

From Karl's original help file:

> *Thanks to all the helpful devs that answer questions and make their
> code available for us mere mortals to look at. Also thanks to all those
> that have tested the machine and reported bugs and suggestions.*

Bugs and comments on this port to its maintainer; bugs and comments on
the original design concept to Karl at the email above.
