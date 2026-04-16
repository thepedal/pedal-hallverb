# Pedal Hallverb

A managed hall reverb effect machine for [ReBuzz](https://github.com/wasteddesign/ReBuzz).

## Algorithm

The reverb core is a **Freeverb-style Schroeder network** — the same general topology used inside
most hardware hall reverbs of that era:

```
Input → Pre-delay → [8 parallel feedback comb filters] → [4 series allpass filters] → Output
                     L network (base delays)
                     R network (base delays + 23-sample spread)
                           ↓
                     M/S width blend → dry/wet mix
```

- **Feedback comb filters** — each has a one-pole lowpass in its feedback path, producing
  frequency-dependent decay (HF dies faster than LF, just like a real room).
- **Allpass filters** — smooth the onset and increase echo density without colouring the tail.
- **Stereo spread** — R and L comb networks use slightly different delay lengths, producing a
  wide stereo tail from a mono reverb feed.

## Requirements

- [ReBuzz](https://github.com/wasteddesign/ReBuzz) (1812-preview or later)
- [.NET 10.0 Desktop Runtime (Windows x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
- [.NET 10.0 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) — to build from source

## Building

```powershell
# From the solution root (where Directory.Build.props lives):
dotnet build PedalHVerb/PedalHallverb.csproj -c Release


dotnet build PedalHVerb/PedalHallverb.csproj -c Release /p:ReBuzzDir="D:\ReBuzz"
```

`Pedal Hallverb.NET.dll` is written directly to `<ReBuzzDir>\Gear\Effects\`.  
Restart ReBuzz — **Pedal Hallverb** will appear in the Effects machine list.

## Parameters

| Parameter    | Range      | Default | Description |
|--------------|------------|---------|-------------|
| Pre Delay    | 0–100 ms   | 20 ms   | Gap before reverb onset — simulates distance from source to first wall |
| Decay Time   | 100–6000 ms | 1500 ms | RT-60: time for the tail to fall 60 dB — controls apparent room size |
| Room Size    | 0–100      | 60      | Scales all comb delay lengths (0 = small/bright, 100 = large/spacious) |
| Damping      | 0–100      | 40      | HF absorption in feedback path — higher = darker, warmer tail |
| Diffusion    | 0–100      | 80      | Allpass coefficient — higher = smoother, denser attack |
| Width        | 0–100      | 80      | Stereo spread of the reverb tail (0 = mono sum, 100 = full stereo) |
| Wet Level    | 0–100 %    | 30 %    | Level of the reverb (wet) signal |
| Dry Level    | 0–100 %    | 100 %   | Level of the direct (dry) signal |

## Tuning tips

| Sound       | Pre Delay | Decay | Room | Damp | Diff | Width |
|-------------|-----------|-------|------|------|------|-------|
| Small Room  | 5         | 400   | 30   | 60   | 70   | 60    |
| Live Hall   | 25        | 2000  | 75   | 35   | 85   | 90    |
| Large Hall  | 40        | 3500  | 90   | 25   | 90   | 100   |
| Plate       | 10        | 1800  | 50   | 20   | 95   | 80    |
| Dark Ambience | 0       | 800   | 55   | 85   | 60   | 70    |

## License

MIT
