// PedalHallverb.cs — Full-featured Dattorro hall reverb for ReBuzz  v2.0.1
//
// Copyright (C) 2026 The Pedal
//
// This program is free software; you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation; either version 2 of the License, or (at your option)
// any later version.
//
// This program is distributed in the hope that it will be useful, but WITHOUT
// ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS
// FOR A PARTICULAR PURPOSE.  See the GNU General Public License for more
// details.
//
// You should have received a copy of the GNU General Public License along with
// this program; if not, write to the Free Software Foundation, Inc.,
// 51 Franklin Street, Fifth Floor, Boston, MA 02110-1301, USA.
//
// ─────────────────────────────────────────────────────────────────────────────
//
// Algorithm: Dattorro (1997) cross-feeding reverb tanks, tuned for large hall
// character.  Topology is identical in structure to Pedal Plate; delay lengths
// are scaled to ~1.5× the original plate values, giving the spaciousness of a
// concert hall rather than a bright plate.
//
// Features added over Pedal Plate:
//   • Early reflections — 6-tap stereo delay network, blended via EarlyMix
//     before the late tail.  Gives the room 'impact' and sense of boundaries
//     missing from pure late reverbs.
//   • Freeze mode — decay locked to 1.0 and input muted; tank circulates forever.
//   • Stereo Width — M/S blend of the late tail (0 = mono, 100 = full stereo).
//   • Separate Wet / Dry level controls.
//   • About command — right-click the machine → About Pedal Hallverb.
//
// CPU note:
//   WM_NOIO → return false immediately (identical to Pedal Plate).
//   Zero CPU usage when the machine receives no audio input.
//
// Build:  dotnet build PedalHallverb.csproj -c Release
// Deploy: copy "Pedal Hallverb.NET.dll" → C:\Program Files\ReBuzz\Gear\Effects\

using Buzz.MachineInterface;
using BuzzGUI.Common;
using BuzzGUI.Interfaces;
using System;
using System.Collections.Generic;
using System.Windows;

namespace WDE.PedalHallverb
{


    [MachineDecl(
        Name        = "Pedal Hallverb",
        ShortName   = "PedalHV",
        Author      = "The Pedal",
        MaxTracks   = 0,
        InputCount  = 1,
        OutputCount = 1)]
    public class PedalHallverbMachine : IBuzzMachine
    {
        IBuzzMachineHost host;

        // ── Parameters ────────────────────────────────────────────────────────

