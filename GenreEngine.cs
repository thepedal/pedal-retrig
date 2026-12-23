// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 thepedal
// Behaviour after Intoxicat GenRe by Karl Nilsson (2005-2006); none of its source was used.
//
// =============================================================================
//  GenreEngine — the retrigger DSP of Pedal ReTrig v2, free of any ReBuzz types
//  so it can be tested headless.
//
//  Behaviour follows Intoxicat GenRe v1.0 (Karl Nilsson, 2006) as recovered from
//  the original binary (project note `claude/Buzz_Genre_Spec_FromBinary.md`).
//  Comments of the form [0x8c] name the field in the original C++ object, so
//  any line can be re-checked against the disassembly.
//
//  Deliberate differences from the original (all listed in the README):
//    * 10 s buffer at the current sample rate (original: 441 000 frames fixed).
//    * Trigger=0 fades the wet signal out over ~256 samples (original: hard cut).
//    * Ax "turn off" commands return manual/random settings to neutral
//      (original left the last value in force); A0 also resets random volume.
//    * Pan starts centred (original initialised it to 0x50, off-centre).
//    * 0F with argument 0 cuts at the end of the tick instead of producing inf.
//    * Optional "First Pass = Play" (default Silent = original behaviour).
//    * Reads past the end of the buffer return silence instead of overrunning.
// =============================================================================

using System;

namespace PedalReTrig
{
    public sealed class GenreEngine
    {
        public const int MaxSampleRate = 96000;
        public const int BufferSeconds = 10;
        const float StopFadeStep = 1f / 256f;

        // Interleaved stereo capture buffer [0x50]. Allocated once.
        readonly float[] _buf;
        readonly int _allocFrames;
        int _capFrames;                 // [0x54] usable frames for the current rate

        public GenreEngine(int maxFrames = MaxSampleRate * BufferSeconds)
        {
            _allocFrames = maxFrames;
            _buf = new float[maxFrames * 2];
            _capFrames = Math.Min(44100 * BufferSeconds, maxFrames);
            Reset();
        }

        // ---- parameter-derived state ---------------------------------------
        int    _lenRaw = 32;            // [0x5c] 1..256 (0 already mapped to 256)
        bool   _lenPending;             // [0xb5]
        int    _volRaw = 128;           // [0x64]
        int    _bufferMode;             // [0xb0] 0 New, 1 Add
        float  _atkFrac, _decFrac;      // [0x9c] [0xa0]
        float  _dry;                    // [0xc8]
        public bool FirstPassPlays;     // v2 option; false = original

        // ---- run state -------------------------------------------------------
        bool   _active;                 // [0x58]
        bool   _recording;              // [0x59]
        bool   _mute;                   // [0x90] wet silent until next cycle
        bool   _reverse;                // [0xb4]
        int    _len;                    // [0x7c] retrigger length in samples
        float  _vol;                    // [0x8c]
        int    _writePos;               // [0xbc]
        float  _phase;                  // [0xc0] read phase (float, as original)
        int    _count;                  // [0xc4] samples into the cycle
        int    _offset;                 // [0xe0] cmd 03
        int    _offsStep;               // [0xe4] cmd 04 accumulator
        float  _pitchMan, _pitchRand;   // [0xd0] [0xd4]
        float  _randLen, _randVol;      // [0xd8] [0xdc]
        int    _pan;                    // [0xac] 0..255, 128 centre
        int    _panBase;                // [0x13c]
        float  _attnR, _attnL;          // [0xa4] [0xa8]
        bool   _stopping;
        float  _stopGain = 1f;

        // envelope object [0x30]
        int _envLen, _envAtk, _envDec, _envDecStart, _envPos;

        // manual end declicker (cmd 0F)
        bool _declickOn;                // [0x1a4]
        int  _declickLen, _declickCnt;  // [0xe8] [0xec]

        // ---- command slots (flag + values), original table at 0xf0 + 12*cmd ----
        readonly bool[] _on = new bool[16];
        float _f01, _f02;               // vol / len multipliers per retrigger
        int   _off03;                   // offset in samples
        int   _step04;                  // offset step in samples
        int   _panStep07;               // [0x148]
        int   _amt08;
        float _amt09, _amt0C, _amt0E;
        int   _arg0A, _arg0B, _arg0D;

        uint _rng = 1;                  // MSVCRT rand(), seed 1

        // =====================================================================
        //  Public state for tests / UI
        // =====================================================================
        public bool Active => _active;
        public bool Recording => _recording;
        public bool Muted => _mute;
        public bool Reverse => _reverse;
        public int  Length => _len;
        public float Volume => _vol;
        public float RandomVolume => _randVol;
        public float PitchRate => _pitchMan * _pitchRand;
        public int Offset => _offset;
        public int OffsetStep => _offsStep;
        public int Pan => _pan;
        public int CapacityFrames => _capFrames;
        public float DryGain => _dry;

