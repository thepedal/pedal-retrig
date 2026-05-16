// =============================================================================
//  Pedal ReTrig  —  managed C# port of Intoxicat GenRe (General Retrigger).
//
//  Effect machine that buffers incoming audio on a Trigger=1 event, then loops
//  the captured chunk at a period of ReTrigLength × (1/16) tick. Modelled on
//  Karl Nilsson's "Intoxicat Genre" (Buzz, 2005).
//
//  Parameter layout matches the original 9 globals in declaration order so a
//  user's pattern column mapping from genre lands on the equivalent column
//  here. Preset-index stability (Build §3.3) further depends on never
//  reordering or inserting in the middle of this list — append-only for
//  future revisions.
//
//     0  ReTrigLength   0..256   default 12    16ths of a tick. 0 = 256 (genre quirk)
//     1  Trigger        0/1      default 0     1 = sample + retrigger, 0 = stop
//     2  Retrigger Vol  0..254   default 128   linear; 128 = unity (0 dB)
//     3  BufferMode     0/1      default 0     0 = New (overwrite), 1 = Add
//     4  Effect Cmd     0..254   default 0     tracker-style command (see below)
//     5  Argument       0..254   default 0     argument for Effect Command
//     6  Attack         0..254   default 0     declicker, fraction of retrig period
//     7  Decay          0..254   default 0     declicker, fraction of retrig period
//     8  Dry Volume     0..254   default 0     linear; 0 = mute (-inf), 128 = unity
//     9  Clear          0/1      default 0     1 = master reset (buffer + FX + state)
//
//  Effect command set in v1.0 (subset of genre's 0x00..0x0F + 0xA0..0xAF):
//     0x00  rewind buffer to start (also revives a buffer stopped by Trigger=0)
//     0x03  manual offset (Argument/16 ticks into the buffer); persistent
//     0x05  reverse direction; persistent
//     0x06  manual pan (0x80 ≈ centre); persistent
//     0x0A  manual pitch (linear playback rate; 0x80 = 1×); persistent
//     0xA0  turn all persistent effects off
//
//  Deferred for a later version (see ApplyCommand for the no-op slots):
//     0x01 / 0x02 / 0x04 / 0x07 / 0x0B  per-retrigger increment of vol/len/offset/pan/pitch
//     0x08 / 0x09 / 0x0C / 0x0E         random pan / vol / pitch / length
//     0x0D                              manual pitch in semitones (0x80 = root)
//     0x0F                              manual end-declicker with per-tick fraction
//     0xA1..0xAF                        individual effect turn-offs
//
//  v1.0 scope choice: capture + loop + envelopes + dry mix + the persistent
//  / immediate command subset above. Per-retrigger drift, randomisation and
//  the end-declicker all hang off the same per-iteration state recompute, so
//  adding them later is mechanical — the integration hook is the wrap-point
//  inside the per-sample loop (search for "per-retrigger commands" comment).
//
//  Cross-refs to project notes (`ReBuzz_ManagedMachine_Notes_*.md`):
//   * PedalComp §1     — effect Work() uses ±32768 scale; normalise on the way in,
//                        de-normalise on the way out.
//   * PedalComp §2     — ParameterDecl MinValue must be ≥ 0; no negative ranges.
//   * Core §13         — Work() runs per audio buffer, not per tick; pending events
//                        are drained at the top of each Work() call.
//   * Core §9          — Byte ceiling is 254 (255 = NoValue sentinel); Word ceiling
//                        is 65534 (65535 = NoValue). MaxValue=256 → Word.
//   * Core §25         — IsStateless = true HIDES the parameter from the rack.
//                        Trigger / Effect / Argument are visible rack controls,
//                        so they MUST be non-stateless. Per-row firing relies on
//                        ReBuzz's normal pvalue / NoValue mechanism: empty rows
//                        carry no event; rows with a value invoke the setter.
//   * Core §18         — setters fire before Work() each buffer; pending-event
//                        flags drained at the top of Work().
//   * Build §3.3       — never reorder or insert parameters; append only.
// =============================================================================

using System;
using Buzz.MachineInterface;
using BuzzGUI.Interfaces;

