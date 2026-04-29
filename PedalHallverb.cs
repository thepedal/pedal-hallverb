// PedalHallverb.cs — Pedal Hallverb stereo reverb for ReBuzz
//
// Algorithm: Freeverb-style Schroeder reverb (8 parallel comb + 4 series allpass per channel)
//
// CPU optimisations vs previous version:
//   • All DSP state stored as flat float[] arrays directly in the machine class —
//     no Comb/Allpass/ReverbChannel object graphs, no virtual dispatch in the hot path.
//   • Static inline helper methods (same pattern as Pedal Plate) the JIT can inline.
//   • Per-block scalar pre-computation — width blend factors, pdDelay etc computed
//     once per Work() call, not once per sample.
//   • WM_NOIO handled with a branch outside the sample loop, not inside it.
//   • Pre-delay pointer wrap uses subtraction + conditional add, not integer modulo.
//   • Comb LP state stored as precomputed (1-damp) factor so the hot path is
//     two multiplies instead of a subtract-then-multiply.
//
// Build:  dotnet build PedalHallverb.csproj -c Release
// Deploy: copy "Pedal Hallverb.NET.dll" → C:\Program Files\ReBuzz\Gear\Effects\

using Buzz.MachineInterface;
using System;

namespace WDE.PedalHallverb
{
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

        // ── Parameters ───────────────────────────────────────────────────────