        // =====================================================================
        //  Parameter handlers — call in GenRe's Tick order (index order).
        // =====================================================================

        public void SetLength(int raw)                  // param 0
        {
            _lenRaw = raw == 0 ? 256 : raw;
            _lenPending = true;
        }

        public void SetTrigger(int value, int samplesPerTick, int sampleRate)   // param 1
        {
            if (value == 1)
            {
                _capFrames = Math.Clamp(sampleRate * BufferSeconds, 1, _allocFrames);
                _len = LenFromRaw(samplesPerTick);
                _lenPending = false;
                _active = true;
                _recording = true;
                _mute = !FirstPassPlays;
                _vol = _volRaw / 128f;
                _phase = 0; _count = 0; _writePos = 0;
                _stopping = false; _stopGain = 1f;
                StartEnvelope(_len);
            }
            else
            {
                _recording = false;
                if (_active) { _stopping = true; }   // v2: fade instead of hard cut
            }
        }

        public void SetRetriggerVol(int raw)            // param 2
        {
            _volRaw = raw;
            _vol = raw / 128f;
        }

        public void SetBufferMode(int mode)             // param 3
        {
            _bufferMode = mode;
            _mute = true;                               // original quirk: wet off until next cycle
        }

        public void SetAttack(int raw) => _atkFrac = raw / 254f;   // param 6
        public void SetDecay(int raw)  => _decFrac = raw / 254f;   // param 7

        public void SetDry(int raw) => _dry = DryGainFromRaw(raw); // param 8

        public static float DryGainFromRaw(int raw)
            => raw <= 0 ? 0f : (float)(3.174799919128418 * Math.Pow(raw / 200.0, 3.5));

        /// <summary>Effect Command (param 4) with this row's Argument (param 5, or 0 if absent).</summary>
        public void Command(int cmd, int arg, int samplesPerTick)
        {
            if (cmd <= 0x0F)
            {
                switch (cmd)
                {
                    case 0x00:
                        _active = true; _recording = false;
                        _phase = 0; _count = 0;
                        _stopping = false; _stopGain = 1f;
                        return;
                    case 0x01: _on[1] = true; _f01 = arg / 128f; return;
                    case 0x02: _on[2] = true; _f02 = arg / 128f; return;
                    case 0x03: _on[3] = true; _off03 = (int)(arg * 0.0625f) * samplesPerTick; return;
                    case 0x04: _on[4] = true; _step04 = (int)(arg * (double)(1f / 256f) * _len); return;
                    case 0x05:
                        if (!_on[5]) { _on[5] = true; _on[3] = false; _off03 = 0; }
                        else _on[5] = false;
                        return;
                    case 0x06: _on[6] = true; _pan = arg; _panBase = arg; return;
                    case 0x07: _on[7] = true; _panStep07 = arg - 128; return;
                    case 0x08: _on[8] = true; _amt08 = arg; return;
                    case 0x09: _on[9] = true; _amt09 = arg; return;
                    case 0x0A: _on[10] = true; _arg0A = arg; return;
                    case 0x0B: _on[11] = true; _on[10] = false; _arg0B = arg; return;
                    case 0x0C: _on[12] = true; _amt0C = arg; return;
                    case 0x0D: _on[13] = true; _arg0D = arg == 0 ? 128 : arg; return;
                    case 0x0E: _on[14] = true; _amt0E = arg; return;
                    case 0x0F:
                        _on[15] = true; _declickOn = true;
                        _declickLen = (int)(samplesPerTick * (arg * (double)(1f / 128f)));
                        _declickCnt = 0;
                        return;
                }
            }
            else if (cmd == 0xA0)
            {
                AllEffectsOff();
            }
            else if (cmd > 0xA0 && cmd <= 0xAF)
            {
                EffectOff(cmd - 0xA0);
            }
            // anything else (incl. 254 = No Cmd) is ignored
        }

        void AllEffectsOff()
        {
            for (int i = 0; i < 16; i++) EffectOff(i, neutral: false);
            _reverse = false;
            _offsStep = 0; _offset = 0;
            _attnL = _attnR = 0;
            _panBase = 128; _pan = 128;
            _pitchMan = _pitchRand = _randLen = 1f;
            _randVol = 1f;                              // v2 fix (original left it)
            _declickOn = false;
        }

