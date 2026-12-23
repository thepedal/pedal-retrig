// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 thepedal
// Behaviour after Intoxicat GenRe by Karl Nilsson (2005-2006); none of its source was used.
//
// =============================================================================
//  Pedal ReTrig v2.0 — managed ReBuzz port of Intoxicat GenRe
//  (General Retrigger Machine, Karl Nilsson, Buzz, 2006).
//
//  v2.0 is a rebuild from the original binary rather than its help text: the
//  DSP lives in GenreEngine.cs and follows GenRe's actual code (project note
//  `claude/Buzz_Genre_Spec_FromBinary.md`). Parameters 0–8 match GenRe's
//  names, ranges, defaults and order, so GenRe presets and pattern data carry
//  over unchanged. Parameters 9–10 are Pedal ReTrig additions, appended.
//
//     0  ReTrigLength   0..254  def 32   16ths of a tick; 0 = 256 (16 ticks)
//     1  Trigger        0/1     —        stateless (pattern only, like GenRe)
//     2  Retrigger Vol  0..254  def 128  v/128
//     3  BufferMode     0/1     def 0    New / Add
//     4  Effect Command 0..254  def 254  254 = No Cmd
//     5  Argument       0..254  def 0    used only on the row it appears on
//     6  Attack         0..254  def 0    fraction of the retrigger length
//     7  Decay          0..254  def 0    fraction of the retrigger length
//     8  Dry Volume     0..200  def 0    3.1748·(v/200)^3.5 — ≈0 dB at 144
//     9  Clear          0/1     def 0    v2 addition: reset all runtime state
//    10  First Pass     0/1     def 0    v2 addition: Silent (GenRe) / Play
//
//  Host notes (see project notes):
//   * Setters arrive in ConcurrentDictionary order, not index order
//     (ManagedMachineHost.Tick). They only queue; Work() applies the queue in
//     GenRe's Tick order so a row's Argument is always known to its Command.
//   * Returning false from an effect's Work passes the INPUT downstream
//     (PedalMasterN §1). We return false only when input and output are both
//     silent.
//   * Sample scale is ±32768 (PedalComp §1); the engine is linear, so it runs
//     in that scale directly.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Windows;
using Buzz.MachineInterface;
using BuzzGUI.Common;
using BuzzGUI.Interfaces;

namespace PedalReTrig
{
    [MachineDecl(Name = "Pedal ReTrig",
                 ShortName = "ReTrig",
                 Author = "thepedal (port of Intoxicat GenRe by Karl Nilsson)",
                 MaxTracks = 0)]
    public class PedalReTrigMachine : IBuzzMachine
    {
        public const string Version = "2.0.1";

        // Right-click menu
        public IEnumerable<IMenuItem> Commands
        {
            get
            {
                yield return new MenuItemVM()
                {
                    Text = "About...",
                    Command = new SimpleCommand()
                    {
                        CanExecuteDelegate = p => true,
                        ExecuteDelegate = p => MessageBox.Show(
                            "Pedal ReTrig   v" + Version + "\n\n" +
                            "Captures audio on a trigger and repeats it, with\n" +
                            "tracker-style commands to bend each repeat.\n\n" +
                            "A port of Intoxicat GenRe, an original Buzz machine\n" +
                            "by Karl Nilsson (2005-2006). The design is his.\n\n" +
                            "Author of this port: thepedal\n" +
                            "github.com/thepedal/pedal-retrig\n" +
                            "GNU General Public License v3.0 or later",
                            "About Pedal ReTrig")
                    }
                };
            }
        }

        readonly IBuzzMachineHost host;
        readonly GenreEngine _engine = new GenreEngine();

        float[] _inL = new float[256], _inR = new float[256];
        float[] _outL = new float[256], _outR = new float[256];

        public PedalReTrigMachine(IBuzzMachineHost host) { this.host = host; }

        // =====================================================================
        //  Pending events. Setters only record; Work() applies them in order.
        // =====================================================================
        bool _hasLen, _hasTrig, _hasVol, _hasMode, _hasCmd, _hasArg,
             _hasAtk, _hasDec, _hasDry, _hasClear, _hasFirst;
        int  _evLen, _evTrig, _evVol, _evMode, _evCmd, _evArg,
             _evAtk, _evDec, _evDry, _evFirst;

        // =====================================================================
        //  Parameters 0–8: GenRe, same order / ranges / defaults
        // =====================================================================