namespace PedalReTrig
{
    [MachineDecl(Name = "Pedal ReTrig",
                 ShortName = "ReTrig",
                 Author = "Pedal (port of Intoxicat GenRe by Karl Nilsson, 2005)",
                 MaxTracks = 0)]
    public class PedalReTrigMachine : IBuzzMachine
    {
        // ---- constants ------------------------------------------------------
        const float SCALE        = 1f / 32768f;     // PedalComp §1: ReBuzz ±32768
        const float INV_SCALE    = 32768f;

        // Pre-allocated capture buffer. 4 seconds stereo at 96 kHz = 384 k frames.
        // Two float[] arrays at this size = ~3 MB total. Covers 16 ticks at any
        // sane tempo (16 ticks at 60 BPM / 4 TPB ≈ 4 s; faster tempos use less).
        // Allocating once at construction means the audio thread never allocates
        // — Core §16 GC-pressure rule.
        const int   MAX_BUFFER_FRAMES = 96000 * 4;

        // Anti-click fade applied on Trigger=0 → Idle. Short enough to be inaudible
        // but long enough to suppress the discontinuity at hard stop.
        const float STOP_FADE_STEP   = 1f / 256f;   // ≈ 5.8 ms at 44.1 kHz

        // ---- host -----------------------------------------------------------
        readonly IBuzzMachineHost host;
        public PedalReTrigMachine(IBuzzMachineHost host) { this.host = host; }

        // =====================================================================
        //  Parameters
        //
        //  Order below is the preset-binding contract (Build §3.3). For each
        //  parameter the property setter writes both the persistent value AND
        //  any pending-event flag that Work() will drain. The persistent value
        //  is what the rack shows; the pending flag is what drives the DSP
        //  state machine.
        //
        //  None of Trigger / Effect / Argument is marked IsStateless — Core §25
        //  notes that IsStateless removes the parameter from the rack entirely.
        //  Per-row event firing instead relies on ReBuzz's standard
        //  pvalue-vs-NoValue handling: an empty pattern row writes NoValue and
        //  the setter is not invoked; a row with a value writes that value to
        //  pvalues and invokes the setter.
        // =====================================================================

        // ----- 0. ReTrigLength ----------------------------------------------
        // Encoded as 0..256 (Word; MaxValue > 254). genre's help: "Range
        // 0x01–0x100 (NB: 00 = 100 = 16 ticks)" — value 0 is an alias for 256
        // (16 ticks of retrigger period). Default 12 → 12/16 of a tick.
        // Stored as-is; the wrap-to-256 happens in ComputeRetrigFrames().
        [ParameterDecl(Name = "ReTrigLength",
                       MinValue = 0, MaxValue = 256, DefValue = 12,
                       Description = "Retrigger period in 16ths of a tick. 0 wraps to 256 (16 ticks).")]
        public int ReTrigLength { get; set; } = 12;

        // ----- 1. Trigger ----------------------------------------------------
        // Two-state event. Property holds last-written value so the rack
        // displays it. Setter raises a pending flag that Work() consumes.
        int _trigger;
        [ParameterDecl(Name = "Trigger",
                       MinValue = 0, MaxValue = 1, DefValue = 0,
                       ValueDescriptions = new[] { "Stop", "Trig" },
                       Description = "1 = capture input and start retrigger. 0 = stop retrigger.")]
        public int Trigger
        {
            get => _trigger;
            set
            {
                _trigger = value;
                if (value == 1) _pendingStart = true;
                else            _pendingStop  = true;
            }
        }

        // ----- 2. Retrigger Vol ---------------------------------------------
        // Linear gain. 128 = unity (matches genre's "128 [100.0%]" default).
        // Plain auto-property; no per-set side effect needed because the read
        // happens once per Work() at the top of the loop.
        [ParameterDecl(Name = "Retrigger Vol",
                       MinValue = 0, MaxValue = 254, DefValue = 128,
                       Description = "Retriggered-audio volume. 128 = 100% (unity).")]
        public int RetriggerVol { get; set; } = 128;

