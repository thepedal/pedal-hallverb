// PedalHallverb.cs — Full-featured Dattorro hall reverb for ReBuzz  v2.3.0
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
// character.  Delay lengths are ~1.5x the Pedal Plate values.
//
// Features:
//   • True stereo input — L feeds the left tank, R the right tank, each through
//     its own input diffuser (slightly different lengths for decorrelation).
//   • Early reflections — 6-tap stereo delay network, blended via Early Mix.
//   • Freeze — decay ramps to 1.0 and input fades out; tank circulates forever.
//   • Stereo Width — M/S blend of the late tail.
//   • Separate Wet / Dry level controls.
//   • Bass Mult / Crossover — low frequencies decay faster or slower than the
//     mids (Lexicon-style), as in real halls.
//   • Parameter readouts in real units (s, ms, Hz, dB) via DescribeValue.
//   • About command — right-click the machine → About Pedal Hallverb.
//
// v2.1.0 engine notes:
//   • All delay buffers are allocated once (power-of-two, sized for Size = 200)
//     and only reallocated if the sample rate changes.  Size changes glide the
//     delay read lengths smoothly instead of reallocating on the audio thread.
//   • Wet, Dry, Early Mix, Width, Decay, Damping, Freeze and Pre Delay are
//     ramped per sample, so automation is free of zipper noise and clicks.
//   • When a length is not moving it snaps to a whole sample, so the settled
//     tank uses exact (non-interpolated) reads and keeps its full brightness.
//
// CPU note:
//   WM_NOIO → return false immediately.  Zero CPU when idle.
//
// Build:  dotnet build PedalHallverb.csproj -c Release
// Deploy: "Pedal Hallverb.NET.dll" → C:\Program Files\ReBuzz\Gear\Effects\

using Buzz.MachineInterface;
using BuzzGUI.Common;
using BuzzGUI.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;

namespace WDE.PedalHallverb
{
    // Power-of-two ring buffer driven by a shared, ever-incrementing write
    // counter.  Reads take a (possibly fractional) delay in samples.
    sealed class Line
    {
        public readonly float[] B;
        public readonly int M;

        public Line(int minLen)
        {
            int n = 1;
            while (n < minLen) n <<= 1;
            B = new float[n];
            M = n - 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Read(int w, float delay)
        {
            int   d = (int)delay;
            float f = delay - d;
            float a = B[(w - d) & M];          // delay d
            if (f == 0f) return a;
            float b = B[(w - d - 1) & M];      // delay d + 1
            return a + f * (b - a);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(int w, float x) => B[w & M] = x;
    }

    [MachineDecl(
        Name        = "Pedal Hallverb",
        ShortName   = "PedalHV",
        Author      = "The Pedal",
        MaxTracks   = 0,
        InputCount  = 1,
        OutputCount = 1)]
    public class PedalHallverbMachine : IBuzzMachine
    {
        internal const string Version = "2.3.0";

        IBuzzMachineHost host;

        // ── Parameters ────────────────────────────────────────────────────────

        [ParameterDecl(MinValue = 0, MaxValue = 500, DefValue = 20,
            Name = "Pre Delay", Description = "Pre-delay before reverb onset (0–500 ms)")]
        public int PreDelayMs { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 50,
            Name = "Decay", Description = "Reverb tail decay time (RT60 shown depends on Size)")]
        public int Decay { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 40,
            Name = "Damping", Description = "High-frequency absorption in the tail (shown as cutoff)")]
        public int Damping { get; set; }