        int _retrigLength = 32;
        [ParameterDecl(Name = "ReTrigLength", MinValue = 0, MaxValue = 254, DefValue = 32,
                       Description = "ReTrigger Length in 16ths of a tick (0 = 256 = 16 ticks)")]
        public int ReTrigLength
        {
            get => _retrigLength;
            set { _retrigLength = value; _evLen = value; _hasLen = true; }
        }

        int _trigger;
        [ParameterDecl(Name = "Trigger", MinValue = 0, MaxValue = 1, DefValue = 0, IsStateless = true,
                       ValueDescriptions = new[] { "Off", "On" },
                       Description = "Trigger new Retrigger (1) or stop (0). Pattern column only.")]
        public int Trigger
        {
            get => _trigger;
            set { _trigger = value; _evTrig = value; _hasTrig = true; }
        }

        int _retrigVol = 128;
        [ParameterDecl(Name = "Retrigger Vol", MinValue = 0, MaxValue = 254, DefValue = 128,
                       Description = "Initial Volume of Retrigger (128 = 100%)")]
        public int RetriggerVol
        {
            get => _retrigVol;
            set { _retrigVol = value; _evVol = value; _hasVol = true; }
        }

        int _bufferMode;
        [ParameterDecl(Name = "BufferMode", MinValue = 0, MaxValue = 1, DefValue = 0,
                       ValueDescriptions = new[] { "New", "Add" },
                       Description = "Buffer Mode, Overwrite or Add")]
        public int BufferMode
        {
            get => _bufferMode;
            set { _bufferMode = value; _evMode = value; _hasMode = true; }
        }

        int _effectCommand = 254;
        [ParameterDecl(Name = "Effect Command", MinValue = 0, MaxValue = 254, DefValue = 254,
                       Description = "Retrigger Effect Command (254 = none). See README.")]
        public int EffectCommand
        {
            get => _effectCommand;
            set { _effectCommand = value; _evCmd = value; _hasCmd = true; }
        }

        int _argument;
        [ParameterDecl(Name = "Argument", MinValue = 0, MaxValue = 254, DefValue = 0,
                       Description = "retrigger Argument — read only on the row with the command (absent = 0)")]
        public int Argument
        {
            get => _argument;
            set { _argument = value; _evArg = value; _hasArg = true; }
        }

        int _attack;
        [ParameterDecl(Name = "Attack", MinValue = 0, MaxValue = 254, DefValue = 0,
                       Description = "retrigger Attack (fraction of the retrigger length)")]
        public int Attack
        {
            get => _attack;
            set { _attack = value; _evAtk = value; _hasAtk = true; }
        }

        int _decay;
        [ParameterDecl(Name = "Decay", MinValue = 0, MaxValue = 254, DefValue = 0,
                       Description = "retrigger Decay (fraction of the retrigger length)")]
        public int Decay
        {
            get => _decay;
            set { _decay = value; _evDec = value; _hasDec = true; }
        }

        int _dryVolume;
        [ParameterDecl(Name = "Dry Volume", MinValue = 0, MaxValue = 200, DefValue = 0,
                       Description = "Dry Volume (0 = -inf, ~144 = 0 dB, 200 = +10 dB)")]
        public int DryVolume
        {
            get => _dryVolume;
            set { _dryVolume = value; _evDry = value; _hasDry = true; }
        }

        // =====================================================================
        //  Parameters 9–10: Pedal ReTrig additions (append only)
        // =====================================================================

        int _clear;
        [ParameterDecl(Name = "Clear", MinValue = 0, MaxValue = 1, DefValue = 0,
                       ValueDescriptions = new[] { "off", "Clear" },
                       Description = "1 = reset: stop, wipe the buffer, all effects off. Settings are kept.")]
        public int Clear
        {
            get => _clear;
            set { _clear = value; if (value == 1) _hasClear = true; }
        }

        int _firstPass;
        [ParameterDecl(Name = "First Pass", MinValue = 0, MaxValue = 1, DefValue = 0,
                       ValueDescriptions = new[] { "Silent", "Play" },
                       Description = "First cycle after Trigger: Silent (GenRe) or Play the audio being captured")]
        public int FirstPass
        {
            get => _firstPass;
            set { _firstPass = value; _evFirst = value; _hasFirst = true; }
        }