        // ----- 3. BufferMode ------------------------------------------------
        // 0 New (overwrite on each Trigger=1), 1 Add (mix into existing buffer).
        // genre warns Add has no auto-gain reduction; we preserve that
        // faithfully — repeated Add triggers compound and clip.
        [ParameterDecl(Name = "BufferMode",
                       MinValue = 0, MaxValue = 1, DefValue = 0,
                       ValueDescriptions = new[] { "New", "Add" },
                       Description = "On Trigger=1: New overwrites buffer, Add mixes input into existing buffer.")]
        public int BufferMode { get; set; } = 0;

        // ----- 4. Effect Command --------------------------------------------
        // Tracker-style command. Each row that writes a non-NoValue raises a
        // pending event; the actual handler runs in Work() so the Argument
        // setter (which may fire before or after this one within the same
        // tick) has had a chance to update _lastArgument first.
        int _effectCommand;
        [ParameterDecl(Name = "Effect Command",
                       MinValue = 0, MaxValue = 254, DefValue = 0,
                       Description = "Tracker command. 00=rewind, 03=offset, 05=reverse, 06=pan, 0A=pitch, A0=clear-all. See README.")]
        public int EffectCommand
        {
            get => _effectCommand;
            set
            {
                _effectCommand     = value;
                _pendingCommand    = value;
                _hasPendingCommand = true;
            }
        }

        // ----- 5. Argument --------------------------------------------------
        // Sticky in genre: writing Argument alone updates the stored value
        // without firing a command. The most recent Argument is used when a
        // command fires that needs one. We track _lastArgument as the sticky
        // copy used by ApplyCommand.
        int _argument;
        int _lastArgument;
        [ParameterDecl(Name = "Argument",
                       MinValue = 0, MaxValue = 254, DefValue = 0,
                       Description = "Argument for the Effect Command on the same row (or most recent value).")]
        public int Argument
        {
            get => _argument;
            set
            {
                _argument     = value;
                _lastArgument = value;
            }
        }

        // ----- 6. Attack ----------------------------------------------------
        // Per-retrigger fade-in; ramp length as fraction of retrigger period.
        // 0 = instant, 254 = full period spent ramping up. genre describes:
        // "Envelope/declicker. Ramps up at the beginning of a retrigger."
        [ParameterDecl(Name = "Attack",
                       MinValue = 0, MaxValue = 254, DefValue = 0,
                       Description = "Per-retrigger fade-in length, fraction of retrigger period (0 = instant).")]
        public int Attack { get; set; } = 0;

        // ----- 7. Decay -----------------------------------------------------
        // Per-retrigger fade-out; same semantics at the trailing edge.
        [ParameterDecl(Name = "Decay",
                       MinValue = 0, MaxValue = 254, DefValue = 0,
                       Description = "Per-retrigger fade-out length, fraction of retrigger period (0 = instant).")]
        public int Decay { get; set; } = 0;

        // ----- 8. Dry Volume ------------------------------------------------
        // Linear gain on the unprocessed input. Defaults to 0 (silence)
        // matching genre's "-inf dB" default: the effect plays only the
        // retriggered buffer by default, no dry passthrough. Raise to 128
        // for unity-gain dry mixing.
        [ParameterDecl(Name = "Dry Volume",
                       MinValue = 0, MaxValue = 254, DefValue = 0,
                       Description = "Dry-signal gain. 0 = -inf dB (mute), 128 = 0 dB (unity).")]
        public int DryVolume { get; set; } = 0;

