# Pedal ReTrig

A managed C# port for ReBuzz of the original Buzz machine **Intoxicat
GenRe — General Retrigger Machine** by **Karl Nilsson** (online handles:
*intoxicat* on the [Jeskola forums](https://forums.jeskola.net/),
*intoxicated* on [Buzz Machines](https://buzz.robotplanet.dk/machineinfo.php?id=7735)),
released 2005–2006.

> All the interesting ideas in this machine — the capture-and-retrigger
> concept, the parameter layout, the tracker-style effect-command
> vocabulary, the per-retrigger modulation system — are Karl's. This
> port adapts his work to ReBuzz's managed-machine SDK; it is not a
> new design.

It buffers incoming audio on a Trigger and loops it at a period of *N*
sixteenths of a tick. A tracker-style command set ramps, randomises,
reverses, pans and repitches each repeat.

> Like the original GenRe, this effect really needs to be **tracked in a
> pattern**. Just plugging it in and moving sliders is unlikely to yield
> usable results. (Trigger, as in GenRe, exists only as a pattern column.)

**v2.0** is a rebuild from the original `Intoxicat Genre.dll` itself rather
than from its help text. It implements all 31 commands, and its output was
checked sample-for-sample against the original x86 code running in an
emulator (see *Verification*). Parameters 0–8 have GenRe's names, ranges,
defaults and order, so **GenRe presets and pattern data transfer as they are**.

---

## Install

1. Build the project (`dotnet build -c Release`). The post-build target
   copies `Pedal ReTrig.NET.dll` and `Pedal ReTrig.prs.xml` to
   `C:\Program Files\ReBuzz\Gear\Effects\`.
2. Restart ReBuzz (or rescan the gear folder).
3. Add **Pedal ReTrig** to your song as an effect, route signal through
   it, and drive it from a pattern.

---

## Parameters

| # | Name           | Range     | Default | Meaning |
|---|----------------|-----------|---------|---------|
| 0 | ReTrigLength   | 0..254    | 32 (2 ticks) | Retrigger length in 16ths of a tick. **0 = 256** (16 ticks). A change while running takes effect at the next repeat. |
| 1 | Trigger        | 0 / 1     | —       | **1** = start capturing and retriggering. **0** = stop. Pattern column only (not in the rack), as in GenRe. |
| 2 | Retrigger Vol  | 0..254    | 128     | Volume of the retriggered audio, value/128 (128 = 100%). Setting it also resets any `01` ramp. |
| 3 | BufferMode     | New / Add | New     | **New** overwrites the buffer, **Add** sums new input into it (overdub, no gain compensation). Changing it silences the loop until the next repeat (GenRe quirk). |
| 4 | Effect Command | 0..254    | 254 (none) | See the command table. |
| 5 | Argument       | 0..254    | 0       | Argument for the command **on the same row**. A command row without an Argument uses 0, exactly as GenRe. |
| 6 | Attack         | 0..254    | 0       | Fade-in at the start of each repeat, as a fraction of its length (254 = whole repeat). |
| 7 | Decay          | 0..254    | 0       | Fade-out at the end of each repeat, same scaling. |
| 8 | Dry Volume     | 0..200    | 0 (−inf) | Dry input level, GenRe's curve: ≈0 dB at 144, +10 dB at 200. |
| 9 | Clear          | 0 / 1     | 0       | *Pedal ReTrig addition.* `1` stops, wipes the buffer and turns every effect off. Parameter settings are kept. |
| 10 | First Pass    | Silent / Play | Silent | *Pedal ReTrig addition.* What you hear during the first repeat after a Trigger, while it is still being captured. **Silent** is GenRe's behaviour (the loop is silent for one length, and only Dry plays). **Play** passes the audio being captured, so the stutter starts on the beat. |

### How capture works (as in GenRe)

- Trigger=1 starts recording into a 10-second buffer. **Recording continues
  after the first repeat** until the buffer is full, a command `00` arrives,
  or Trigger=0. Offsets (`03`, `04`) and longer lengths (`02`) can therefore
  reach audio that arrived *after* the trigger point.
- Each repeat is ReTrigLength long. At every repeat boundary the
  per-retrigger commands are applied and the Attack/Decay envelope restarts.

---

## Effect commands

Commands `01`–`0E` stay active until turned off with `A0` or `Ax`.
Commands marked *per repeat* act again at the start of every repeat.

| Code | Name | Action | Argument |
|------|------|--------|----------|
| `00` | <- Buffer | Restart from the beginning of the buffer and stop recording. Also restarts a stopped machine. | – |
| `01` | *Vol/Rtrg | Volume × arg/128, *per repeat* | `80` = no change |
| `02` | *Len/Rtrg | Length × arg/128, *per repeat* (accelerating / decelerating stutter) | `80` = no change |
| `03` | Offset T/16 | Start this many ticks into the buffer: whole ticks of arg/16 (GenRe truncates, so `08` = 0, `10` = 1 tick). Ignored if longer than the repeat. | ticks × 16 |
| `04` | *Offs/Rtrg | Move the start point by arg/256 of the length, *per repeat*; wraps after one length | amount |
| `05` | Reverse | **Toggle** reverse playback (also cancels `03`) | – |
| `06` | ManualPan | Pan; `80` = centre, `00` = left, `FF` = right (balance law) | position |
| `07` | *Pan/Rtrg | Move pan by arg − `80`, *per repeat* | `80` = no move |
| `08` | RandPan | Random pan around the `06` position, *per repeat* | amount |
| `09` | RandVol | Random volume, *per repeat* | amount |
| `0A` | ManPitch | Playback rate arg/128 | `80` = normal, `40` = octave down |
| `0B` | *Pitch/Rtrg | Rate × arg/128, *per repeat* | `80` = no change |
| `0C` | Rand Pitch | Random rate, *per repeat* | amount |
| `0D` | SemiPitch | Pitch in semitones | `80` = root, `8C` = +12 |
| `0E` | RandRtgLen | Random length, *per repeat* | amount |
| `0F` | ManDeClk | Fade the loop out over the last arg/128 of the **current tick** (one-shot) | fraction |
| `A0` | All Off | All effects off, pitch/pan/offset back to normal | – |
| `A1`–`AF` | Off *x* | Turn off command `0x` only (`A5` = reverse off, `AA` = manual pitch off, …) | – |

Pitch also scales the offset (GenRe: the read position is (offset) × rate + phase).

---

## Differences from GenRe

Deliberate, small, and all listed here:

1. **Stop fades out** over ~6 ms instead of cutting (removes the click on Trigger=0).
2. **Turning an effect off returns it to neutral.** In GenRe, `A9`/`AC`/`AE`
   left the last random value in force, `AA`/`AD` left the pitch where it
   was, `A3` left the offset, `A6` moved pan hard left, and `A0` kept the
   last random volume. Here they reset. Ramps (`A1`, `A2`, `A7`, `AB`) freeze
   at their current value, as in GenRe.
3. **Pan starts centred** (GenRe initialised it slightly left, audible only
   if `07`/`08` were used before `06`).
4. **Buffer is 10 s at the current sample rate** (GenRe: 441 000 frames, i.e.
   9.2 s at 48 kHz). Reading past the end gives silence instead of overrunning.
5. **`0F` with argument 0** cuts at the end of the tick (GenRe produced an infinite sample).
6. Additions: **Clear** (param 9) and **First Pass** (param 10).

Everything else, including the quirks (first repeat silent by default, `03` in
whole ticks, `05` toggling, BufferMode changes silencing until the next repeat,
lengths that `02` shrinks to zero turning into a held sample), behaves like the original.

---

## Presets

`Pedal ReTrig.prs.xml` ships with `process_001`, converted from a GenRe
preset bank: an accelerating stutter where each repeat is 38% the length of the
previous one (`02` with argument `31`). Any GenRe `.prs.xml` converts by
changing `Machine="Intoxicat Genre"` to `Machine="Pedal ReTrig"`. The
parameter names and indexes already match.

---

## Usage patterns

### Basic stutter (on the beat)
Set **First Pass = Play** and **Dry Volume ≈ 144** in the rack, then:

```
Row  Trigger  ReTrigLength
00   1        04              ← capture and loop 4/16 of a tick
08   0        .               ← stop; dry continues
0C   1        02              ← new capture, shorter loop
```

With First Pass = Silent (GenRe), the loop starts one length after the
trigger. Put the Trigger one length early, or use it as a gap.

### Accelerating zip
```
Row  Trigger  ReTrigLength  Effect  Argument
00   1        20            02      60       ← each repeat 75% of the last
10   0        .             A2      .
```

### Reverse, pan, octave down
```
Row  Trigger  Effect  Argument
00   1        .       .
01   .        05      .        ← reverse (toggle)
02   .        06      F0       ← pan right
03   .        0D      74       ← −12 semitones
20   .        A0      .        ← all off
```

---

## Verification (v2.0)

- The original `Intoxicat Genre.dll` was disassembled. Its spec is
  `claude/Buzz_Genre_Spec_FromBinary.md` in the project notes.
- Its Tick and Work code was run in an x86 emulator (Unicorn) next to
  `GenreEngine.cs`, with identical input and events, in 35 scenarios: every
  command, envelopes, Add mode, live length/volume changes, re-triggers, the
  buffer end, and `process_001`. All match to within −137 dBFS (float rounding).
  The only intended differences (stop fade, Ax neutral reset) were checked separately.
- The machine was compiled against the ReBuzz `BuzzGUI.Interfaces` sources
  (commit `95e9ac2`, 2026-10-29) and driven through its property setters and
  `Work` as the host does.
- Run live on **ReBuzz 1847-preview**: loads, preset bank auto-loads, value
  descriptions render, the Trigger pattern column retriggers.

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

All design credit belongs to Karl: the capture-and-retrigger concept,
the nine-parameter layout, the effect-command vocabulary, the New/Add
buffer modes and the Attack/Decay envelopes are all from his original.
v2.0 reimplements their behaviour in C# from an analysis of the original
binary. No original source code was available or used.

From Karl's original help file:

> *Thanks to all the helpful devs that answer questions and make their
> code available for us mere mortals to look at. Also thanks to all those
> that have tested the machine and reported bugs and suggestions.*

Bugs and comments on this port to its maintainer; bugs and comments on
the original design concept to Karl at the email above.

---

## Licence

Copyright (C) 2026 thepedal. GNU General Public License v3.0 or later. See
`LICENSE`. This covers the code of this port. Karl Nilsson's original machine
is his own work and is not included here.
