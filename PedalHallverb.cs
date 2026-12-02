// PedalHallverb.cs — Full-featured Dattorro hall reverb for ReBuzz  v2.7.1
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
//   • True stereo input — each channel has its own input diffuser and feeds the
//     tank whose taps make up the same-side output, so panned sources keep
//     their side.
//   • Early reflections — 6-tap stereo delay network, blended via Early Mix,
//     with five patterns (Hall, Church, Stage, Chamber, Arena) and ER Size.
//   • Freeze — decay ramps to 1.0 and input fades out; tank circulates forever.
//   • Stereo Width — M/S blend of the late tail.
//   • Separate Wet / Dry level controls.
//   • Bass Mult / Crossover — low frequencies decay faster or slower than the
//     mids (Lexicon-style), as in real halls.
//   • Diffusion — echo density of the onset and tail.
//   • Wet Low Cut / Wet High Cut — 12 dB/oct filters on the reverb output only.
//   • Damping / Damp Freq — the high band decays faster than the mids via a
//     high shelf in each tank; Freeze holds the full spectrum.
//   • Parameter readouts in real units (s, ms, Hz, dB) via DescribeValue.
//   • About command — right-click the machine → About Pedal Hallverb.
//
// v2.1.0 engine notes:
//   • All delay buffers are allocated once (power-of-two, sized for Size = 200)
//     and only reallocated if the sample rate changes.  Size changes glide the
//     delay read lengths smoothly instead of reallocating on the audio thread.
//   • Wet, Dry, Early Mix, Width, Decay, Freeze and Pre Delay are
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
        internal const string Version = "2.7.1";

        IBuzzMachineHost host;

        // ── Parameters ────────────────────────────────────────────────────────

        [ParameterDecl(MinValue = 0, MaxValue = 500, DefValue = 20,
            Name = "Pre Delay", Description = "Pre-delay before reverb onset (0–500 ms)")]
        public int PreDelayMs { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 50,
            Name = "Decay", Description = "Reverb tail decay time (RT60 shown depends on Size)")]
        public int Decay { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 40,
            Name = "Damping", Description = "High-band decay time relative to Decay (1.00x = none, 0.20x = very dark)")]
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

        // ── New in v2.4.0 (appended) ─────────────────────────────────────────

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 72,
            Name = "Damp Freq", Description = "Where Damping starts (high-shelf midpoint, 1–12 kHz)")]
        public int DampFreq { get; set; }

        // ── New in v2.5.0 (appended) ─────────────────────────────────────────

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 0,
            Name = "Wet Low Cut", Description = "High-pass on the reverb output only (Off, 20 Hz–1 kHz)")]
        public int WetLowCut { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 100,
            Name = "Wet High Cut", Description = "Low-pass on the reverb output only (1–20 kHz, Off)")]
        public int WetHighCut { get; set; }

        // ── New in v2.6.0 (appended) ─────────────────────────────────────────

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 100,
            Name = "Diffusion", Description = "Echo density — lower = grainier onset with distinct early echoes")]
        public int Diffusion { get; set; }

        // ── New in v2.7.0 (appended) ─────────────────────────────────────────

        [ParameterDecl(MinValue = 0, MaxValue = 4, DefValue = 0,
            Name = "ER Pattern", Description = "Early reflection pattern (room shape)",
            ValueDescriptions = new[] { "Hall", "Church", "Stage", "Chamber", "Arena" })]
        public int ErPattern { get; set; }

        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 50,
            Name = "ER Size", Description = "Scales the early reflection times (50%–200%)")]
        public int ErSize { get; set; }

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

        float _hL1, _hL2, _hR1, _hR2;           // tank high-shelf states (Damping)
        float _wlcL1, _wlcL2, _wlcR1, _wlcR2;   // wet low-cut (HP) states
        float _whcL1, _whcL2, _whcR1, _whcR2;   // wet high-cut (LP) states
        float _wlcHz, _whcHz;                   // smoothed wet EQ cutoffs
        float _diffC;                           // smoothed diffusion (0..1)
        float _trebExpC;                        // smoothed high-band gain exponent
        float _sL1, _sL2, _sR1, _sR2;           // tank low-shelf states (Bass Mult)
        float _bassExpC;                        // smoothed low-band gain exponent
        float _hpL, _hpR;                       // input high-pass states
        float _lfoL, _lfoR;                     // LFO phases

        // Smoothed parameter values (current)
        float _wetC, _dryC, _earlyC, _widthC, _decC, _inGainC;

        // Early reflections — stereo tapped delay, 6 taps per channel, one of
        // five patterns.  L and R use different tap times for a natural stereo
        // spread.  Raw gains are normalised so each pattern sums to 1, so every
        // pattern has the same overall level.  Hall is the pre-v2.7 pattern.
        float[] _erBufL, _erBufR;
        int     _erWr, _erBufLen;
        const int ErTaps = 6;
        const float ErMaxMs = 250f * 2f;        // longest tap x ER Size 200%

        static readonly float[][] ErPatMsL =
        {
            new[] {  7f, 17f, 29f,  43f,  59f,  79f },     // Hall: even, decaying
            new[] { 19f, 37f, 61f,  89f, 113f, 151f },     // Church: late, building
            new[] {  4f, 11f, 19f,  28f,  41f,  57f },     // Stage: close, front-heavy
            new[] {  2f,  5f,  9f,  13f,  18f,  24f },     // Chamber: very dense, short
            new[] { 31f, 58f, 97f, 133f, 171f, 229f },     // Arena: sparse, distinct slaps
        };
        static readonly float[][] ErPatMsR =
        {
            new[] { 11f, 23f, 37f,  51f,  67f,  89f },
            new[] { 23f, 47f, 71f,  97f, 131f, 167f },
            new[] {  6f, 13f, 22f,  33f,  46f,  63f },
            new[] {  3f,  7f, 11f,  15f,  21f,  27f },
            new[] { 37f, 67f, 109f, 149f, 193f, 241f },
        };
        static readonly float[][] ErPatGain = Normalise(new[]
        {
            new[] { 1.00f, 0.80f, 0.62f, 0.46f, 0.32f, 0.20f },
            new[] { 0.55f, 0.85f, 0.75f, 0.62f, 0.50f, 0.40f },
            new[] { 1.00f, 0.75f, 0.55f, 0.40f, 0.28f, 0.18f },
            new[] { 1.00f, 0.85f, 0.70f, 0.55f, 0.42f, 0.30f },
            new[] { 1.00f, 0.80f, 0.65f, 0.52f, 0.42f, 0.32f },
        });

        static float[][] Normalise(float[][] g)
        {
            foreach (var row in g)
            {
                float sum = 0f;
                foreach (var v in row) sum += v;
                for (int i = 0; i < row.Length; i++) row[i] /= sum;
            }
            return g;
        }

        static float ErSizeOf(int v) => 0.5f * MathF.Pow(4f, v / 100f);      // 0.5x .. 2.0x

        // Smoothed tap delays (samples) and gains, so pattern / size changes glide
        readonly float[] _erTapL = new float[ErTaps];
        readonly float[] _erTapR = new float[ErTaps];
        readonly float[] _erGain = new float[ErTaps];

        float ErTapTarget(bool right, int t)
        {
            int p = Math.Clamp(ErPattern, 0, 4);
            float ms = (right ? ErPatMsR : ErPatMsL)[p][t] * ErSizeOf(ErSize);
            return MathF.Max(1f, ms * _sr / 1000f);
        }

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
                    // Mid-band RT60; Bass Mult and Damping scale the low and
                    // high bands from it (see Rt60).
                    float dec = value / 100f * 0.95f;
                    if (dec <= 0.001f) return "Short";
                    return FormatTime(Rt60(dec, 1f));
                }

                case "Bass Mult":
                {
                    float dec = Decay / 100f * 0.95f;
                    if (dec <= 0.001f) return BassMultOf(value).ToString("0.00", Inv) + "x";
                    float m = EffectiveMult(dec, BassExponent(value));
                    string s = m.ToString("0.00", Inv) + "x";
                    return s + " (" + FormatTime(Rt60(dec, m)) + ")";
                }

                case "Crossover":
                    return FormatHz(CrossoverHz(value));

                case "Damping":
                {
                    float dec = Decay / 100f * 0.95f;
                    if (dec <= 0.001f) return DampMultOf(value).ToString("0.00", Inv) + "x";
                    float m = EffectiveMult(dec, TrebleExponent(value));
                    string s = m.ToString("0.00", Inv) + "x";
                    return s + " (" + FormatTime(Rt60(dec, m)) + ")";
                }

                case "Damp Freq":
                    return FormatHz(DampFreqHz(value));

                case "Wet Low Cut":
                    return value <= 0 ? "Off" : FormatHz(WetLowCutHz(value));

                case "Diffusion":
                    return value.ToString(Inv) + "%";

                case "ER Size":
                    return ((int)MathF.Round(ErSizeOf(value) * 100f)).ToString(Inv) + "%";

                case "Wet High Cut":
                    return value >= 100 ? "Off" : FormatHz(WetHighCutHz(value));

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

        // RT60 readout.  The tank loop gain is dec^4 per circuit (dec twice per
        // tank), giving T = 3 * loopSec / (-4 * log10(dec)), scaled by the band
        // multiplier m.  The tank allpasses add a tail of their own (about
        // 1.72 s at Size 100%, scaling with Size) whatever Decay is, combined
        // as a root-sum-square.  Fitted to a ReBuzz render (v2.5.0 test song):
        // predicted 2.28 / 4.99 / 3.76 s against measured 2.28 / 4.99 / 3.76 s.
        const float AllpassTailSec = 1.72f;

        float Rt60(float dec, float m)
        {
            float t = 3f * TankLoopSec * Size / 100f / (-4f * MathF.Log10(dec)) * m;
            // The allpass tail lengthens with the tank allpass gain: an allpass
            // loop decays at log(1/g) per pass, so scale from the calibrated
            // g = 0.70 (Diffusion 100).
            float g = TankDiff1(Diffusion / 100f);
            float k = AllpassTailSec * Size / 100f * MathF.Log(1f / 0.70f) / MathF.Log(1f / g);
            return MathF.Sqrt(t * t + k * k);
        }

        // Diffusion d (0..1) -> allpass gains.  Input diffusers scale fully
        // (0 = plain delays: a grainy onset of discrete echoes); tank diffusers
        // only down to half, so the tail stays smooth.  All allpasses have unity
        // magnitude, so the level does not change with Diffusion.
        static float InDiff1(float d)   => 0.70f * d;
        static float InDiff2(float d)   => 0.60f * d;
        static float TankDiff1(float d) => 0.70f * (0.5f + 0.5f * d);
        static float TankDiff2(float d) => 0.50f * (0.5f + 0.5f * d);

        static float BassMultOf(int v) => 0.5f + v * 0.05f;
        static float DampMultOf(int v) => 1f - v * 0.008f;              // 1.00x .. 0.20x
        static float DampFreqHz(int v) => 1000f * MathF.Pow(12f, v / 100f);  // 1–12 kHz
        static float WetLowCutHz(int v)  => 20f * MathF.Pow(50f, v / 100f);   // 20 Hz–1 kHz
        static float WetHighCutHz(int v) => 1000f * MathF.Pow(20f, v / 100f); // 1–20 kHz

        // Off positions: the low cut parks at 5 Hz (inaudible, also blocks the
        // anti-denormal DC); the high cut parks at its ceiling and is bypassed
        // once it gets there.
        float WetLowCutTarget()  => WetLowCut <= 0 ? 5f : WetLowCutHz(WetLowCut);
        float WetHighCutTarget() => WetHighCut >= 100 ? WetHighCutCeil() : MathF.Min(WetHighCutHz(WetHighCut), WetHighCutCeil());
        float WetHighCutCeil()   => _sr * 0.45f;

        // RBJ second-order Butterworth (Q = 0.7071) low-pass or high-pass.
        static void Pass(bool highPass, float hz, int sr,
                         out float b0, out float b1, out float b2, out float a1, out float a2)
        {
            float w  = MathF.Tau * hz / sr;
            float cs = MathF.Cos(w);
            float al = MathF.Sin(w) * 0.70710678f;      // sin(w) / (2Q), Q = 1/sqrt2
            float a0 = 1f + al;
            if (highPass)
            {
                b0 = (1f + cs) * 0.5f / a0; b1 = -(1f + cs) / a0; b2 = b0;
            }
            else
            {
                b0 = (1f - cs) * 0.5f / a0; b1 = (1f - cs) / a0;  b2 = b0;
            }
            a1 = -2f * cs / a0;
            a2 = (1f - al) / a0;
        }
        static float CrossoverHz(int v) => 100f * MathF.Pow(10f, v / 100f);

        // Per-tank decay is dec (cross-feed) x dec x shelf.  For the low band to
        // decay m times longer its per-tank gain must be dec^(2/m), so the
        // shelf's DC gain is dec^(2/m - 1) / dec.  The shelf is a second-order
        // RBJ low shelf with slope 1 (monotonic, no overshoot), so the loop
        // gain at any frequency stays between dec^2 and dec^(2/m) <= 1.
        static float BassExponent(int v) => 2f / BassMultOf(v) - 1f;

        // Damping works the same way at the top: high-shelf HF gain is
        // dec^(2/m - 2), so the high band's RT60 is m times the mid RT60.
        // Expressed as the same Pow(dec, e) / dec form as Bass Mult.
        static float TrebleExponent(int v) => 2f / DampMultOf(v) - 1f;

        // RBJ shelf (slope 1, monotonic).  high = false: low shelf.
        static void Shelf(bool high, float gain, float hz, int sr,
                          out float b0, out float b1, out float b2, out float a1, out float a2)
        {
            float A  = MathF.Sqrt(gain);
            float w  = MathF.Tau * MathF.Min(hz, sr * 0.45f) / sr;
            float cs = MathF.Cos(w);
            float sa = 2f * MathF.Sqrt(A) * (MathF.Sin(w) * 0.5f * MathF.Sqrt(2f));
            float sg = high ? -1f : 1f;                 // flips the (A-1) cos terms
            float a0 = (A + 1f) + sg * (A - 1f) * cs + sa;
            b0 = A * ((A + 1f) - sg * (A - 1f) * cs + sa) / a0;
            b1 = 2f * sg * A * ((A - 1f) - sg * (A + 1f) * cs) / a0;
            b2 = A * ((A + 1f) - sg * (A - 1f) * cs - sa) / a0;
            a1 = -2f * sg * ((A - 1f) + sg * (A + 1f) * cs) / a0;
            a2 = ((A + 1f) + sg * (A - 1f) * cs - sa) / a0;
        }

        // Shelf gain limits.  A deeper shelf spreads its slope across several
        // octaves and starts changing the mid-band decay, so cuts stop at
        // -30 dB per pass and bass boosts at +18 dB.  At low Decay settings the
        // extreme ratios are therefore softened (the readouts show the real value).
        const float ShelfMin = 0.03f, ShelfMax = 8f;

        static float ShelfGain(float decT, float expo) =>
            decT < 1e-3f ? 1f : Math.Clamp(MathF.Pow(decT, expo) / decT, ShelfMin, ShelfMax);

        // The band RT60 multiplier actually achieved once the limits apply.
        static float EffectiveMult(float dec, float expo)
        {
            float g = ShelfGain(dec, expo);
            float l = 2f * MathF.Log(dec);
            return l / (l + MathF.Log(g));
        }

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

            _erBufLen = (int)(_sr * ErMaxMs / 1000f) + 8;
            _erBufL   = new float[_erBufLen];
            _erBufR   = new float[_erBufLen];
            _erWr     = 0;
            for (int i = 0; i < ErTaps; i++)
            {
                _erTapL[i] = MathF.Floor(ErTapTarget(false, i));
                _erTapR[i] = MathF.Floor(ErTapTarget(true, i));
                _erGain[i] = ErPatGain[Math.Clamp(ErPattern, 0, 4)][i];
            }

            _hL1 = _hL2 = _hR1 = _hR2 = 0f;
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
            _inGainC = freeze ? 0f : 1f;
            _bassExpC = BassExponent(BassMult);
            _trebExpC = TrebleExponent(Damping);
            _wlcL1 = _wlcL2 = _wlcR1 = _wlcR2 = 0f;
            _whcL1 = _whcL2 = _whcR1 = _whcR2 = 0f;
            _wlcHz = WetLowCutTarget();
            _whcHz = WetHighCutTarget();
            _diffC = Diffusion / 100f;
        }

        float PreDelaySamplesTarget() =>
            Math.Clamp(PreDelayMs * _sr / 1000f, 0f, _sr / 2f);

        // ── DSP helpers ───────────────────────────────────────────────────────

        // Read the early-reflection ring at a (possibly fractional) delay.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        float ErRead(float[] buf, float delay)
        {
            int   d = (int)delay;
            float f = delay - d;
            int   i = _erWr - d; if (i < 0) i += _erBufLen;
            float a = buf[i];
            if (f == 0f) return a;
            int   j = i - 1; if (j < 0) j += _erBufLen;
            return a + f * (buf[j] - a);
        }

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
            float inGInc   = ((freeze ? 0f : 1f) - _inGainC) * invN;
            float diffT    = Diffusion / 100f;
            float diffInc  = (diffT - _diffC) * invN;

            // Early reflection taps and gains glide to the selected pattern/size.
            // Settled taps sit on whole samples (exact reads, and identical to
            // the pre-v2.7 Hall pattern at 100%).
            {
                float k = BlockCoef(n, 0.03f, _sr);
                float[] gT = ErPatGain[Math.Clamp(ErPattern, 0, 4)];
                for (int t = 0; t < ErTaps; t++)
                {
                    float tl = ErTapTarget(false, t), tr = ErTapTarget(true, t);
                    _erTapL[t] += (tl - _erTapL[t]) * k;
                    _erTapR[t] += (tr - _erTapR[t]) * k;
                    if (MathF.Abs(tl - _erTapL[t]) < 0.5f) _erTapL[t] = MathF.Floor(tl);
                    if (MathF.Abs(tr - _erTapR[t]) < 0.5f) _erTapR[t] = MathF.Floor(tr);
                    _erGain[t] += (gT[t] - _erGain[t]) * k;
                    if (MathF.Abs(gT[t] - _erGain[t]) < 1e-5f) _erGain[t] = gT[t];
                }
            }
            // Bass Mult low shelf: coefficients once per block from the
            // smoothed exponent and this block's target decay.
            float bassExpT = BassExponent(BassMult);
            _bassExpC += (bassExpT - _bassExpC) * BlockCoef(n, 0.05f, _sr);
            if (MathF.Abs(bassExpT - _bassExpC) < 1e-4f) _bassExpC = bassExpT;
            Shelf(false, ShelfGain(decT, _bassExpC), CrossoverHz(Crossover), _sr,
                  out float sb0, out float sb1, out float sb2, out float sa1, out float sa2);

            // Damping high shelf: same scheme.
            float trebExpT = TrebleExponent(Damping);
            _trebExpC += (trebExpT - _trebExpC) * BlockCoef(n, 0.05f, _sr);
            if (MathF.Abs(trebExpT - _trebExpC) < 1e-4f) _trebExpC = trebExpT;
            Shelf(true, ShelfGain(decT, _trebExpC), DampFreqHz(DampFreq), _sr,
                  out float hb0, out float hb1, out float hb2, out float ha1, out float ha2);

            // Wet EQ: cutoffs glide in the log domain, coefficients per block.
            float eqK = BlockCoef(n, 0.03f, _sr);
            _wlcHz = MathF.Exp(MathF.Log(_wlcHz) + (MathF.Log(WetLowCutTarget()) - MathF.Log(_wlcHz)) * eqK);
            _whcHz = MathF.Exp(MathF.Log(_whcHz) + (MathF.Log(WetHighCutTarget()) - MathF.Log(_whcHz)) * eqK);
            if (MathF.Abs(_whcHz - WetHighCutTarget()) < 1f) _whcHz = WetHighCutTarget();
            bool hcBypass = WetHighCut >= 100 && _whcHz >= WetHighCutCeil() - 1f;
            Pass(true,  _wlcHz, _sr, out float lb0, out float lb1, out float lb2, out float la1, out float la2);
            Pass(false, _whcHz, _sr, out float pb0, out float pb1, out float pb2, out float pa1, out float pa2);

            // LFO: rate 0 → 5 Hz, depth 0 → 20 samples
            float lfoInc   = ModRate  / 100f * 5f * MathF.Tau / _sr;
            float lfoDepth = ModDepth / 100f * MaxModSamples;

            float hpAlpha = 1f - MathF.Exp(-MathF.Tau * LowCutHz(LowCut) / _sr);

            // Output gain for the 14 taps, matched to the v2.1 loudness so
            // presets and mixes keep their level.
            const float kOut = 0.18f;
            // Tiny DC offset keeps decaying delay lines out of the denormal range. It goes in
            // at the pre-delay, ahead of the input diffusers (v2.7.1): fed silence, an allpass
            // with a gain above 0.5 never reaches zero in float, it sticks at the smallest
            // denormal, and every sample through it then costs many times the normal amount.
            // The allpasses pass DC at unity, so the tank still gets the same offset.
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
                _inGainC += inGInc;
                _diffC   += diffInc;
                float gIn1 = InDiff1(_diffC),   gIn2 = InDiff2(_diffC);
                float gTk1 = TankDiff1(_diffC), gTk2 = TankDiff2(_diffC);

                float dec  = _decC;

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
                for (int t = 0; t < ErTaps; t++)
                {
                    erL += ErRead(_erBufL, _erTapL[t]) * _erGain[t];
                    erR += ErRead(_erBufR, _erTapR[t]) * _erGain[t];
                }
                _erWr = _erWr + 1 < _erBufLen ? _erWr + 1 : 0;

                // Stereo pre-delay (write first so 0 ms reads the current sample)
                _preL.Write(w, filtL * _inGainC + AntiDenorm);
                _preR.Write(w, filtR * _inGainC + AntiDenorm);
                float sigL = _preL.Read(w, _preCur);
                float sigR = _preR.Read(w, _preCur);

                // Separate input diffusion per channel
                sigL = AP(ln[DiffL + 0], w, sigL, gIn1, len[DiffL + 0]);
                sigL = AP(ln[DiffL + 1], w, sigL, gIn1, len[DiffL + 1]);
                sigL = AP(ln[DiffL + 2], w, sigL, gIn2, len[DiffL + 2]);
                sigL = AP(ln[DiffL + 3], w, sigL, gIn2, len[DiffL + 3]);

                sigR = AP(ln[DiffR + 0], w, sigR, gIn1, len[DiffR + 0]);
                sigR = AP(ln[DiffR + 1], w, sigR, gIn1, len[DiffR + 1]);
                sigR = AP(ln[DiffR + 2], w, sigR, gIn2, len[DiffR + 2]);
                sigR = AP(ln[DiffR + 3], w, sigR, gIn2, len[DiffR + 3]);

                // Tank delay outputs for this sample (also the cross-feed taps)
                float dL2 = ln[DL2].Read(w, len[DL2]);
                float dR2 = ln[DR2].Read(w, len[DR2]);

                // Left tank
                // True stereo: Dattorro's left output taps mostly come from the
                // RIGHT tank (and vice versa), so the left input feeds the right
                // tank and the right input the left tank.  Fixed in v2.5.1 (the
                // v2.5.0 render showed a hard-left source emerging on the right).
                float aL1 = AP(ln[ApL1], w, sigR + dec * dR2, gTk1, len[ApL1] + modL);
                float dL1 = ln[DL1].Read(w, len[DL1]);
                ln[DL1].Write(w, aL1);
                float hiL = hb0 * dL1 + _hL1;                   // high shelf (DF2T)
                _hL1 = hb1 * dL1 - ha1 * hiL + _hL2;
                _hL2 = hb2 * dL1 - ha2 * hiL;
                float bandL = sb0 * hiL + _sL1;                 // low shelf (DF2T)
                _sL1 = sb1 * hiL - sa1 * bandL + _sL2;
                _sL2 = sb2 * hiL - sa2 * bandL;
                bandL *= dec;
                float aL2 = AP(ln[ApL2], w, bandL, gTk2, len[ApL2]);
                ln[DL2].Write(w, aL2);

                // Right tank
                float aR1 = AP(ln[ApR1], w, sigL + dec * dL2, gTk1, len[ApR1] + modR);
                float dR1 = ln[DR1].Read(w, len[DR1]);
                ln[DR1].Write(w, aR1);
                float hiR = hb0 * dR1 + _hR1;                   // high shelf (DF2T)
                _hR1 = hb1 * dR1 - ha1 * hiR + _hR2;
                _hR2 = hb2 * dR1 - ha2 * hiR;
                float bandR = sb0 * hiR + _sR1;                 // low shelf (DF2T)
                _sR1 = sb1 * hiR - sa1 * bandR + _sR2;
                _sR2 = sb2 * hiR - sa2 * bandR;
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

                // Wet signal (late tail + early reflections) → wet EQ
                float early = _earlyC;
                float eL = wL + erL * early;
                float eR = wR + erR * early;

                float yL = lb0 * eL + _wlcL1;                   // low cut (HP)
                _wlcL1 = lb1 * eL - la1 * yL + _wlcL2;
                _wlcL2 = lb2 * eL - la2 * yL;
                float yR = lb0 * eR + _wlcR1;
                _wlcR1 = lb1 * eR - la1 * yR + _wlcR2;
                _wlcR2 = lb2 * eR - la2 * yR;

                if (!hcBypass)                                  // high cut (LP)
                {
                    float zL = pb0 * yL + _whcL1;
                    _whcL1 = pb1 * yL - pa1 * zL + _whcL2;
                    _whcL2 = pb2 * yL - pa2 * zL;
                    float zR = pb0 * yR + _whcR1;
                    _whcR1 = pb1 * yR - pa1 * zR + _whcR2;
                    _whcR2 = pb2 * yR - pa2 * zR;
                    yL = zL; yR = zR;
                }

                // Mix
                float wet = _wetC, dry = _dryC;
                output[i].L = inL * dry + yL * wet;
                output[i].R = inR * dry + yR * wet;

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
            _inGainC = freeze ? 0f : 1f;
            _diffC   = diffT;

            // Flush input filter states that have decayed into denormal range
            if (MathF.Abs(_hpL) < 1e-20f) _hpL = 0f;
            if (MathF.Abs(_hpR) < 1e-20f) _hpR = 0f;

            return true;
        }
    }
}