        // ----- 9. Clear -----------------------------------------------------
        // Master reset. Distinct from Effect Command 0xA0 (which only clears
        // persistent FX while leaving the buffer and state intact); Clear=1
        // wipes everything — buffer contents, capture/playback state, all
        // persistent FX flags, and the Trigger backing field — putting the
        // machine in the same state it had immediately after construction.
        //
        // The user-configurable parameter VALUES are NOT reset (Retrigger
        // Vol, Attack, Decay etc. remain wherever the user set them); only
        // the runtime / playback state is cleared. The exception is Trigger,
        // whose displayed value is more state than setting — it snaps to 0
        // so the rack reflects the new Idle state.
        //
        // Auto-reverts to 0 after firing so the rack returns to resting
        // position without the user having to drag the slider back. In a
        // pattern, write 1 on the row that should perform the reset; the
        // slider visual is purely an indicator of "fired this buffer".
        //
        // Appended at parameter slot 9 to keep existing v1.0/v1.1 preset
        // bindings stable (Build §3.3 append-only rule).
        int _clear;
        [ParameterDecl(Name = "Clear",
                       MinValue = 0, MaxValue = 1, DefValue = 0,
                       ValueDescriptions = new[] { "off", "Clear" },
                       Description = "1 = reset machine to initial state (wipe buffer, clear all FX, stop retrigger). Auto-reverts.")]
        public int Clear
        {
            get => _clear;
            set
            {
                _clear = value;
                if (value == 1) _pendingClear = true;
            }
        }

        // =====================================================================
        //  Pending-event flags (drained at top of Work — Core §6.3 pattern)
        // =====================================================================

        bool _pendingStart, _pendingStop;
        int  _pendingCommand;
        bool _hasPendingCommand;
        bool _pendingClear;

        // =====================================================================
        //  State machine + capture / playback state
        // =====================================================================

        enum State { Idle, Capturing, Retriggering, Stopping }
        State _state = State.Idle;

        readonly float[] _bufL = new float[MAX_BUFFER_FRAMES];
        readonly float[] _bufR = new float[MAX_BUFFER_FRAMES];
        int _bufFrames;          // length of currently-captured chunk in frames

        int    _captureRemaining;
        int    _captureWritePos;

        double _playPos;         // fractional under manual-pitch (cmd 0x0A)

        float  _stopGain = 1f;   // anti-click ramp toward 0 on Trigger=0

        // ---- persistent effect state (commands that latch) ------------------
        bool   _fxReverse;       // cmd 0x05
        bool   _fxManualOffset;  // cmd 0x03 — explicit start-pos override
        double _fxOffsetFrames;
        bool   _fxManualPan;     // cmd 0x06 — 0..1 (0=L, 0.5=C, 1=R)
        float  _fxPan;
        bool   _fxManualPitch;   // cmd 0x0A — playback-rate multiplier
        double _fxPitchRate;

        // =====================================================================
        //  Command handler
        // =====================================================================

        // Applied once per buffer if a command arrived this tick. `arg` is the
        // most recent Argument value (sticky across ticks per genre semantics).
        void ApplyCommand(int cmd, int arg)
        {
            switch (cmd)
            {
                case 0x00:
                    // Manual rewind to start of buffer. Also revives buffers
                    // turned off by Trigger=0 (genre help text).
                    _playPos = 0;
                    if ((_state == State.Idle || _state == State.Stopping) && _bufFrames > 0)
                    {
                        _state    = State.Retriggering;
                        _stopGain = 1f;
                    }
                    break;

                case 0x03:
                    // Manual offset Tick = Argument/16. Sets the start position
                    // of subsequent retrigger iterations; latches until A0/Ax
                    // clears it.
                    {
                        int sptt = host?.MasterInfo.SamplesPerTick ?? 0;
                        double offFrames = (sptt * (double)arg) / 16.0;
                        _fxManualOffset = true;
                        _fxOffsetFrames = offFrames;
                        if (_bufFrames > 0)
                            _playPos = Math.Min(offFrames, _bufFrames - 1);
                    }
                    break;

                case 0x05:
                    // Reverse — no argument. Latching: subsequent iterations
                    // play backward through the buffer until A5/A0 clears it.
                    _fxReverse = true;
                    break;

                case 0x06:
                    // Manual pan. 0x80 ≈ centre per genre's "80 = Centre".
                    // Map 0..254 → 0..1 for the per-channel weighting below.
                    _fxManualPan = true;
                    _fxPan = arg / 254f;
                    break;

                case 0x0A:
                    // Manual pitch — linear playback-rate multiplier.
                    // 0x80 = 1× (unity); below = slower/lower, above = faster.
                    // Semitone form is genre's 0x0D, deferred to a later
                    // version since it needs a log-domain mapping.
                    _fxManualPitch = true;
                    _fxPitchRate   = arg <= 0 ? 0.01 : (arg / 128.0);
                    break;

                case 0xA0:
                    // Turns all persistent effects off.
                    _fxReverse      = false;
                    _fxManualOffset = false;
                    _fxOffsetFrames = 0;
                    _fxManualPan    = false;
                    _fxPan          = 0.5f;
                    _fxManualPitch  = false;
                    _fxPitchRate    = 1.0;
                    break;

                // ── Deferred to a future version. Documented here so adding
                // them later is just filling in the cases — the per-iteration
                // wrap-point in the playback loop already has the hook.
                //
                // case 0x01: per-retrigger vol delta (0x80 = no change)
                // case 0x02: per-retrigger length delta
                // case 0x04: per-retrigger offset delta
                // case 0x07: per-retrigger pan delta
                // case 0x08: random pan, arg = amount
                // case 0x09: random volume
                // case 0x0B: per-retrigger pitch delta
                // case 0x0C: random pitch, arg = amount
                // case 0x0D: manual pitch in semitones (0x80 = root)
                // case 0x0E: random retrigger length, arg = amount
                // case 0x0F: manual end-declicker, arg/16 = fraction of tick
                // case 0xA1..0xAF: per-effect turn-offs
                default:
                    // Unknown / not-yet-implemented — silently ignored.
                    // (No DCWriteLine: this is called from the audio thread.)
                    break;
            }
        }