        int _preDelay = 30;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 30,
            Name = "Pre Delay", Description = "Pre-delay before reverb onset (0–100 ms)")]
        public int PreDelayMs
        {
            get => _preDelay;
            set => _preDelay = value;
        }

        int _decay = 2500;
        [ParameterDecl(MinValue = 100, MaxValue = 6000, DefValue = 2500,
            Name = "Decay Time", Description = "Reverb RT-60 decay time in ms (100–6000)")]
        public int DecayTimeMs
        {
            get => _decay;
            set { _decay = value; _dirtyCoeffs = true; }
        }

        int _room = 75;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 75,
            Name = "Room Size", Description = "Scales all comb delay lengths (0–100)")]
        public int RoomSize
        {
            get => _room;
            set { _room = value; _dirtyRoom = true; }
        }

        int _damp = 35;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 35,
            Name = "Damping", Description = "HF absorption in feedback — higher = darker tail (0–100)")]
        public int Damping
        {
            get => _damp;
            set { _damp = value; _dirtyCoeffs = true; }
        }

        int _diff = 75;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 75,
            Name = "Diffusion", Description = "Allpass diffusion — higher = denser onset (0–100)")]
        public int Diffusion
        {
            get => _diff;
            set { _diff = value; _dirtyCoeffs = true; }
        }

        int _width = 90;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 90,
            Name = "Width", Description = "Stereo spread of reverb tail (0 = mono, 100 = full stereo)")]
        public int Width { get; set; } = 90;

        int _wet = 70;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 70,
            Name = "Wet Level", Description = "Reverb (wet) output level % (0–100)")]
        public int WetLevel { get; set; } = 70;

        int _dry = 100;
        [ParameterDecl(MinValue = 0, MaxValue = 100, DefValue = 100,
            Name = "Dry Level", Description = "Direct (dry) signal level % (0–100)")]
        public int DryLevel { get; set; } = 100;

        // ── DSP state — flat arrays, no object indirection ───────────────────

        // Freeverb comb delay lengths at 44100 Hz (mutually prime)
        static readonly int[] CombBase = { 1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617 };
        // Freeverb allpass delay lengths at 44100 Hz
        static readonly int[] ApBase   = {  556,  441,  341,  225 };

        // Comb filter buffers: [0..7] = left channel, [8..15] = right channel
        float[][] _cBuf = new float[16][];
        int[]     _cPos = new int  [16];
        int[]     _cLen = new int  [16];
        // Per-comb coefficients: feedback gain and LP state
        float[]   _cFb  = new float[16];
        float[]   _cDmp = new float[16];   // damp   (fraction kept from delayed sample)
        float[]   _cDp1 = new float[16];   // 1-damp (fraction kept from new sample)
        float[]   _cY1  = new float[16];   // LP state

        // Allpass filter buffers: [0..3] = left, [4..7] = right
        float[][] _aBuf = new float[8][];
        int[]     _aPos = new int  [8];
        float     _aCoeff;                 // shared coefficient (same for all 8)

        // Pre-delay
        float[] _pdBufL, _pdBufR;
        int     _pdPos;

        float _sr;
        bool  _dirtyRoom   = true;
        bool  _dirtyCoeffs = true;

        // Silence detection — tracks peak wet output with fast attack / slow decay.
        // When _tailLevel drops below threshold with no input, Work() returns false
        // so ReBuzz stops calling us and CPU usage falls to zero.
        float _tailLevel = 0f;

        // ── Constructor ──────────────────────────────────────────────────────
        // NOTE: host.MasterInfo.SamplesPerSec is not valid here — lazy init in Work().

        public PedalHallverbMachine(IBuzzMachineHost host)
        {
            this.host = host;
        }

        // ── Lazy initialisation ──────────────────────────────────────────────

        void Init()
        {
            _sr = host.MasterInfo.SamplesPerSec;

            float srScale  = _sr / 44100f;
            float roomScale = 0.50f + _room * 0.010f;   // 0.50 – 1.50
            int   maxRoom  = (int)(srScale * 1.6f * 1);  // pre-factor for alloc headroom

            // Allocate comb buffers (L = indices 0–7, R = 8–15; R spread = +23 samples)
            for (int i = 0; i < 8; i++)
            {
                int maxLen = (int)((CombBase[i]     ) * srScale * 1.6f) + 8;
                int maxLenR= (int)((CombBase[i] + 23) * srScale * 1.6f) + 8;
                _cBuf[i]   = new float[maxLen];
                _cBuf[i+8] = new float[maxLenR];
                _cPos[i] = _cPos[i+8] = 0;
                _cY1 [i] = _cY1 [i+8] = 0f;
            }

            // Allocate allpass buffers (L = indices 0–3, R = 4–7)
            for (int i = 0; i < 4; i++)
            {
                int len = (int)(ApBase[i] * srScale) + 2;
                _aBuf[i]   = new float[len];
                _aBuf[i+4] = new float[len];
                _aPos[i] = _aPos[i+4] = 0;
            }

            // Pre-delay: max 110 ms
            int pdMax = Math.Max(8, (int)(_sr * 0.110f) + 4);
            _pdBufL = new float[pdMax];
            _pdBufR = new float[pdMax];
            _pdPos  = 0;

            _dirtyRoom   = true;
            _dirtyCoeffs = true;
            ApplyRoomSize();
            ApplyCoefficients();
        }

        // ── Parameter application ────────────────────────────────────────────

        // Updates comb delay lengths. Only clears a buffer when its length changes.
        void ApplyRoomSize()
        {
            float srScale   = _sr / 44100f;
            float roomScale = 0.50f + _room * 0.010f;

            for (int i = 0; i < 8; i++)
            {
                int lL = Math.Max(2, (int)( CombBase[i]      * srScale * roomScale));
                int lR = Math.Max(2, (int)((CombBase[i] + 23) * srScale * roomScale));

                if (lL != _cLen[i])
                {
                    _cLen[i] = lL; _cPos[i] = 0; _cY1[i] = 0f;
                    Array.Clear(_cBuf[i], 0, _cBuf[i].Length);
                }
                if (lR != _cLen[i+8])
                {
                    _cLen[i+8] = lR; _cPos[i+8] = 0; _cY1[i+8] = 0f;
                    Array.Clear(_cBuf[i+8], 0, _cBuf[i+8].Length);
                }
            }
            _dirtyRoom = false;
        }

        // Updates comb feedback/damp and allpass coefficients. Never clears buffers.
        void ApplyCoefficients()
        {
            float decaySec = _decay * 0.001f;
            float damp     = _damp  * 0.0085f;   // 0 – 0.85
            float dmp1     = 1f - damp;

            for (int i = 0; i < 16; i++)
            {
                int len = _cLen[i];
                if (len < 2) continue;
                float fb = MathF.Pow(10f, -3f * len / (_sr * MathF.Max(0.05f, decaySec)));
                _cFb [i] = Math.Clamp(fb,   0f, 0.97f);
                _cDmp[i] = damp;
                _cDp1[i] = dmp1;
            }

            _aCoeff      = Math.Clamp(0.30f + _diff * 0.0040f, 0f, 0.95f);
            _dirtyCoeffs = false;
        }

        // ── DSP helpers — static so JIT can inline them ──────────────────────

        // Proper Schroeder allpass: H(z) = (g + z^-m) / (1 + g·z^-m), |H| = 1 everywhere
        static float AP(float[] buf, ref int pos, float x, float g)
        {
            float d  = buf[pos];
            float v  = x - g * d;
            buf[pos] = v + 1e-20f;   // DC offset prevents subnormal floats
            if (++pos >= buf.Length) pos = 0;
            return d + g * v;
        }

        // Feedback comb with one-pole LP in feedback loop
        static float Comb(float[] buf, ref int pos, int len,
                          ref float y1, float x, float fb, float dmp, float dmp1)
        {
            float output = buf[pos];
            y1       = output * dmp1 + y1 * dmp;
            buf[pos] = x + y1 * fb + 1e-20f;   // DC offset prevents subnormal floats
            if (++pos >= len) pos = 0;
            return output;
        }

        // ── Audio processing ─────────────────────────────────────────────────

        public bool Work(Sample[] output, Sample[] input, int n, WorkModes mode)
        {
            // Lazy init / sample-rate change
            if (_pdBufL == null || _sr != host.MasterInfo.SamplesPerSec) Init();
            if (_dirtyRoom)        ApplyRoomSize();
            if (_dirtyCoeffs)      ApplyCoefficients();

            // ── Pre-compute per-block scalars ─────────────────────────────────
            float wet    = WetLevel * 0.01f;
            float dry    = DryLevel * 0.01f;
            float width  = Width    * 0.01f;
            float wMain  = 0.5f + width * 0.5f;   // blend: same-side weight
            float wCross = 0.5f - width * 0.5f;   // blend: cross-side weight
            float aCoeff = _aCoeff;

            int pdLen   = _pdBufL.Length;
            int pdDelay = Math.Min((int)(_sr * _preDelay * 0.001f), pdLen - 1);

            const float FixedGain = 0.015f;

            // Cache comb coefficients locally — avoids repeated array indexing
            // for fields that don't change within the block
            float fb0 =_cFb[0], fb1 =_cFb[1], fb2 =_cFb[2], fb3 =_cFb[3];
            float fb4 =_cFb[4], fb5 =_cFb[5], fb6 =_cFb[6], fb7 =_cFb[7];
            float fb8 =_cFb[8], fb9 =_cFb[9], fbA =_cFb[10],fbB =_cFb[11];
            float fbC =_cFb[12],fbD =_cFb[13],fbE =_cFb[14],fbF =_cFb[15];

            float dm0=_cDmp[0],dm1=_cDmp[1],dm2=_cDmp[2],dm3=_cDmp[3];
            float dm4=_cDmp[4],dm5=_cDmp[5],dm6=_cDmp[6],dm7=_cDmp[7];
            float dm8=_cDmp[8],dm9=_cDmp[9],dmA=_cDmp[10],dmB=_cDmp[11];
            float dmC=_cDmp[12],dmD=_cDmp[13],dmE=_cDmp[14],dmF=_cDmp[15];

            float p0=_cDp1[0],p1=_cDp1[1],p2=_cDp1[2],p3=_cDp1[3];
            float p4=_cDp1[4],p5=_cDp1[5],p6=_cDp1[6],p7=_cDp1[7];
            float p8=_cDp1[8],p9=_cDp1[9],pA=_cDp1[10],pB=_cDp1[11];
            float pC=_cDp1[12],pD=_cDp1[13],pE=_cDp1[14],pF=_cDp1[15];

            bool hasInput = (mode != WorkModes.WM_NOIO) && (input != null);

            for (int s = 0; s < n; s++)
            {
                float inL, inR;
                if (hasInput) { inL = input[s].L; inR = input[s].R; }
                else          { inL = 0f;          inR = 0f; }

                // ── Pre-delay ─────────────────────────────────────────────
                _pdBufL[_pdPos] = inL;
                _pdBufR[_pdPos] = inR;
                int rdPos = _pdPos - pdDelay;
                if (rdPos < 0) rdPos += pdLen;
                float dL = _pdBufL[rdPos];
                float dR = _pdBufR[rdPos];
                if (++_pdPos >= pdLen) _pdPos = 0;

                // ── Mono feed ─────────────────────────────────────────────
                float mono = (dL + dR) * 0.5f;

                // ── Left channel: 8 parallel combs ────────────────────────
                float sumL =
                    Comb(_cBuf[0], ref _cPos[0], _cLen[0], ref _cY1[0], mono, fb0, dm0, p0) +
                    Comb(_cBuf[1], ref _cPos[1], _cLen[1], ref _cY1[1], mono, fb1, dm1, p1) +
                    Comb(_cBuf[2], ref _cPos[2], _cLen[2], ref _cY1[2], mono, fb2, dm2, p2) +
                    Comb(_cBuf[3], ref _cPos[3], _cLen[3], ref _cY1[3], mono, fb3, dm3, p3) +
                    Comb(_cBuf[4], ref _cPos[4], _cLen[4], ref _cY1[4], mono, fb4, dm4, p4) +
                    Comb(_cBuf[5], ref _cPos[5], _cLen[5], ref _cY1[5], mono, fb5, dm5, p5) +
                    Comb(_cBuf[6], ref _cPos[6], _cLen[6], ref _cY1[6], mono, fb6, dm6, p6) +
                    Comb(_cBuf[7], ref _cPos[7], _cLen[7], ref _cY1[7], mono, fb7, dm7, p7);

                // ── Right channel: 8 parallel combs ───────────────────────
                float sumR =
                    Comb(_cBuf[ 8], ref _cPos[ 8], _cLen[ 8], ref _cY1[ 8], mono, fb8, dm8, p8) +
                    Comb(_cBuf[ 9], ref _cPos[ 9], _cLen[ 9], ref _cY1[ 9], mono, fb9, dm9, p9) +
                    Comb(_cBuf[10], ref _cPos[10], _cLen[10], ref _cY1[10], mono, fbA, dmA, pA) +
                    Comb(_cBuf[11], ref _cPos[11], _cLen[11], ref _cY1[11], mono, fbB, dmB, pB) +
                    Comb(_cBuf[12], ref _cPos[12], _cLen[12], ref _cY1[12], mono, fbC, dmC, pC) +
                    Comb(_cBuf[13], ref _cPos[13], _cLen[13], ref _cY1[13], mono, fbD, dmD, pD) +
                    Comb(_cBuf[14], ref _cPos[14], _cLen[14], ref _cY1[14], mono, fbE, dmE, pE) +
                    Comb(_cBuf[15], ref _cPos[15], _cLen[15], ref _cY1[15], mono, fbF, dmF, pF);

                // ── Left allpass chain ────────────────────────────────────
                float vL = sumL * FixedGain;
                vL = AP(_aBuf[0], ref _aPos[0], vL, aCoeff);
                vL = AP(_aBuf[1], ref _aPos[1], vL, aCoeff);
                vL = AP(_aBuf[2], ref _aPos[2], vL, aCoeff);
                vL = AP(_aBuf[3], ref _aPos[3], vL, aCoeff);

                // ── Right allpass chain ───────────────────────────────────
                float vR = sumR * FixedGain;
                vR = AP(_aBuf[4], ref _aPos[4], vR, aCoeff);
                vR = AP(_aBuf[5], ref _aPos[5], vR, aCoeff);
                vR = AP(_aBuf[6], ref _aPos[6], vR, aCoeff);
                vR = AP(_aBuf[7], ref _aPos[7], vR, aCoeff);

                // ── Stereo width blend ────────────────────────────────────
                float wL = vL * wMain + vR * wCross;
                float wR = vR * wMain + vL * wCross;

                // ── Dry/Wet mix ───────────────────────────────────────────
                output[s].L = inL * dry + wL * wet;
                output[s].R = inR * dry + wR * wet;

                // ── Silence detection — fast attack, slow decay ───────────
                float peak = MathF.Abs(wL) + MathF.Abs(wR);
                if (peak > _tailLevel) _tailLevel = peak;
                else                   _tailLevel *= 0.99995f;
            }

            return hasInput || _tailLevel > 1e-6f;
        }
    }
}
