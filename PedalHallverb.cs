// PedalHallverb.cs — Pedal Hallverb stereo reverb for ReBuzz
//
// Algorithm: Freeverb-style Schroeder reverb
//   • 8 parallel feedback comb filters per channel, one-pole HF damping in each
//   • 4 series allpass filters per channel for diffusion
//   • Stereo spread via a 23-sample offset between L/R comb networks
//   • Optional pre-delay up to 100 ms
//
// IMPORTANT: channels are initialised lazily on the first Work() call.
// host.MasterInfo.SamplesPerSec is not valid during construction
// (Buzz graph is not ready at that point — same pattern as PeerCtrl).
//
// Build:  dotnet build PedalHallverb.csproj -c Release
// Deploy: copy "Pedal Hallverb.NET.dll" → C:\Program Files\ReBuzz\Gear\Effects\

using Buzz.MachineInterface;
using System;

namespace WDE.PedalHallverb
{
    // =========================================================================
    // Allpass filter — proper Schroeder all-pass, |H(e^jω)| = 1 for all ω.
    //   H(z) = (g + z^-m) / (1 + g·z^-m)
    //   DC gain = (g+1)/(1+g) = 1  ← flat, no level change with Diffusion knob
    // =========================================================================
    sealed class Allpass
    {
        readonly float[] buf;
        int pos;
        public float Coeff = 0.5f;

        public Allpass(int delaySamples)
        {
            buf = new float[Math.Max(2, delaySamples)];
        }

        public float Tick(float x)
        {
            float d  = buf[pos];        // read delayed sample
            float v  = x - d * Coeff;  // subtract attenuated delayed from input
            buf[pos] = v;
            if (++pos >= buf.Length) pos = 0;
            return d + v * Coeff;       // H(z) = (g + z^-m) / (1 + g·z^-m)
        }
    }

    // =========================================================================
    // Feedback comb filter with one-pole lowpass in the feedback loop.
    //   SetLen()      — only method that clears the buffer (only on length change)
    //   SetFeedback() — pure coefficient update, never clears buffer
    //   SetDamp()     — pure coefficient update, never clears buffer
    // =========================================================================
    sealed class Comb
    {
        readonly float[] buf;
        readonly int     maxLen;
        int   pos, len;
        float damp, fb, y1;

        public int Len => len;

        public Comb(int maxLen)
        {
            this.maxLen = maxLen;
            buf = new float[maxLen];
            len = maxLen;
        }

        public void SetLen(int l)
        {
            l = Math.Clamp(l, 2, maxLen);
            if (l == len) return;           // length unchanged → no buffer clear
            len = l;
            pos = 0; y1 = 0f;
            Array.Clear(buf, 0, buf.Length);
        }

        public void SetFeedback(float f) => fb   = Math.Clamp(f, 0f, 0.97f);
        public void SetDamp    (float d) => damp = Math.Clamp(d, 0f, 1f);

        public float Tick(float x)
        {
            float output = buf[pos];
            y1 = output * (1f - damp) + y1 * damp;   // one-pole LP in feedback
            buf[pos] = x + y1 * fb;
            if (++pos >= len) pos = 0;
            return output;
        }
    }

    // =========================================================================
    // One complete Schroeder reverb network (one instance per stereo channel).
    //   FixedGain normalises 8 combs so that steady-state output ≈ input level.
    // =========================================================================
    sealed class ReverbChannel
    {
        // Freeverb reference delay lengths at 44 100 Hz (mutually prime)
        static readonly int[] CombBase = { 1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617 };
        static readonly int[] ApBase   = {  556,  441,  341,  225 };

        // Normalises the sum of 8 combs so steady-state level ≈ input.
        // With fb≈0.88: steady-state per comb ≈ input/(1-fb) ≈ 8.3x.
        // 8 combs × 8.3 × FixedGain ≈ 1.0  →  FixedGain ≈ 0.015
        const float FixedGain = 0.015f;

        readonly Comb[]    combs = new Comb[8];
        readonly Allpass[] aps   = new Allpass[4];
        readonly float     srScale;
        readonly int       spread;