        // =====================================================================
        //  Work — effect signature `bool Work(Sample[], Sample[], int, WorkModes)`
        // =====================================================================

        public bool Work(Sample[] output, Sample[] input, int numsamples, WorkModes mode)
        {
            // ----- drain pending events ---------------------------------------
            // Clear runs FIRST so that "Clear + Trigger + Effect" on one
            // pattern row resets, then the subsequent events take effect on
            // the freshly-cleared state (rather than being wiped by it).
            if (_pendingClear)
            {
                _pendingClear = false;
                ApplyClear();
            }

            if (_hasPendingCommand)
            {
                ApplyCommand(_pendingCommand, _lastArgument);
                _hasPendingCommand = false;
            }

            if (_pendingStop)
            {
                _pendingStop = false;
                if (_state == State.Capturing || _state == State.Retriggering)
                    BeginStopFade();
            }

            if (_pendingStart)
            {
                _pendingStart = false;
                int sptt = host?.MasterInfo.SamplesPerTick ?? 0;
                if (sptt > 0)
                {
                    _bufFrames        = ComputeRetrigFrames(sptt);
                    _captureRemaining = _bufFrames;
                    _captureWritePos  = 0;
                    _playPos          = _fxManualOffset
                                            ? Math.Min(_fxOffsetFrames, _bufFrames - 1)
                                            : 0;
                    _stopGain         = 1f;
                    _state            = State.Capturing;

                    if (BufferMode == 0)
                    {
                        // New: clear buffer up to new length to prevent
                        // remnants of an old longer chunk leaking into
                        // subsequent Add operations.
                        Array.Clear(_bufL, 0, _bufFrames);
                        Array.Clear(_bufR, 0, _bufFrames);
                    }
                    // BufferMode == 1 (Add): existing contents preserved; the
                    // capture loop below adds new input on top.
                }
            }

            // ----- per-buffer constants ---------------------------------------
            float  retrigGain  = RetriggerVol / 128f;        // 128 = unity
            float  dryGain     = DryVolume    / 128f;        // 0   = mute
            float  attackFrac  = Attack       / 254f;
            float  decayFrac   = Decay        / 254f;
            double playRate    = _fxManualPitch ? _fxPitchRate : 1.0;
            if (_fxReverse) playRate = -playRate;
            float  panL        = _fxManualPan ? (1f - _fxPan) * 2f : 1f;
            float  panR        = _fxManualPan ? _fxPan        * 2f : 1f;

            int    bufN          = _bufFrames;
            bool   nonZeroOutput = false;

            // ----- per-sample loop --------------------------------------------
            for (int i = 0; i < numsamples; i++)
            {
                float inL = input[i].L * SCALE;
                float inR = input[i].R * SCALE;

                // Dry contribution first; wet adds on top.
                float outL = inL * dryGain;
                float outR = inR * dryGain;

                switch (_state)
                {
                    case State.Capturing:
                        // Write to buffer (overwrite or add per BufferMode)
                        // and emit the just-captured frame through the wet
                        // chain so the capture period sounds the same as a
                        // subsequent loop iteration.
                        if (BufferMode == 1)
                        {
                            _bufL[_captureWritePos] += inL;
                            _bufR[_captureWritePos] += inR;
                        }
                        else
                        {
                            _bufL[_captureWritePos] = inL;
                            _bufR[_captureWritePos] = inR;
                        }
                        {
                            int   p   = _captureWritePos;
                            float env = EnvelopeAt(p, bufN, attackFrac, decayFrac);
                            float wL  = _bufL[p] * retrigGain * env;
                            float wR  = _bufR[p] * retrigGain * env;
                            outL += wL * panL;
                            outR += wR * panR;
                        }
                        _captureWritePos++;
                        _captureRemaining--;

                        if (_captureRemaining <= 0)
                        {
                            _state   = State.Retriggering;
                            _playPos = _fxReverse
                                          ? (bufN - 1)
                                          : (_fxManualOffset
                                                ? Math.Min(_fxOffsetFrames, bufN - 1)
                                                : 0);
                        }
                        break;

                    case State.Retriggering:
                    case State.Stopping:
                        if (bufN > 0)
                        {
                            // Linear interpolation — playPos may be fractional
                            // when manual pitch (0x0A) is non-unity.
                            int idx0 = (int)Math.Floor(_playPos);
                            int idx1 = idx0 + 1;
                            float frac = (float)(_playPos - idx0);

                            // Wrap both indices into [0, bufN).
                            if (idx0 < 0)     idx0 += bufN;
                            if (idx0 >= bufN) idx0 -= bufN;
                            if (idx1 < 0)     idx1 += bufN;
                            if (idx1 >= bufN) idx1 -= bufN;

                            float sL = _bufL[idx0] + frac * (_bufL[idx1] - _bufL[idx0]);
                            float sR = _bufR[idx0] + frac * (_bufR[idx1] - _bufR[idx0]);

                            int   envPos = (int)_playPos;
                            float env    = EnvelopeAt(envPos, bufN, attackFrac, decayFrac);
                            float gain   = retrigGain * env * _stopGain;

                            outL += sL * gain * panL;
                            outR += sR * gain * panR;

                            // Advance and wrap at period bounds.
                            _playPos += playRate;
                            if (playRate >= 0)
                            {
                                if (_playPos >= bufN)
                                {
                                    _playPos = _fxManualOffset
                                                   ? Math.Min(_fxOffsetFrames, bufN - 1)
                                                   : 0;
                                    // Per-retrigger commands (0x01/02/04/07/0B
                                    // and the random ones) would update the
                                    // current vol/len/offset/pan/pitch here.
                                }
                            }
                            else
                            {
                                if (_playPos < 0)
                                {
                                    _playPos = _fxManualOffset
                                                   ? Math.Min(_fxOffsetFrames, bufN - 1)
                                                   : (bufN - 1);
                                }
                            }
                        }

                        if (_state == State.Stopping)
                        {
                            _stopGain -= STOP_FADE_STEP;
                            if (_stopGain <= 0f)
                            {
                                _stopGain = 0f;
                                _state    = State.Idle;
                            }
                        }
                        break;

                    case State.Idle:
                    default:
                        // Wet contribution = 0; dry already applied above.
                        break;
                }

                output[i] = new Sample(outL * INV_SCALE, outR * INV_SCALE);
                if (outL != 0f || outR != 0f) nonZeroOutput = true;
            }

            return nonZeroOutput;
        }

