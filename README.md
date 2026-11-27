# Pedal Hallverb

A full-featured hall reverb managed effect machine for
[ReBuzz](https://github.com/wasteddesign/ReBuzz).

## Algorithm

**Dattorro (1997) cross-feeding reverb tanks**, tuned for large concert-hall character.
The same proven topology used in Pedal Plate, with delay-line lengths scaled to ×1.5
to give the spaciousness and "air" of a real hall.

```
Input ──► High-pass ──► Early reflections ──────────────────────► (EarlyMix)
                │                                                        │
                └──► Mono sum ──► Pre-delay ──► Input diffusion          │
                                                     │                   │
                                               ┌─────┴──────┐           │
                                               │   L tank   │◄──xfeedL  │
                                               │  ModAP·Del │           │
                                               │   LP·AP·Del│──xfeedR►  │
                                               └────────────┘           │
                                               ┌────────────┐           │
                                               │   R tank   │◄──xfeedR  │
                                               │  ModAP·Del │           │
                                               │   LP·AP·Del│──xfeedL►  │
                                               └─────┬──────┘           │
                                                     │                   │
                                               Output taps               │
                                               Width blend               │
                                                     └──► (WetLevel) ◄──┘
                                                     + Dry ──► Output
```

Key features:
- **Early reflections** — 6-tap stereo delay network, separate tap times on L and R for
  natural stereo spread.  Gives the room "impact" before the late tail arrives.
- **Freeze mode** — decay locked to 1.0, input muted; the tank circulates indefinitely.
- **Stereo width** — M/S blend of the late tail (0 = mono, 100 = full stereo).
- **Separate Wet / Dry** controls.
- **Modulated all-pass** in each tank — reduces metallic colouration.
- **WM_NOIO → false** — zero CPU when the machine receives no input.

## Requirements

- [ReBuzz](https://github.com/wasteddesign/ReBuzz) (1812-preview or later)
- [.NET 10.0 Desktop Runtime (Windows x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
- [.NET 10.0 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) — to build from source

## Building

```powershell
dotnet build PedalHallverb.csproj -c Release
```

`Pedal Hallverb.NET.dll` is written directly to `C:\Program Files\ReBuzz\Gear\Effects\`.  
Restart ReBuzz — **Pedal Hallverb** will appear in the Effects machine list.

## Parameters

| Parameter   | Range        | Default | Description |
|-------------|--------------|---------|-------------|
| Pre Delay   | 0–500 ms     | 20 ms   | Gap before reverb onset — simulates source distance |
| Decay       | 0–100        | 50      | Tail decay (maps to 0–0.95 feedback) |
| Damping     | 0–100        | 40      | HF absorption — higher = darker, warmer tail |
| Size        | 10–200       | 100     | Room scale (100 = standard hall, 200 = huge space) |
| Mod Rate    | 0–100        | 15      | LFO speed for tank modulation (0 = static) |
| Mod Depth   | 0–100        | 25      | LFO depth — higher = richer shimmer |
| Low Cut     | 0–100        | 10      | High-pass on input before the reverb tank |
| Early Mix   | 0–100        | 25      | Early reflections level — adds room "impact" |
| Width       | 0–100        | 85      | Stereo spread of the reverb tail |
| Wet Level   | 0–100        | 30      | Reverb (wet) output level |
| Dry Level   | 0–100        | 100     | Direct (dry) signal level |
| Freeze      | 0–1          | 0       | Infinite sustain (1 = on, input muted) |

## Preset starting points

| Sound          | Pre Delay | Decay | Damp | Size | Early Mix | Width |
|----------------|-----------|-------|------|------|-----------|-------|
| Concert hall   | 20        | 72    | 35   | 100  | 35        | 90    |
| Cathedral      | 60        | 90    | 20   | 180  | 20        | 100   |
| Small club     | 8         | 45    | 55   | 55   | 50        | 65    |
| Ambience pad   | 0         | 60    | 50   | 90   | 15        | 80    |
| Infinite pad   | 0         | 100   | 30   | 120  | 0         | 100   |
| Freeze shimmer | —         | —     | 25   | 150  | 0         | 100   | ← Freeze=1 |

## License

GNU General Public License v2.0 or later — see [LICENSE](LICENSE).

Right-click the machine in ReBuzz → **About Pedal Hallverb** for the
in-app notice.