        public ReverbChannel(float sampleRate, int stereoSpread)
        {
            srScale = sampleRate / 44100f;
            spread  = stereoSpread;

            // Allocate buffers for the largest room scale (1.5×) plus headroom
            for (int i = 0; i < 8; i++)
                combs[i] = new Comb((int)((CombBase[i] + spread) * srScale * 1.6f) + 8);

            for (int i = 0; i < 4; i++)
                aps[i] = new Allpass((int)(ApBase[i] * srScale) + 2);
        }

        // Resize comb delay lines. Only clears buffers when length actually changes.
        public void SetRoomScale(float roomScale)
        {
            for (int i = 0; i < 8; i++)
            {
                int l = Math.Max(2, (int)((CombBase[i] + spread) * srScale * roomScale));
                combs[i].SetLen(l);
            }
        }

        // Update decay & damping — never clears comb buffers → tail is uninterrupted
        public void SetDecayAndDamp(float decaySec, float damp, float sr)
        {
            for (int i = 0; i < 8; i++)
            {
                // RT-60 formula: g = 10^(−3·D / (sr·T60))
                float fb = MathF.Pow(10f, -3f * combs[i].Len / (sr * MathF.Max(0.05f, decaySec)));
                combs[i].SetFeedback(fb);
                combs[i].SetDamp(damp);
            }
        }

        // Update allpass coefficients — never clears buffers
        public void SetDiffusion(float diffusion)
        {
            float c = Math.Clamp(0.30f + diffusion * 0.40f, 0f, 0.95f);
            for (int i = 0; i < 4; i++)
                aps[i].Coeff = c;
        }

        public float Tick(float x)
        {
            float sum = 0f;
            for (int i = 0; i < 8; i++)
                sum += combs[i].Tick(x);

            float v = sum * FixedGain;
            for (int i = 0; i < 4; i++)
                v = aps[i].Tick(v);

            return v;
        }
    }

    // =========================================================================
    // ReBuzz managed effect machine
    // =========================================================================
    [MachineDecl(
        Name        = "Pedal Hallverb",
        ShortName   = "PedalHV",
        Author      = "WDE",
        MaxTracks   = 0,
        InputCount  = 1,
        OutputCount = 1)]
    public class PedalHallverbMachine : IBuzzMachine
    {
        readonly IBuzzMachineHost host;

        // ── DSP state — null until first Work() when sr is valid ─────────────
        ReverbChannel chanL, chanR;
        float[]       pdBufL, pdBufR;
        int           pdPos;
        float         sr;           // sample rate when channels were created

        bool dirtyRoom   = true;
        bool dirtyCoeffs = true;

        // ── Parameters ───────────────────────────────────────────────────────