        // =====================================================================
        //  DescribeValue — populates the second status-bar panel
        //
        //  Discovered by reflection in ManagedMachineHost.cs:255 (PedalTracker
        //  §7.4). ReBuzz calls this once per parameter-value display; returning
        //  null falls back to ParameterDecl.ValueDescriptions (or the raw int).
        //
        //  Primary purpose for ReTrig: show the effect-command names for the
        //  Effect Command parameter so the user sees "05 - Reverse" rather
        //  than just "5". While we're here, ReTrigLength gets genre's native
        //  "M Tick [N/16]" format and the gain-style params get %/dB readouts.
        //
        //  Commands not implemented in v1.0 are labelled with their planned
        //  name plus "(tbd)" so the display tells the user what they're
        //  selecting; the (tbd) marker comes off as each gets implemented.
        // =====================================================================
        public string DescribeValue(IParameter p, int value)
        {
            if (p == null) return null;
            switch (p.Name)
            {
                case "ReTrigLength":
                {
                    // Match genre's native "%d Tick [%d/16]" formatter.
                    // Value 0 wraps to 256 (= 16 ticks) per the help text.
                    int v = value <= 0 ? 256 : value;
                    return $"{v / 16} Tick [{v % 16}/16]";
                }
                case "Effect Command":
                    return EffectCommandName(value);
                case "Argument":
                    // Tracker-style hex display; the meaningful interpretation
                    // depends on which Effect Command is paired with it, which
                    // varies per pattern row. Keep it raw and let the user
                    // cross-reference with the README's command table.
                    return $"0x{value:X2}";
                case "Retrigger Vol":
                    return $"{value} ({100.0 * value / 128.0:F1}%)";
                case "Dry Volume":
                    if (value == 0) return "0 (-inf dB)";
                    return $"{value} ({20.0 * Math.Log10(value / 128.0):+0.0;-0.0;0.0} dB)";
                case "Attack":
                case "Decay":
                    if (value == 0) return "Off";
                    return $"{value} ({100.0 * value / 254.0:F1}%)";
            }
            return null;  // BufferMode and Trigger fall back to ValueDescriptions
        }