        void EffectOff(int n, bool neutral = true)
        {
            _on[n] = false;
            switch (n)
            {
                case 1: _f01 = 0; break;                // ramps freeze where they are
                case 2: _f02 = 0; break;
                case 3: _off03 = 0; if (neutral) _offset = 0; break;
                case 4: _step04 = 0; break;
                case 6: if (neutral) { _pan = 128; _panBase = 128; _attnL = _attnR = 0; } break;
                case 7: _panStep07 = 0; break;
                case 8: _amt08 = 0; if (neutral) { _pan = _panBase; ApplyPan(); } break;
                case 9: _amt09 = 0; if (neutral) _randVol = 1f; break;
                case 10: _arg0A = 0; if (neutral) _pitchMan = 1f; break;
                case 11: _arg0B = 0; break;
                case 12: _amt0C = 0; if (neutral) _pitchRand = 1f; break;
                case 13: _arg0D = 0; if (neutral) _pitchMan = 1f; break;
                case 14: _amt0E = 0; if (neutral) _randLen = 1f; break;
                case 15: _declickOn = false; break;
            }
        }

        /// <summary>v2 "Clear": everything back to power-on, buffer zeroed. Parameter settings are kept.</summary>
        public void Clear()
        {
            Reset();
            Array.Clear(_buf, 0, _buf.Length);
        }

        void Reset()
        {
            _active = _recording = _mute = _reverse = _stopping = false;
            _stopGain = 1f;
            _vol = _volRaw / 128f;
            _writePos = 0; _phase = 0; _count = 0;
            _offset = _offsStep = 0;
            _pitchMan = _pitchRand = _randLen = _randVol = 1f;
            _pan = 128; _panBase = 128; _attnL = _attnR = 0;
            _declickOn = false; _declickLen = _declickCnt = 0;
            for (int i = 0; i < 16; i++) EffectOff(i, neutral: false);
            _len = 0;
            _envLen = _envAtk = _envDec = _envDecStart = _envPos = 0;
        }

        // =====================================================================
        //  Helpers
        // =====================================================================

        int LenFromRaw(int samplesPerTick) => (int)(_lenRaw * 0.0625 * samplesPerTick);

        void StartEnvelope(int length)                   // 0x10001d80
        {
            _envLen = length;
            _envAtk = (int)(length * (double)_atkFrac);   // x87 at 53-bit precision
            _envDec = (int)(length * (double)_decFrac);
            _envDecStart = length - _envDec;
            _envPos = 0;
        }

        float EnvelopeNext()                             // 0x10001dc0 + Work
        {
            int p = _envPos;
            float g = 1f;
            if (p <= _envAtk && _envAtk > 0) g = (1f / _envAtk) * p;
            if (p > _envDecStart && _envDec > 0) g *= (1f / _envDec) * (_envDecStart - p + _envDec);
            _envPos = p + 1;
            return g;
        }

        double Rand01()                                  // MSVCRT rand() * (float)(1/32767)
        {
            _rng = _rng * 214013u + 2531011u;
            return ((_rng >> 16) & 0x7FFF) * (double)(1f / 32767f);
        }

        float RandFactor(float amount)                   // 1 + r*k - k/2, k = amount/256
        {
            float k = amount * (1f / 256f);
            return (float)(Rand01() * k - k * 0.5 + 1.0);
        }

        void ApplyPan()
        {
            if (_pan > 128) { _attnR = 0; _attnL = (_pan - 128f) * (1f / 128f); }
            else            { _attnL = 0; _attnR = 1f - _pan * (1f / 128f); }
        }

        void ClampPan() { if (_pan > 255) _pan = 255; if (_pan < 0) _pan = 0; }

        /// <summary>0x10001610 — runs at the start of every retrigger cycle.</summary>
        void PerRetrigger()
        {
            if (_on[1] && _f01 != 0f) _vol *= _f01;
            if (_on[2] && _f02 != 0f) _len = (int)(_len * (double)_f02);
            if (_on[3])
            {
                _offset = _off03;
                if ((_offset & 1) != 0) _offset++;
                if (_offset > _len) { _offset = 0; _on[3] = false; }
            }
            if (_on[4])
            {
                _offsStep += _step04;
                if (_offsStep > _len) _offsStep = 0;
            }
            else _offsStep = 0;
            if (_on[5]) { _on[3] = false; _reverse = true; } else _reverse = false;
            if (_on[6]) ApplyPan();
            if (_on[7]) { _pan += _panStep07; ClampPan(); ApplyPan(); }
            if (_on[8])
            {
                _pan = _panBase;
                int amt = _amt08;
                _pan += (int)(Rand01() * amt - amt / 2) + _panStep07;
                ClampPan(); ApplyPan();
            }
            if (_on[9]) _randVol = RandFactor(_amt09);
            if (_on[10]) _pitchMan = (_arg0A == 0 ? 128 : _arg0A) * (1f / 128f);
            if (_on[11]) { _on[10] = false; _pitchMan = _arg0B * _pitchMan * (1f / 128f); }
            if (_on[12]) _pitchRand = RandFactor(_amt0C);
            if (_on[13]) _pitchMan = (float)Math.Pow(2.0, (_arg0D - 128) * (double)(1f / 12f));
            if (_on[14]) _randLen = RandFactor(_amt0E);
        }