        int _preDelay = 30;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 30,
            Name        = "Pre Delay",
            Description = "Pre-delay before reverb onset (0–100 ms)")]
        public int PreDelayMs
        {
            get => _preDelay;
            set => _preDelay = value;
        }

        int _decay = 2500;
        [ParameterDecl(MinValue = 100, MaxValue = 6000, DefValue = 2500,
            Name        = "Decay Time",
            Description = "Reverb RT-60 decay time in ms (100–6000)")]
        public int DecayTimeMs
        {
            get => _decay;
            set { _decay = value; dirtyCoeffs = true; }
        }

        int _room = 75;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 75,
            Name        = "Room Size",
            Description = "Scales all comb delay lengths — larger = more spacious (0–100)")]
        public int RoomSize
        {
            get => _room;
            set { _room = value; dirtyRoom = true; dirtyCoeffs = true; }
        }

        int _damp = 35;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 35,
            Name        = "Damping",
            Description = "HF absorption in feedback — higher = darker, warmer tail (0–100)")]
        public int Damping
        {
            get => _damp;
            set { _damp = value; dirtyCoeffs = true; }
        }

        int _diff = 75;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 75,
            Name        = "Diffusion",
            Description = "Allpass diffusion — higher = denser, smoother reverb onset (0–100)")]
        public int Diffusion
        {
            get => _diff;
            set { _diff = value; dirtyCoeffs = true; }
        }

        int _width = 90;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 90,
            Name        = "Width",
            Description = "Stereo spread of reverb tail (0 = mono, 100 = full stereo)")]
        public int Width
        {
            get => _width;
            set => _width = value;
        }

        int _wet = 70;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 70,
            Name        = "Wet Level",
            Description = "Reverb (wet) output level % (0–100)")]
        public int WetLevel
        {
            get => _wet;
            set => _wet = value;
        }

        int _dry = 100;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 100,
            Name        = "Dry Level",
            Description = "Direct (dry) signal level % (0–100)")]
        public int DryLevel
        {
            get => _dry;
            set => _dry = value;
        }

        // ── Constructor ──────────────────────────────────────────────────────
        // NOTE: Do NOT access host.MasterInfo.SamplesPerSec here.
        // The Buzz graph is not ready at construction time and will return 0,
        // making all delay lines 2 samples long (no reverb). Channels are
        // created lazily in EnsureInitialised() on the first Work() call.

        public PedalHallverbMachine(IBuzzMachineHost host)
        {
            this.host = host;
        }

        // ── Lazy initialisation ──────────────────────────────────────────────

        void EnsureInitialised()
        {
            float newSr = host.MasterInfo.SamplesPerSec;

            // Reinitialise if first call or sample rate changed
            if (chanL != null && newSr == sr) return;

            sr = newSr;

            int pdMax = Math.Max(8, (int)(sr * 0.110f) + 4);
            pdBufL = new float[pdMax];
            pdBufR = new float[pdMax];
            pdPos  = 0;

            chanL = new ReverbChannel(sr, 0);
            chanR = new ReverbChannel(sr, 23);

            dirtyRoom = dirtyCoeffs = true;
            ApplyAll();
        }

        // ── Parameter application ────────────────────────────────────────────

        void ApplyAll()
        {
            float roomScale = 0.50f + _room * 0.010f;  // 0.50 – 1.50
            chanL.SetRoomScale(roomScale);
            chanR.SetRoomScale(roomScale);
            ApplyCoefficients();
            dirtyRoom = false;
        }

        void ApplyCoefficients()
        {
            float decaySec = _decay * 0.001f;           // 0.10 – 6.00 s
            float damp     = _damp  * 0.0085f;          // 0.00 – 0.85
            float diff     = _diff  * 0.010f;           // 0.00 – 1.00

            chanL.SetDecayAndDamp(decaySec, damp, sr);
            chanR.SetDecayAndDamp(decaySec, damp, sr);
            chanL.SetDiffusion(diff);
            chanR.SetDiffusion(diff);
            dirtyCoeffs = false;
        }

        // ── Audio processing ─────────────────────────────────────────────────

        public bool Work(Sample[] output, Sample[] input, int n, WorkModes mode)
        {
            // Lazy init — must be first so sr and channels are valid
            EnsureInitialised();

            // Apply any pending parameter changes without clearing reverb buffers
            if (dirtyRoom)        ApplyAll();
            else if (dirtyCoeffs) ApplyCoefficients();

            float wet   = _wet   * 0.01f;
            float dry   = _dry   * 0.01f;
            float width = _width * 0.01f;

            bool  hasInput = (mode != WorkModes.WM_NOIO) && (input != null);
            int   pdLen    = pdBufL.Length;
            int   pdDelay  = Math.Min((int)(sr * _preDelay * 0.001f), pdLen - 1);

            for (int s = 0; s < n; s++)
            {
                float inL = hasInput ? input[s].L : 0f;
                float inR = hasInput ? input[s].R : 0f;

                // ── Pre-delay ─────────────────────────────────────────────
                int   rdPos = (pdPos - pdDelay + pdLen) % pdLen;
                float dL    = pdBufL[rdPos];
                float dR    = pdBufR[rdPos];
                pdBufL[pdPos] = inL;
                pdBufR[pdPos] = inR;
                pdPos = (pdPos + 1) % pdLen;

                // ── Mono feed → two detuned reverb networks ───────────────
                // Summing L+R prevents comb cancellation on panned sources
                float mono = (dL + dR) * 0.5f;
                float revL = chanL.Tick(mono);
                float revR = chanR.Tick(mono);

                // ── Stereo width blend ────────────────────────────────────
                // width=1.0: pure L/R (no gain loss)    width=0.0: mono
                float wL = revL * (0.5f + width * 0.5f) + revR * (0.5f - width * 0.5f);
                float wR = revR * (0.5f + width * 0.5f) + revL * (0.5f - width * 0.5f);

                // ── Dry/Wet mix ───────────────────────────────────────────
                output[s].L = inL * dry + wL * wet;
                output[s].R = inR * dry + wR * wet;
            }

            return true;    // always true so the reverb tail rings out with no input
        }
    }
}