        // =====================================================================
        //  Event drain — GenRe's Tick order
        // =====================================================================
        void ApplyEvents(int spt, int sr)
        {
            if (_hasClear) { _hasClear = false; _engine.Clear(); _clear = 0; }
            if (_hasFirst) { _hasFirst = false; _engine.FirstPassPlays = _evFirst == 1; }
            if (_hasLen)   { _hasLen = false; _engine.SetLength(_evLen); }
            if (_hasTrig)  { _hasTrig = false; _engine.SetTrigger(_evTrig, spt, sr); }
            if (_hasVol)   { _hasVol = false; _engine.SetRetriggerVol(_evVol); }
            if (_hasMode)  { _hasMode = false; _engine.SetBufferMode(_evMode); }
            if (_hasCmd)
            {
                _hasCmd = false;
                _engine.Command(_evCmd, _hasArg ? _evArg : 0, spt);
            }
            _hasArg = false;
            if (_hasAtk)   { _hasAtk = false; _engine.SetAttack(_evAtk); }
            if (_hasDec)   { _hasDec = false; _engine.SetDecay(_evDec); }
            if (_hasDry)   { _hasDry = false; _engine.SetDry(_evDry); }
        }

        // =====================================================================
        //  Work
        // =====================================================================
        public bool Work(Sample[] output, Sample[] input, int n, WorkModes mode)
        {
            var mi = host?.MasterInfo;
            int spt = mi != null && mi.SamplesPerTick > 0 ? mi.SamplesPerTick : 5512;
            int sr  = mi != null && mi.SamplesPerSec  > 0 ? mi.SamplesPerSec  : 44100;

            ApplyEvents(spt, sr);

            if (_inL.Length < n)
            {
                _inL = new float[n]; _inR = new float[n];
                _outL = new float[n]; _outR = new float[n];
            }

            bool haveInput = (mode & WorkModes.WM_READ) != 0 && input != null;
            bool inputAudible = false;
            if (haveInput)
            {
                for (int i = 0; i < n; i++)
                {
                    float l = input[i].L, r = input[i].R;
                    _inL[i] = l; _inR[i] = r;
                    if (l != 0f || r != 0f) inputAudible = true;
                }
            }

            bool audible = _engine.Process(_inL, _inR, _outL, _outR, n, haveInput, spt, sr);

            if ((mode & WorkModes.WM_WRITE) == 0) return false;
            for (int i = 0; i < n; i++) output[i] = new Sample(_outL[i], _outR[i]);

            // false would pass the input downstream — only safe if it is silent too
            return audible || inputAudible || !haveInput;
        }

        // =====================================================================
        //  Value descriptions — GenRe's own formats
        // =====================================================================
        public string DescribeValue(IParameter p, int value)
        {
            if (p == null) return null;
            switch (p.Name)
            {
                case "ReTrigLength":
                {
                    int v = value == 0 ? 256 : value;
                    return $"{v / 16} Tick [{v % 16}/16]";
                }
                case "Trigger":       return value == 1 ? "1 [On]" : "0 [Off]";
                case "Retrigger Vol": return $"{value} [{value * 100.0 / 128.0:F1}%]";
                case "BufferMode":    return value == 1 ? "1 [Add]" : "0 [New]";
                case "Effect Command": return CommandName(value);
                case "Argument":      return $"{value} [{value:X2}]";
                case "Attack":
                case "Decay":         return $"{value} [{value * 100.0 / 254.0:F1}%]";
                case "Dry Volume":
                {
                    float g = GenreEngine.DryGainFromRaw(value);
                    return g <= 0f ? "-inf dB" : $"{20.0 * Math.Log10(g):F1} dB";
                }
            }
            return null;
        }

        static string CommandName(int v)
        {
            string name = v switch
            {
                0x00 => "<- Buffer",
                0x01 => "*Vol/Rtrg",
                0x02 => "*Len/Rtrg",
                0x03 => "Offset T/16",
                0x04 => "*Offs/Rtrg",
                0x05 => "Reverse",
                0x06 => "ManualPan",
                0x07 => "*Pan/Rtrg",
                0x08 => "RandPan",
                0x09 => "RandVol",
                0x0A => "ManPitch",
                0x0B => "*Pitch/Rtrg",
                0x0C => "Rand Pitch",
                0x0D => "SemiPitch",
                0x0E => "RandRtgLen",
                0x0F => "ManDeClk",
                0xA0 => "All Off",
                254  => "No Cmd",
                _    => v > 0xA0 && v <= 0xAF ? $"Off {v - 0xA0:X}" : "-"
            };
            return $"{v:X2} [{name}]";
        }
    }
}