        [ParameterDecl(MinValue = 0, MaxValue = 500, DefValue = 20,
            Name = "Pre Delay", Description = "Pre-delay before reverb onset (0–500 ms)")]
        public int PreDelayMs { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 50,
            Name = "Decay", Description = "Reverb tail decay — higher = longer sustain (0–100)")]
        public int Decay { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 40,
            Name = "Damping", Description = "High-frequency absorption — higher = darker tail (0–100)")]
        public int Damping { get; set; }

        int _size = 100;
        int _lastSize = -1;
        [ParameterDecl(MinValue = 10, MaxValue = 200, DefValue = 100,
            Name = "Size", Description = "Room scale — 100 = standard hall, 200 = huge space (10–200)")]
        public int Size
        {
            get => _size;
            set => _size = value;
        }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 15,
            Name = "Mod Rate", Description = "LFO speed for tank modulation — higher = more movement (0–100)")]
        public int ModRate { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 25,
            Name = "Mod Depth", Description = "LFO depth — higher = lush chorus-like shimmer (0–100)")]
        public int ModDepth { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 10,
            Name = "Low Cut", Description = "High-pass on input — keeps bass out of reverb tank (0–100)")]
        public int LowCut { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 25,
            Name = "Early Mix", Description = "Early reflections level — adds room impact before the tail (0–100)")]
        public int EarlyMix { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 85,
            Name = "Width", Description = "Stereo spread of reverb tail (0 = mono, 100 = full stereo)")]
        public int Width { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 30,
            Name = "Wet Level", Description = "Reverb (wet) output level (0–100)")]
        public int WetLevel { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 100,
            Name = "Dry Level", Description = "Direct (dry) signal level (0–100)")]
        public int DryLevel { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 1, DefValue = 0,
            Name = "Freeze", Description = "Infinite sustain — decay locked to 1.0, input muted (0 = off, 1 = on)")]
        public int Freeze { get; set; }

        // ── DSP state ─────────────────────────────────────────────────────────

        // Input diffusion — 4 all-pass stages (Dattorro §4, hall scale ×1.5)
        float[] _ap1, _ap2, _ap3, _ap4;
        int     _pp1, _pp2, _pp3, _pp4;

        // Left tank: modulated AP → delay → LP → AP → delay  (hall scale ×1.5)
        float[] _apL1, _dL1, _apL2, _dL2;
        int     _pAL1, _pDL1, _pAL2, _pDL2;
        float   _lpL;

        // Right tank: modulated AP → delay → LP → AP → delay  (hall scale ×1.5)
        float[] _apR1, _dR1, _apR2, _dR2;
        int     _pAR1, _pDR1, _pAR2, _pDR2;
        float   _lpR;

        // Pre-delay ring buffer (stereo summed to mono going in)
        float[] _preBuf;
        int     _preWr;

        // Early reflections — stereo tapped delay, 6 taps per channel.
        // L and R use slightly different tap times for a natural stereo spread.
        // Gains are normalised so the full sum equals 1.0.
        float[] _erBufL, _erBufR;
        int     _erWr, _erBufLen;
        static readonly float[] ErTapMsL = { 7f, 17f, 29f, 43f, 59f, 79f };
        static readonly float[] ErTapMsR = { 11f, 23f, 37f, 51f, 67f, 89f };
        // Normalised gains (raw: 1.0, 0.80, 0.62, 0.46, 0.32, 0.20 → sum 3.40)
        static readonly float[] ErGain =
        {
            1.00f/3.40f, 0.80f/3.40f, 0.62f/3.40f,
            0.46f/3.40f, 0.32f/3.40f, 0.20f/3.40f
        };
        int[] _erTapL = new int[6];
        int[] _erTapR = new int[6];

        // LFO phases [0, 2π) — L and R start in quadrature to avoid comb artefacts
        float _lfoL, _lfoR;

        // 1-pole high-pass filter state
        float _hpL, _hpR;

        int _sr;

        // ── Constructor ───────────────────────────────────────────────────────

        public PedalHallverbMachine(IBuzzMachineHost host)
        {
            this.host = host;
        }

        // ── About command ─────────────────────────────────────────────────────

        public IEnumerable<IMenuItem> Commands
        {
            get
            {
                yield return new MenuItemVM()
                {
                    Text    = "About Pedal Hallverb",
                    Command = new SimpleCommand()
                    {
                        CanExecuteDelegate = _ => true,
                        ExecuteDelegate    = _ => MessageBox.Show(
                            "Pedal Hallverb  v2.0.1\n" +
                            "Full-featured Dattorro hall reverb for ReBuzz\n\n" +
                            "Copyright © 2026 The Pedal\n\n" +
                            "This program is free software; you can redistribute\n" +
                            "it and/or modify it under the terms of the GNU\n" +
                            "General Public License as published by the Free\n" +
                            "Software Foundation; either version 2 of the\n" +
                            "License, or (at your option) any later version.",
                            "About Pedal Hallverb",
                            MessageBoxButton.OK,
                            MessageBoxImage.Information)
                    }
                };
            }
        }

        // ── Initialisation ────────────────────────────────────────────────────

        void Init()
        {
            _sr       = host.MasterInfo.SamplesPerSec;
            _lastSize = _size;

            float s = _size / 100f;

            // Dattorro canonical lengths at 29 761 Hz scaled for hall (×1.5 plate).
            // Extra +32 samples accommodates maximum LFO modulation depth.
            _ap1 = Alloc(213, s); _pp1 = 0;
            _ap2 = Alloc(161, s); _pp2 = 0;
            _ap3 = Alloc(569, s); _pp3 = 0;
            _ap4 = Alloc(416, s); _pp4 = 0;

            _apL1 = Alloc(1008, s); _pAL1 = 0;
            _dL1  = Alloc(6680, s); _pDL1 = 0;
            _apL2 = Alloc(2700, s); _pAL2 = 0;
            _dL2  = Alloc(5580, s); _pDL2 = 0;

            _apR1 = Alloc(1362, s); _pAR1 = 0;
            _dR1  = Alloc(6326, s); _pDR1 = 0;
            _apR2 = Alloc(3984, s); _pAR2 = 0;
            _dR2  = Alloc(4745, s); _pDR2 = 0;

            _lpL = _lpR = 0f;

            _preBuf = new float[_sr / 2 + 4];   // max 500 ms
            _preWr  = 0;

            // Early reflections — buffer covers longest tap (≈ 90 ms + headroom)
            _erBufLen = (int)(_sr * 0.110f) + 4;
            _erBufL   = new float[_erBufLen];
            _erBufR   = new float[_erBufLen];
            _erWr     = 0;
            for (int i = 0; i < 6; i++)
            {
                _erTapL[i] = Math.Max(1, (int)(ErTapMsL[i] * _sr / 1000f));
                _erTapR[i] = Math.Max(1, (int)(ErTapMsR[i] * _sr / 1000f));
            }

            _lfoL = 0f;
            _lfoR = MathF.PI * 0.5f;   // 90° apart

            _hpL = _hpR = 0f;
        }

        float[] Alloc(int dattorroLen, float sizeScale)
        {
            int n = Math.Max(4, (int)(dattorroLen * _sr / 29761f * sizeScale) + 32);
            return new float[n];
        }

        // ── DSP helpers ───────────────────────────────────────────────────────

        // Standard Schroeder all-pass: |H(z)| = 1 everywhere
        static float AP(float[] buf, ref int pos, float x, float g)
        {
            float d = buf[pos];
            float v = x - g * d;
            buf[pos] = v;
            pos = pos + 1 < buf.Length ? pos + 1 : 0;
            return d + g * v;
        }

        // Modulated all-pass (Dattorro §4): write at current pos with standard
        // Schroeder, read output from a fractionally offset position (LFO-driven).
        static float ModAP(float[] buf, ref int pos, float x, float g, float modOffset)
        {
            int len = buf.Length;

            float d0 = buf[pos];
            float v  = x - g * d0;
            buf[pos] = v;

            float rPos = pos - 1f - modOffset;
            int   r0   = (int)rPos;
            float frac = rPos - r0;
            r0 = ((r0 % len) + len) % len;
            int r1 = (r0 - 1 + len) % len;
            float dm = buf[r0] * (1f - frac) + buf[r1] * frac;

            pos = pos + 1 < len ? pos + 1 : 0;
            return dm + g * v;
        }

        // Simple delay line
        static float Del(float[] buf, ref int pos, float x)
        {
            float d = buf[pos];
            buf[pos] = x;
            pos = pos + 1 < buf.Length ? pos + 1 : 0;
            return d;
        }

        // ── Work ──────────────────────────────────────────────────────────────

        public bool Work(Sample[] output, Sample[] input, int n, WorkModes mode)
        {
            // No input and no tail — tell ReBuzz to stop calling us.
            // Dattorro tanks decay naturally when dec < 1.0, so the tail has
            // already played out before WM_NOIO is set.  Zero CPU when idle.
            if (mode == WorkModes.WM_NOIO) return false;

            if (_preBuf == null || _sr != host.MasterInfo.SamplesPerSec || _lastSize != _size)
                Init();

            // ── Block-rate parameter conversion ───────────────────────────────
            float wet      = WetLevel * 0.01f;
            float dry      = DryLevel * 0.01f;
            float earlyMx  = EarlyMix * 0.01f;
            float width    = Width    * 0.01f;
            bool  freeze   = Freeze != 0;

            // Decay: freeze locks to 1.0; otherwise maps 0–100 → 0–0.95.
            // Ceiling of 0.95 keeps a comfortable stability margin at all sizes.
            float dec  = freeze ? 1.0f : Decay / 100f * 0.95f;
            float damp = Damping / 100f * 0.88f;
            float dmp1 = 1f - damp;

            int preDelaySamples = Math.Clamp(
                (int)(PreDelayMs * _sr / 1000f), 0, _preBuf.Length - 1);

            // LFO: rate 0 → 5 Hz, depth 0 → 20 samples
            float lfoInc   = ModRate  / 100f * 5f * MathF.Tau / _sr;
            float lfoDepth = ModDepth / 100f * 20f;

            // 1-pole high-pass: LowCut 0 → 100 maps to 20 → 800 Hz (exponential)
            float hpFc    = MathF.Exp(LowCut / 100f * MathF.Log(800f / 20f)) * 20f;
            float hpAlpha = 1f - MathF.Exp(-MathF.Tau * hpFc / _sr);

            // Dattorro hall diffusion coefficients.
            // Input diffusion slightly reduced vs plate for a wider, more
            // spacious onset without premature smearing.
            const float gIn1 = 0.70f;
            const float gIn2 = 0.60f;
            const float gTk1 = 0.70f;
            const float gTk2 = 0.50f;
            // Output tap gain: 0.30 (plate was 0.35) — compensates for the
            // larger tanks which accumulate more energy per tap.
            const float kOut = 0.30f;

            for (int i = 0; i < n; i++)
            {
                // ── LFO advance ───────────────────────────────────────────────
                _lfoL += lfoInc; if (_lfoL >= MathF.Tau) _lfoL -= MathF.Tau;
                _lfoR += lfoInc; if (_lfoR >= MathF.Tau) _lfoR -= MathF.Tau;
                float modL = (MathF.Sin(_lfoL) * 0.5f + 0.5f) * lfoDepth;
                float modR = (MathF.Sin(_lfoR) * 0.5f + 0.5f) * lfoDepth;

                // ── Input and high-pass ───────────────────────────────────────
                float inL = input[i].L;
                float inR = input[i].R;

                _hpL += hpAlpha * (inL - _hpL);
                _hpR += hpAlpha * (inR - _hpR);
                float filtL = inL - _hpL;
                float filtR = inR - _hpR;

                // ── Early reflections ─────────────────────────────────────────
                // Tap at different positions behind the write pointer so each
                // tap is a delayed copy of the input.  L and R use different
                // tap times → natural stereo spread of the room boundaries.
                _erBufL[_erWr] = filtL;
                _erBufR[_erWr] = filtR;
                float erL = 0f, erR = 0f;
                for (int t = 0; t < 6; t++)
                {
                    int rL = _erWr - _erTapL[t]; if (rL < 0) rL += _erBufLen;
                    int rR = _erWr - _erTapR[t]; if (rR < 0) rR += _erBufLen;
                    erL += _erBufL[rL] * ErGain[t];
                    erR += _erBufR[rR] * ErGain[t];
                }
                _erWr = _erWr + 1 < _erBufLen ? _erWr + 1 : 0;

                // ── Mono sum → pre-delay → late reverb ───────────────────────
                // In Freeze mode the input is muted so the tank circulates freely.
                float inM = freeze ? 0f : (filtL + filtR) * 0.5f;

                _preBuf[_preWr] = inM;
                int rd = _preWr - preDelaySamples;
                if (rd < 0) rd += _preBuf.Length;
                float sig = _preBuf[rd];
                _preWr = _preWr + 1 < _preBuf.Length ? _preWr + 1 : 0;

                // ── Input diffusion (4 all-pass stages) ───────────────────────
                sig = AP(_ap1, ref _pp1, sig, gIn1);
                sig = AP(_ap2, ref _pp2, sig, gIn1);
                sig = AP(_ap3, ref _pp3, sig, gIn2);
                sig = AP(_ap4, ref _pp4, sig, gIn2);

                // ── Cross-feed taps (read before Del() advances the pointer) ──
                float xfeedR = _dR2[_pDR2];
                float xfeedL = _dL2[_pDL2];

                // ── Left tank ─────────────────────────────────────────────────
                float aL1 = ModAP(_apL1, ref _pAL1, sig + dec * xfeedR, gTk1, modL);
                float dL1 = Del  (_dL1,  ref _pDL1, aL1);
                _lpL       = dL1 * dmp1 + _lpL * damp;
                float aL2 = AP   (_apL2, ref _pAL2, _lpL * dec, gTk2);
                float dL2 = Del  (_dL2,  ref _pDL2, aL2);

                // ── Right tank ────────────────────────────────────────────────
                float aR1 = ModAP(_apR1, ref _pAR1, sig + dec * xfeedL, gTk1, modR);
                float dR1 = Del  (_dR1,  ref _pDR1, aR1);
                _lpR       = dR1 * dmp1 + _lpR * damp;
                float aR2 = AP   (_apR2, ref _pAR2, _lpR * dec, gTk2);
                float dR2 = Del  (_dR2,  ref _pDR2, aR2);

                // ── Output taps (Dattorro stereo spread) ──────────────────────
                float latL = (dL1 + dL2 - aR2 + dR2) * kOut;
                float latR = (dR1 + dR2 - aL2 + dL2) * kOut;

                // ── Stereo width blend (M/S) ──────────────────────────────────
                float mid  = (latL + latR) * 0.5f;
                float side = (latL - latR) * 0.5f;
                float wL   = mid + side * width;
                float wR   = mid - side * width;

                // ── Dry / Wet mix ─────────────────────────────────────────────
                // Wet = early reflections (scaled by EarlyMix) + late tail
                output[i].L = inL * dry + (wL + erL * earlyMx) * wet;
                output[i].R = inR * dry + (wR + erR * earlyMx) * wet;
            }

            return true;
        }
    }
}