        // =====================================================================
        //  Process — 0x10001e20. Buffers are in/out L/R in any consistent scale.
        //  Returns true if any output sample is non-zero.
        // =====================================================================
        public bool Process(float[] inL, float[] inR, float[] outL, float[] outR,
                            int n, bool haveInput, int samplesPerTick, int sampleRate)
        {
            bool audible = false;
            float dry = _dry;

            if (!_active)
            {
                for (int i = 0; i < n; i++)
                {
                    float l = haveInput ? inL[i] * dry : 0f;
                    float r = haveInput ? inR[i] * dry : 0f;
                    outL[i] = l; outR[i] = r;
                    if (l != 0f || r != 0f) audible = true;
                }
                return audible;
            }

            float[] buf = _buf;
            int cap = _capFrames;

            for (int i = 0; i < n; i++)
            {
                float xL = haveInput ? inL[i] : 0f;
                float xR = haveInput ? inR[i] : 0f;

                // ---- record ------------------------------------------------------
                if (_recording)
                {
                    int w = _writePos * 2;
                    if (_bufferMode == 1) { buf[w] += xL; buf[w + 1] += xR; }
                    else                  { buf[w]  = xL; buf[w + 1]  = xR; }
                }

                // ---- read ----------------------------------------------------------
                // original: ((offs*d0)*d4)+phase evaluated at double precision
                double pos = (double)(_offsStep + _offset) * _pitchMan * _pitchRand + _phase;
                float sL = 0f, sR = 0f;
                if (!_mute && pos >= 0f)
                {
                    int i0 = (int)pos;
                    if (i0 < cap)
                    {
                        float frac = (float)(pos - i0);
                        int a = i0 * 2;
                        int b = (i0 + 1 < cap) ? a + 2 : 0;
                        sL = buf[a] + (buf[b] - buf[a]) * frac;
                        sR = buf[a + 1] + (buf[b + 1] - buf[a + 1]) * frac;
                    }
                }

                float g = _randVol * _vol * EnvelopeNext();
                float wL = sL * g, wR = sR * g;

                if (_declickOn)
                {
                    _declickCnt++;
                    int spt = samplesPerTick;
                    if (_declickCnt > spt - _declickLen)
                    {
                        // original goes one sample negative at cnt = spt+1; kept. len 0 (orig: inf) → cut
                        float ramp = _declickLen > 0 ? (float)((spt - _declickCnt) * (1.0 / _declickLen)) : 0f;
                        wL *= ramp; wR *= ramp;
                    }
                    if (_declickCnt > spt) { _declickOn = false; _on[15] = false; _declickCnt = 0; }
                }

                if (_stopping)
                {
                    wL *= _stopGain; wR *= _stopGain;
                    _stopGain -= StopFadeStep;
                }

                float oL = wL * (1f - _attnL) + xL * dry;
                float oR = wR * (1f - _attnR) + xR * dry;
                outL[i] = oL; outR[i] = oR;
                if (oL != 0f || oR != 0f) audible = true;

                // ---- advance ---------------------------------------------------------
                if (++_writePos >= cap) { _recording = false; _writePos = 0; }

                if (_reverse)
                {
                    _phase = (float)(_phase - (double)_pitchRand * _pitchMan);
                    _count--;
                    if (_phase < 0f)
                    {
                        if (_lenPending) { _len = LenFromRaw(samplesPerTick); _lenPending = false; }
                        double start = _len * (double)_randLen;
                        _phase = (float)start;
                        _count = (int)start;
                        _mute = false;
                        StartEnvelope(_count - _offset);
                        PerRetrigger();
                    }
                }
                else
                {
                    _phase = (float)(_phase + (double)_pitchRand * _pitchMan);
                    _count++;
                    if (_count > (int)(_len * (double)_randLen))
                    {
                        if (_lenPending) { _len = LenFromRaw(samplesPerTick); _lenPending = false; }
                        _phase = 0f; _count = 0;
                        _mute = false;
                        PerRetrigger();
                        StartEnvelope((int)(_len * (double)_randLen));
                    }
                }

                if ((double)(_offsStep + _offset) + _phase > cap) _mute = true;

                if (_stopping && _stopGain <= 0f)
                {
                    _active = false; _stopping = false; _stopGain = 1f;
                    // remaining samples of this block: dry only
                    for (int j = i + 1; j < n; j++)
                    {
                        float l = haveInput ? inL[j] * dry : 0f;
                        float r = haveInput ? inR[j] * dry : 0f;
                        outL[j] = l; outR[j] = r;
                        if (l != 0f || r != 0f) audible = true;
                    }
                    return audible;
                }
            }
            return audible;
        }
    }
}