        // Human-readable label for each effect command code. Covers the full
        // genre vocabulary so users see the name even for not-yet-implemented
        // commands; "(tbd)" marks the ones that don't do anything in v1.0.
        // The Ax codes follow genre's convention "clear the effect of cmd 0x"
        // — A3 clears manual offset (cmd 03), AA clears manual pitch (0A), etc.
        static string EffectCommandName(int v) => v switch
        {
            0x00 => "00 - Rewind to start",
            0x01 => "01 - Vol +/- per retrig (tbd)",
            0x02 => "02 - Length +/- per retrig (tbd)",
            0x03 => "03 - Manual offset",
            0x04 => "04 - Offset +/- per retrig (tbd)",
            0x05 => "05 - Reverse",
            0x06 => "06 - Manual pan",
            0x07 => "07 - Pan +/- per retrig (tbd)",
            0x08 => "08 - Random pan (tbd)",
            0x09 => "09 - Random volume (tbd)",
            0x0A => "0A - Manual pitch (linear)",
            0x0B => "0B - Pitch +/- per retrig (tbd)",
            0x0C => "0C - Random pitch (tbd)",
            0x0D => "0D - Manual pitch (semitones) (tbd)",
            0x0E => "0E - Random length (tbd)",
            0x0F => "0F - End declicker (tbd)",
            0xA0 => "A0 - Clear all FX",
            0xA1 => "A1 - Clear vol +/- (tbd)",
            0xA2 => "A2 - Clear length +/- (tbd)",
            0xA3 => "A3 - Clear manual offset (tbd)",
            0xA4 => "A4 - Clear offset +/- (tbd)",
            0xA5 => "A5 - Clear reverse (tbd)",
            0xA6 => "A6 - Clear manual pan (tbd)",
            0xA7 => "A7 - Clear pan +/- (tbd)",
            0xA8 => "A8 - Clear random pan (tbd)",
            0xA9 => "A9 - Clear random vol (tbd)",
            0xAA => "AA - Clear manual pitch (tbd)",
            0xAB => "AB - Clear pitch +/- (tbd)",
            0xAC => "AC - Clear random pitch (tbd)",
            0xAD => "AD - Clear semi pitch (tbd)",
            0xAE => "AE - Clear random length (tbd)",
            0xAF => "AF - Clear end declicker (tbd)",
            _    => $"0x{v:X2}"
        };