        [ParameterDecl(MinValue = 10, MaxValue = 200, DefValue = 100,
            Name = "Size", Description = "Room scale — 100% = standard hall, 200% = huge space")]
        public int Size { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 15,
            Name = "Mod Rate", Description = "LFO speed for tank modulation (0–5 Hz)")]
        public int ModRate { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 25,
            Name = "Mod Depth", Description = "LFO depth — higher = lush chorus-like shimmer")]
        public int ModDepth { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 10,
            Name = "Low Cut", Description = "High-pass on input — keeps bass out of the reverb (20–800 Hz)")]
        public int LowCut { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 25,
            Name = "Early Mix", Description = "Early reflections level — adds room impact before the tail")]
        public int EarlyMix { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 85,
            Name = "Width", Description = "Stereo spread of reverb tail (0% = mono, 100% = full stereo)")]
        public int Width { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 30,
            Name = "Wet Level", Description = "Reverb (wet) output level")]
        public int WetLevel { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 100,
            Name = "Dry Level", Description = "Direct (dry) signal level")]
        public int DryLevel { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 1, DefValue = 0,
            Name = "Freeze", Description = "Infinite sustain — decay locked to 1.0, input muted",
            ValueDescriptions = new[] { "Off", "On" })]
        public int Freeze { get; set; }

        // ── New in v2.3.0 — appended so songs and presets from earlier versions
        //    still load (never insert above this line) ───────────────────────

        [ParameterDecl(MinValue = 0, MaxValue = 30, DefValue = 10,
            Name = "Bass Mult", Description = "Low-band decay time relative to Decay (0.50x–2.00x)")]
        public int BassMult { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 60,
            Name = "Crossover", Description = "Split point between low and mid bands for Bass Mult (100 Hz–1 kHz)")]
        public int Crossover { get; set; }

        // ── Delay-line layout ─────────────────────────────────────────────────
        //
        // Lengths are Dattorro hall-scale samples at the 29 761 Hz reference.
        // Index order is fixed; the tank code below refers to these slots.

        const int ApL1 = 0, DL1 = 1, ApL2 = 2, DL2 = 3;     // left tank
        const int ApR1 = 4, DR1 = 5, ApR2 = 6, DR2 = 7;     // right tank
        const int DiffL = 8;                                // 8..11  left input diffusers
        const int DiffR = 12;                               // 12..15 right input diffusers
        const int NumLines = 16;
        const int Tap = 16;                                 // 16..29 output tap offsets
        const int NumLens = 30;                             // lines + taps, all ramped with Size

        static readonly float[] RefLen =
        {
            1008f, 6680f, 2700f, 5580f,         // L tank
            1362f, 6326f, 3984f, 4745f,         // R tank
             213f,  161f,  569f,  416f,         // L diffusers
             227f,  173f,  541f,  439f,         // R diffusers (decorrelated)

            // Output taps (Dattorro 1997, Table 2, scaled x1.5 for the hall lengths).
            // Read from inside the tank delays so the tail starts right after the
            // input diffusion instead of a full delay length (~230 ms) later.
            // Left:  +dR1 +dR1 -apR2 +dR2 -dL1 -apL2 -dL2
             399f, 4461f, 2870f, 2994f, 2985f,  281f, 1599f,
            // Right: +dL1 +dL1 -apL2 +dL2 -dR1 -apR2 -dR2
             530f, 5441f, 1842f, 4010f, 3167f,  503f,  182f
        };

        const float RefRate  = 29761f;
        const float MaxScale = 2.0f;            // Size = 200%
        const float MaxModSamples = 20f;

        // Sum of the eight tank lengths in seconds at Size 100% (for RT60 readout)
        static readonly float TankLoopSec =
            (RefLen[0] + RefLen[1] + RefLen[2] + RefLen[3] +
             RefLen[4] + RefLen[5] + RefLen[6] + RefLen[7]) / RefRate;

        // ── DSP state ─────────────────────────────────────────────────────────

        readonly Line[] _ln = new Line[NumLines];
        readonly float[] _lenCur = new float[NumLens];
        readonly float[] _lenInc = new float[NumLens];
        float _sizeS;                           // smoothed size scale

        Line  _preL, _preR;
        float _preCur;                          // smoothed pre-delay (samples)

        int _w;                                 // shared write counter

        float _lpL, _lpR;                       // tank damping filters
        float _sL1, _sL2, _sR1, _sR2;           // tank low-shelf states (Bass Mult)
        float _bassExpC;                        // smoothed low-band gain exponent
        float _hpL, _hpR;                       // input high-pass states
        float _lfoL, _lfoR;                     // LFO phases

        // Smoothed parameter values (current)
        float _wetC, _dryC, _earlyC, _widthC, _decC, _dampC, _inGainC;

        // Early reflections — stereo tapped delay, 6 taps per channel.
        float[] _erBufL, _erBufR;
        int     _erWr, _erBufLen;
        static readonly float[] ErTapMsL = { 7f, 17f, 29f, 43f, 59f, 79f };
        static readonly float[] ErTapMsR = { 11f, 23f, 37f, 51f, 67f, 89f };
        static readonly float[] ErGain =
        {
            1.00f/3.40f, 0.80f/3.40f, 0.62f/3.40f,
            0.46f/3.40f, 0.32f/3.40f, 0.20f/3.40f
        };
        readonly int[] _erTapL = new int[6];
        readonly int[] _erTapR = new int[6];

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
                            $"Pedal Hallverb  v{Version}\n" +
                            "Full-featured Dattorro hall reverb for ReBuzz\n\n" +
                            "Copyright \u00a9 2026 The Pedal\n\n" +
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

        // ── Parameter readouts ────────────────────────────────────────────────
        // Called by ReBuzz on the UI thread for display only.

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public string DescribeValue(IParameter parameter, int value)
        {
            if (parameter == null) return null;
            float sr = _sr > 0 ? _sr : 44100f;

            switch (parameter.Name)
            {
                case "Pre Delay":
                    return value.ToString(Inv) + " ms";

                case "Decay":
                {
                    // Loop gain is dec^4 over the full tank circuit (dec applied
                    // twice per tank).  RT60 = 3 * loopSec / (-4 * log10(dec)).
                    // Damping shortens the highs further, so this is the mid/low RT60.
                    float dec = value / 100f * 0.95f;
                    if (dec <= 0.001f) return "Short";
                    float loopSec = TankLoopSec * Size / 100f;
                    float rt60 = 3f * loopSec / (-4f * MathF.Log10(dec));
                    return FormatTime(rt60);
                }

                case "Bass Mult":
                {
                    float m = BassMultOf(value);
                    string s = m.ToString("0.00", Inv) + "x";
                    float dec = Decay / 100f * 0.95f;
                    if (dec <= 0.001f) return s;
                    float rt60 = 3f * TankLoopSec * Size / 100f / (-4f * MathF.Log10(dec)) * m;
                    return s + " (" + FormatTime(rt60) + ")";
                }

                case "Crossover":
                    return FormatHz(CrossoverHz(value));

                case "Damping":
                {
                    if (value <= 0) return "Off";
                    float d  = value / 100f * 0.88f;
                    float fc = -MathF.Log(d) * sr / MathF.Tau;
                    return FormatHz(MathF.Min(fc, sr * 0.5f));
                }

                case "Size":
                case "Mod Depth":
                case "Early Mix":
                case "Width":
                    return value.ToString(Inv) + "%";

                case "Mod Rate":
                    if (value <= 0) return "Off";
                    return (value / 100f * 5f).ToString("0.00", Inv) + " Hz";

                case "Low Cut":
                    return FormatHz(LowCutHz(value));

                case "Wet Level":
                case "Dry Level":
                    if (value <= 0) return "-inf dB";
                    return (20f * MathF.Log10(value / 100f)).ToString("0.0", Inv) + " dB";

                default:
                    return null;
            }
        }

        static float BassMultOf(int v) => 0.5f + v * 0.05f;
        static float CrossoverHz(int v) => 100f * MathF.Pow(10f, v / 100f);

        // Per-tank decay is dec (cross-feed) x dec x shelf.  For the low band to
        // decay m times longer its per-tank gain must be dec^(2/m), so the
        // shelf's DC gain is dec^(2/m - 1) / dec.  The shelf is a second-order
        // RBJ low shelf with slope 1 (monotonic, no overshoot), so the loop
        // gain at any frequency stays between dec^2 and dec^(2/m) <= 1.
        static float BassExponent(int v) => 2f / BassMultOf(v) - 1f;

        static float LowCutHz(int v) => MathF.Exp(v / 100f * MathF.Log(800f / 20f)) * 20f;

        static string FormatTime(float s)
        {
            if (s < 1f)  return ((int)MathF.Round(s * 1000f)).ToString(Inv) + " ms";
            if (s < 10f) return s.ToString("0.00", Inv) + " s";
            return s.ToString("0.0", Inv) + " s";
        }

        static string FormatHz(float hz)
        {
            if (hz < 100f)  return hz.ToString("0.0", Inv) + " Hz";
            if (hz < 1000f) return ((int)MathF.Round(hz)).ToString(Inv) + " Hz";
            return (hz / 1000f).ToString("0.00", Inv) + " kHz";
        }

        // ── Initialisation (only on first run or sample-rate change) ─────────

        void Init()
        {
            _sr = host.MasterInfo.SamplesPerSec;

            // Every line sized for Size = 200% plus modulation headroom.
            for (int j = 0; j < NumLines; j++)
            {
                int need = (int)(RefLen[j] * _sr / RefRate * MaxScale + MaxModSamples) + 8;
                _ln[j] = new Line(need);
            }

            _preL = new Line(_sr / 2 + 8);      // up to 500 ms
            _preR = new Line(_sr / 2 + 8);
            _w = 0;

            // Start at the current Size and Pre Delay with no glide.
            _sizeS = Size / 100f;
            for (int j = 0; j < NumLens; j++)
            {
                _lenCur[j] = MathF.Round(RefLen[j] * _sr / RefRate * _sizeS);
                _lenInc[j] = 0f;
            }
            _preCur = MathF.Round(PreDelaySamplesTarget());

            _erBufLen = (int)(_sr * 0.110f) + 4;
            _erBufL   = new float[_erBufLen];
            _erBufR   = new float[_erBufLen];
            _erWr     = 0;
            for (int i = 0; i < 6; i++)
            {
                _erTapL[i] = Math.Max(1, (int)(ErTapMsL[i] * _sr / 1000f));
                _erTapR[i] = Math.Max(1, (int)(ErTapMsR[i] * _sr / 1000f));
            }

            _lpL = _lpR = 0f;
            _hpL = _hpR = 0f;
            _sL1 = _sL2 = _sR1 = _sR2 = 0f;
            _lfoL = 0f;
            _lfoR = MathF.PI * 0.5f;

            // Smoothed parameters start at their targets.
            bool freeze = Freeze != 0;
            _wetC    = WetLevel * 0.01f;
            _dryC    = DryLevel * 0.01f;
            _earlyC  = EarlyMix * 0.01f;
            _widthC  = Width    * 0.01f;
            _decC    = freeze ? 1f : Decay / 100f * 0.95f;
            _dampC   = Damping / 100f * 0.88f;
            _inGainC = freeze ? 0f : 1f;
            _bassExpC = BassExponent(BassMult);
        }

        float PreDelaySamplesTarget() =>
            Math.Clamp(PreDelayMs * _sr / 1000f, 0f, _sr / 2f);

        // ── DSP helpers ───────────────────────────────────────────────────────

        // Schroeder all-pass, read-before-write at the shared counter.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static float AP(Line l, int w, float x, float g, float len)
        {
            float d = l.Read(w, len);
            float v = x - g * d;
            l.Write(w, v);
            return d + g * v;
        }

        // One-pole smoothing coefficient for a block of n samples.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static float BlockCoef(int n, float tauSec, int sr) =>
            1f - MathF.Exp(-n / (tauSec * sr));

        // ── Work ──────────────────────────────────────────────────────────────

        public bool Work(Sample[] output, Sample[] input, int n, WorkModes mode)
        {
            if (mode == WorkModes.WM_NOIO) return false;
            if (n <= 0) return true;

            if (_preL == null || _sr != host.MasterInfo.SamplesPerSec)
                Init();

            float invN = 1f / n;

            // ── Size: smooth the scale, then ramp every length across the block ─
            float sTarget = Size / 100f;
            _sizeS += (sTarget - _sizeS) * BlockCoef(n, 0.08f, _sr);
            bool sizeSettled = MathF.Abs(sTarget - _sizeS) < 0.0005f;
            if (sizeSettled) _sizeS = sTarget;

            float lenK = _sr / RefRate * _sizeS;
            for (int j = 0; j < NumLens; j++)
            {
                float end = RefLen[j] * lenK;
                if (sizeSettled) end = MathF.Round(end);   // exact reads when still
                _lenInc[j] = (end - _lenCur[j]) * invN;
            }

            // ── Pre-delay: same treatment ─────────────────────────────────────
            float preTarget = PreDelaySamplesTarget();
            float preEnd = _preCur + (preTarget - _preCur) * BlockCoef(n, 0.05f, _sr);
            if (MathF.Abs(preTarget - preEnd) < 0.5f) preEnd = MathF.Round(preTarget);
            float preInc = (preEnd - _preCur) * invN;

            // ── Parameter ramps (linear across this block) ────────────────────
            bool freeze = Freeze != 0;
            float wetInc   = (WetLevel * 0.01f - _wetC)   * invN;
            float dryInc   = (DryLevel * 0.01f - _dryC)   * invN;
            float earlyInc = (EarlyMix * 0.01f - _earlyC) * invN;
            float widthInc = (Width    * 0.01f - _widthC) * invN;
            float decT     = freeze ? 1f : Decay / 100f * 0.95f;
            float decInc   = (decT - _decC) * invN;
            float dampInc  = (Damping / 100f * 0.88f - _dampC) * invN;
            float inGInc   = ((freeze ? 0f : 1f) - _inGainC) * invN;
            // Bass Mult low shelf: coefficients once per block from the
            // smoothed exponent and this block's target decay.
            float bassExpT = BassExponent(BassMult);
            _bassExpC += (bassExpT - _bassExpC) * BlockCoef(n, 0.05f, _sr);
            if (MathF.Abs(bassExpT - _bassExpC) < 1e-4f) _bassExpC = bassExpT;
            float shG = decT < 1e-3f ? 1f
                      : Math.Clamp(MathF.Pow(decT, _bassExpC) / decT, 1e-4f, 1e3f);
            float shA  = MathF.Sqrt(shG);
            float shW  = MathF.Tau * CrossoverHz(Crossover) / _sr;
            float shCs = MathF.Cos(shW);
            float shSa = 2f * MathF.Sqrt(shA) * (MathF.Sin(shW) * 0.5f * MathF.Sqrt(2f));
            float shA0 = (shA + 1f) + (shA - 1f) * shCs + shSa;
            float sb0 = shA * ((shA + 1f) - (shA - 1f) * shCs + shSa) / shA0;
            float sb1 = 2f * shA * ((shA - 1f) - (shA + 1f) * shCs) / shA0;
            float sb2 = shA * ((shA + 1f) - (shA - 1f) * shCs - shSa) / shA0;
            float sa1 = -2f * ((shA - 1f) + (shA + 1f) * shCs) / shA0;
            float sa2 = ((shA + 1f) + (shA - 1f) * shCs - shSa) / shA0;

            // LFO: rate 0 → 5 Hz, depth 0 → 20 samples
            float lfoInc   = ModRate  / 100f * 5f * MathF.Tau / _sr;
            float lfoDepth = ModDepth / 100f * MaxModSamples;

            float hpAlpha = 1f - MathF.Exp(-MathF.Tau * LowCutHz(LowCut) / _sr);

            const float gIn1 = 0.70f;
            const float gIn2 = 0.60f;
            const float gTk1 = 0.70f;
            const float gTk2 = 0.50f;
            // Output gain for the 14 taps, matched to the v2.1 loudness so
            // presets and mixes keep their level.
            const float kOut = 0.18f;
            // Tiny DC offset keeps the decaying tank out of the denormal range.
            const float AntiDenorm = 1e-18f;

            Line[] ln = _ln;
            float[] len = _lenCur;
            float[] inc = _lenInc;

            for (int i = 0; i < n; i++)
            {
                int w = _w;

                // Advance ramps
                for (int j = 0; j < NumLens; j++) len[j] += inc[j];
                _preCur  += preInc;
                _wetC    += wetInc;
                _dryC    += dryInc;
                _earlyC  += earlyInc;
                _widthC  += widthInc;
                _decC    += decInc;
                _dampC   += dampInc;
                _inGainC += inGInc;

                float dec  = _decC;
                float damp = _dampC;
                float dmp1 = 1f - damp;

                // LFO
                _lfoL += lfoInc; if (_lfoL >= MathF.Tau) _lfoL -= MathF.Tau;
                _lfoR += lfoInc; if (_lfoR >= MathF.Tau) _lfoR -= MathF.Tau;
                float modL = (MathF.Sin(_lfoL) * 0.5f + 0.5f) * lfoDepth;
                float modR = (MathF.Sin(_lfoR) * 0.5f + 0.5f) * lfoDepth;

                // Input and high-pass
                float inL = input[i].L;
                float inR = input[i].R;
                _hpL += hpAlpha * (inL - _hpL);
                _hpR += hpAlpha * (inR - _hpR);
                float filtL = inL - _hpL;
                float filtR = inR - _hpR;

                // Early reflections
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

                // Stereo pre-delay (write first so 0 ms reads the current sample)
                _preL.Write(w, filtL * _inGainC);
                _preR.Write(w, filtR * _inGainC);
                float sigL = _preL.Read(w, _preCur);
                float sigR = _preR.Read(w, _preCur);

                // Separate input diffusion per channel
                sigL = AP(ln[DiffL + 0], w, sigL, gIn1, len[DiffL + 0]);
                sigL = AP(ln[DiffL + 1], w, sigL, gIn1, len[DiffL + 1]);
                sigL = AP(ln[DiffL + 2], w, sigL, gIn2, len[DiffL + 2]);
                sigL = AP(ln[DiffL + 3], w, sigL, gIn2, len[DiffL + 3]) + AntiDenorm;

                sigR = AP(ln[DiffR + 0], w, sigR, gIn1, len[DiffR + 0]);
                sigR = AP(ln[DiffR + 1], w, sigR, gIn1, len[DiffR + 1]);
                sigR = AP(ln[DiffR + 2], w, sigR, gIn2, len[DiffR + 2]);
                sigR = AP(ln[DiffR + 3], w, sigR, gIn2, len[DiffR + 3]) + AntiDenorm;

                // Tank delay outputs for this sample (also the cross-feed taps)
                float dL2 = ln[DL2].Read(w, len[DL2]);
                float dR2 = ln[DR2].Read(w, len[DR2]);

                // Left tank
                float aL1 = AP(ln[ApL1], w, sigL + dec * dR2, gTk1, len[ApL1] + modL);
                float dL1 = ln[DL1].Read(w, len[DL1]);
                ln[DL1].Write(w, aL1);
                _lpL = dL1 * dmp1 + _lpL * damp;
                float bandL = sb0 * _lpL + _sL1;                // low shelf (DF2T)
                _sL1 = sb1 * _lpL - sa1 * bandL + _sL2;
                _sL2 = sb2 * _lpL - sa2 * bandL;
                bandL *= dec;
                float aL2 = AP(ln[ApL2], w, bandL, gTk2, len[ApL2]);
                ln[DL2].Write(w, aL2);

                // Right tank
                float aR1 = AP(ln[ApR1], w, sigR + dec * dL2, gTk1, len[ApR1] + modR);
                float dR1 = ln[DR1].Read(w, len[DR1]);
                ln[DR1].Write(w, aR1);
                _lpR = dR1 * dmp1 + _lpR * damp;
                float bandR = sb0 * _lpR + _sR1;                // low shelf (DF2T)
                _sR1 = sb1 * _lpR - sa1 * bandR + _sR2;
                _sR2 = sb2 * _lpR - sa2 * bandR;
                bandR *= dec;
                float aR2 = AP(ln[ApR2], w, bandR, gTk2, len[ApR2]);
                ln[DR2].Write(w, aR2);

                // Output taps
                // Output taps (Dattorro multi-tap stereo output)
                float latL = ( ln[DR1].Read(w, len[Tap + 0])  + ln[DR1].Read(w, len[Tap + 1])
                             - ln[ApR2].Read(w, len[Tap + 2]) + ln[DR2].Read(w, len[Tap + 3])
                             - ln[DL1].Read(w, len[Tap + 4])  - ln[ApL2].Read(w, len[Tap + 5])
                             - ln[DL2].Read(w, len[Tap + 6]) ) * kOut;
                float latR = ( ln[DL1].Read(w, len[Tap + 7])  + ln[DL1].Read(w, len[Tap + 8])
                             - ln[ApL2].Read(w, len[Tap + 9]) + ln[DL2].Read(w, len[Tap + 10])
                             - ln[DR1].Read(w, len[Tap + 11]) - ln[ApR2].Read(w, len[Tap + 12])
                             - ln[DR2].Read(w, len[Tap + 13]) ) * kOut;

                // Width (M/S)
                float mid  = (latL + latR) * 0.5f;
                float side = (latL - latR) * 0.5f * _widthC;
                float wL   = mid + side;
                float wR   = mid - side;

                // Mix
                float wet = _wetC, dry = _dryC, early = _earlyC;
                output[i].L = inL * dry + (wL + erL * early) * wet;
                output[i].R = inR * dry + (wR + erR * early) * wet;

                _w = w + 1;
            }

            // Land exactly on the ramp targets (no float drift)
            for (int j = 0; j < NumLens; j++)
            {
                float end = RefLen[j] * lenK;
                _lenCur[j] = sizeSettled ? MathF.Round(end) : end;
            }
            _preCur  = preEnd;
            _wetC    = WetLevel * 0.01f;
            _dryC    = DryLevel * 0.01f;
            _earlyC  = EarlyMix * 0.01f;
            _widthC  = Width    * 0.01f;
            _decC    = decT;
            _dampC   = Damping / 100f * 0.88f;
            _inGainC = freeze ? 0f : 1f;

            // Flush input filter states that have decayed into denormal range
            if (MathF.Abs(_hpL) < 1e-20f) _hpL = 0f;
            if (MathF.Abs(_hpR) < 1e-20f) _hpR = 0f;

            return true;
        }
    }
}