        // =====================================================================
        //  Helpers
        // =====================================================================

        // Convert ReTrigLength (1/16ths-of-tick, with 0 wrapping to 256) into
        // a frame count for the current SamplesPerTick. Clamped to the buffer
        // capacity so a wildly long tick (very slow tempo) doesn't overrun.
        int ComputeRetrigFrames(int sptt)
        {
            int len = ReTrigLength <= 0 ? 256 : ReTrigLength;
            long frames = (long)sptt * len / 16;
            if (frames < 1) frames = 1;
            if (frames > MAX_BUFFER_FRAMES) frames = MAX_BUFFER_FRAMES;
            return (int)frames;
        }

        void BeginStopFade()
        {
            _state    = State.Stopping;
            _stopGain = 1f;
        }

        // Master reset — wipes everything that could carry over from a prior
        // capture / retrigger / FX session and returns the machine to its
        // post-construction state. Called when Clear=1 is written.
        //
        // What gets reset:
        //   - State machine → Idle
        //   - Capture buffer zeroed (both channels, full capacity — important
        //     because a future Trigger=1 with BufferMode=Add would otherwise
        //     mix new input into stale samples beyond the current _bufFrames)
        //   - All capture/playback indices to 0
        //   - All persistent FX flags (reverse, manual offset, pan, pitch)
        //   - Stop-fade gain to 1 (ready for a fresh state)
        //   - Trigger backing field to 0 (so the rack reflects the new Idle
        //     state; written directly to _trigger to avoid re-firing the
        //     Trigger property setter, which would just raise _pendingStop
        //     redundantly)
        //   - Clear backing field to 0 (auto-revert; see param comment)
        //
        // What is NOT reset:
        //   - User-set parameter values: ReTrigLength, Retrigger Vol,
        //     BufferMode, Attack, Decay, Dry Volume. These are settings, not
        //     state — reverting them would undo the user's configuration.
        //   - Effect Command / Argument backing fields. They hold the last
        //     value written and have no ongoing effect; clearing them would
        //     make the rack misleadingly show "0" instead of what the user
        //     last typed.
        void ApplyClear()
        {
            _state            = State.Idle;
            _bufFrames        = 0;
            _captureRemaining = 0;
            _captureWritePos  = 0;
            _playPos          = 0;
            _stopGain         = 1f;

            Array.Clear(_bufL, 0, _bufL.Length);
            Array.Clear(_bufR, 0, _bufR.Length);

            _fxReverse      = false;
            _fxManualOffset = false;
            _fxOffsetFrames = 0;
            _fxManualPan    = false;
            _fxPan          = 0.5f;
            _fxManualPitch  = false;
            _fxPitchRate    = 1.0;

            _trigger = 0;
            _clear   = 0;
        }

        // Linear attack & decay segments scoped to one retrigger period.
        // attackFrac / decayFrac in [0,1] express segment length as fraction
        // of the period. Returns a [0,1] multiplier. If the two segments
        // would overlap (attack + decay > 1), the decay wins for any sample
        // that's in both ranges — this is consistent with genre's apparent
        // behaviour (sharp tail wins over slow head).
        static float EnvelopeAt(int posInPeriod, int periodLen,
                                float attackFrac, float decayFrac)
        {
            if (periodLen <= 0) return 1f;
            if (posInPeriod < 0) posInPeriod = 0;
            if (posInPeriod >= periodLen) posInPeriod = periodLen - 1;

            float gain = 1f;

            if (attackFrac > 0f)
            {
                int attackLen = (int)(attackFrac * periodLen);
                if (attackLen > 0 && posInPeriod < attackLen)
                    gain *= (float)posInPeriod / attackLen;
            }
            if (decayFrac > 0f)
            {
                int decayLen   = (int)(decayFrac * periodLen);
                int decayStart = periodLen - decayLen;
                if (decayLen > 0 && posInPeriod >= decayStart)
                {
                    int posInDecay = posInPeriod - decayStart;
                    gain *= 1f - ((float)posInDecay / decayLen);
                }
            }
            return gain;
        }
    }
}
