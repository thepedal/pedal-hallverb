#!/usr/bin/env python3
"""Generate 'Pedal Hallverb.prs.xml' for Pedal Hallverb.

Usage:
    python gen_presets.py           # check against PedalHallverb.cs, then write the bundle
    python gen_presets.py --check   # check only

Presets are sparse overrides of the machine defaults; every parameter is
written in declaration order so choosing a preset sets the whole machine
(including Freeze). The check parses the [ParameterDecl]s in
PedalHallverb.cs and fails if names, order, defaults or ranges disagree.

Not deployed: only the generated .prs.xml goes to Gear\\Effects.
"""
import math, os, re, sys
from xml.sax.saxutils import escape, quoteattr

HERE = os.path.dirname(os.path.abspath(__file__))
SOURCE = os.path.join(HERE, "PedalHallverb.cs")
MACHINE = "Pedal Hallverb"
OUT = os.path.join(HERE, MACHINE + ".prs.xml")

# Declaration order: (name, default, min, max). Append only, never reorder.
PARAMS = [
    ("Pre Delay",   20, 0, 500),
    ("Decay",       50, 0, 100),
    ("Damping",     40, 0, 100),
    ("Size",       100, 10, 200),
    ("Mod Rate",    15, 0, 100),
    ("Mod Depth",   25, 0, 100),
    ("Low Cut",     10, 0, 100),
    ("Early Mix",   25, 0, 100),
    ("Width",       85, 0, 100),
    ("Wet Level",   30, 0, 100),
    ("Dry Level",  100, 0, 100),
    ("Freeze",       0, 0, 1),
    # New in v2.3.0 (appended)
    ("Bass Mult",   10, 0, 30),     # 0.50x + 0.05x per step; 10 = 1.00x
    ("Crossover",   60, 0, 100),    # 100 Hz * 10^(v/100); 60 = 398 Hz
    # New in v2.4.0 (appended). Damping (index 2) now means high-band decay
    # ratio: 1.00x - 0.008x per step (40 = 0.68x).
    ("Damp Freq",   72, 0, 100),    # 1 kHz * 12^(v/100); 72 = 6 kHz
    # New in v2.5.0 (appended)
    ("Wet Low Cut",   0, 0, 100),   # 0 = Off, else 20 Hz * 50^(v/100)
    ("Wet High Cut", 100, 0, 100),  # 100 = Off, else 1 kHz * 20^(v/100)
    # New in v2.6.0 (appended)
    ("Diffusion",  100, 0, 100),    # echo density; 100 = smooth
    # New in v2.7.0 (appended)
    ("ER Pattern",   0, 0, 4),      # 0 Hall, 1 Church, 2 Stage, 3 Chamber, 4 Arena
    ("ER Size",     50, 0, 100),    # 0.5x * 4^(v/100); 50 = 100%
]

ER_PATTERNS = ["Hall", "Church", "Stage", "Chamber", "Arena"]
# Early reflection pattern and size (x) per preset; not listed = Hall at 1.0x.
ERPAT = {
    "Hall - Large Hall":      ("Hall", 1.25),
    "Hall - Small Hall":      ("Hall", 0.8),
    "Room - Chamber":         ("Chamber", 1.0),
    "Room - Live Room":       ("Chamber", 1.2),
    "Room - Club":            ("Stage", 1.0),
    "Space - Cathedral":      ("Church", 1.4),
    "Space - Arena":          ("Arena", 1.0),
    "Space - Canyon":         ("Arena", 2.0),
    "Drums - Snare Hall":     ("Stage", 1.2),
    "Drums - Room Kit":       ("Chamber", 1.0),
    "Keys - Piano Hall":      ("Stage", 1.4),
}

def ersize_raw(x):
    return round(100 * math.log(x / 0.5) / math.log(4))

# Diffusion per preset; presets not listed keep 100 (smooth).
DIFF = {
    "Room - Club":            85,
    "Drums - Room Kit":       75,
    "Space - Arena":          70,
    "Space - Canyon":         35,
}

# Wet EQ per preset as (low cut Hz or None, high cut Hz or None).
WETEQ = {
    "Hall - Dark Hall":         (None, 6000),
    "Room - Club":              (100, None),
    "Vocal - Lead Vocal":       (200, 8000),
    "Vocal - Backing Wash":     (250, 10000),
    "Drums - Snare Hall":       (150, None),
    "Drums - Room Kit":         (100, None),
    "Guitar - Ambient Guitar":  (150, 10000),
    "Pad - Lush Wash":          (120, None),
    "Send - Hall 100% Wet":     (100, None),
    "Send - Room 100% Wet":     (150, None),
    "FX - Distant":             (300, 4000),
}

def weteq_raw(lo, hi):
    lv = 0 if lo is None else round(100 * math.log(lo / 20) / math.log(50))
    hv = 100 if hi is None else round(100 * math.log(hi / 1000) / math.log(20))
    return lv, hv

# Damp Freq per preset in Hz; presets not listed keep 6 kHz.
DAMPF = {
    "Hall - Large Hall":      5000,
    "Hall - Dark Hall":       3000,
    "Hall - Bright Hall":     9000,
    "Room - Chamber":         5000,
    "Room - Live Room":       8000,
    "Room - Club":            4000,
    "Space - Cathedral":      4000,
    "Space - Arena":          5000,
    "Space - Canyon":         5000,
    "Drums - Room Kit":       8000,
    "Pad - Lush Wash":        5000,
    "FX - Distant":           3000,
}

def dampf_raw(hz):
    return round(100 * math.log(hz / 1000) / math.log(12))

# Bass Mult / Crossover per preset as (multiplier, crossover Hz), converted to
# raw values below. Presets not listed keep 1.00x (neutral).
BASS = {
    "Hall - Concert Hall":    (1.3, 300),
    "Hall - Large Hall":      (1.4, 300),
    "Hall - Small Hall":      (1.2, 400),
    "Hall - Dark Hall":       (1.6, 250),
    "Hall - Bright Hall":     (0.9, 400),
    "Room - Chamber":         (1.1, 500),
    "Room - Club":            (1.2, 300),
    "Space - Cathedral":      (1.5, 250),
    "Space - Arena":          (1.3, 250),
    "Space - Canyon":         (1.2, 300),
    "Vocal - Lead Vocal":     (0.8, 400),
    "Vocal - Backing Wash":   (0.9, 400),
    "Drums - Snare Hall":     (1.1, 300),
    "Drums - Room Kit":       (0.9, 300),
    "Keys - Piano Hall":      (1.2, 300),
    "Pad - Lush Wash":        (1.3, 300),
    "Send - Hall 100% Wet":   (1.3, 300),
    "Send - Room 100% Wet":   (1.1, 500),
    "FX - Distant":           (1.4, 250),
}

def bass_raw(mult, hz):
    return round((mult - 0.5) / 0.05), round(100 * math.log10(hz / 100))

# (name, overrides, comment). Names sort into groups in ReBuzz's menu.
PRESETS = [
    ("Init - Default", {}, "Machine defaults."),

    ("Hall - Concert Hall",
     {"Pre Delay": 25, "Decay": 55, "Damping": 35, "Size": 110, "Low Cut": 12,
      "Early Mix": 35, "Width": 90},
     "Balanced classical hall with clear early reflections."),
    ("Hall - Large Hall",
     {"Pre Delay": 35, "Decay": 65, "Damping": 30, "Size": 150, "Low Cut": 12,
      "Early Mix": 30, "Width": 95},
     "Big, open hall with a long smooth tail."),
    ("Hall - Small Hall",
     {"Pre Delay": 12, "Decay": 45, "Damping": 40, "Size": 70,
      "Early Mix": 40, "Width": 80, "Wet Level": 28},
     "Compact hall that keeps sources close."),
    ("Hall - Dark Hall",
     {"Pre Delay": 30, "Decay": 60, "Damping": 70, "Size": 120, "Low Cut": 5,
      "Early Mix": 25, "Width": 90, "Wet Level": 32},
     "Warm, heavily damped tail that sits behind a mix."),
    ("Hall - Bright Hall",
     {"Pre Delay": 20, "Decay": 55, "Damping": 12, "Size": 110, "Low Cut": 22,
      "Early Mix": 30, "Width": 90},
     "Airy hall with little high-frequency absorption."),

    ("Room - Chamber",
     {"Pre Delay": 5, "Decay": 35, "Damping": 45, "Size": 45,
      "Early Mix": 50, "Width": 70, "Wet Level": 25},
     "Small wooden chamber, dense and short."),
    ("Room - Live Room",
     {"Pre Delay": 2, "Decay": 25, "Damping": 50, "Size": 30,
      "Early Mix": 60, "Width": 65, "Wet Level": 22},
     "Studio live room: mostly early reflections."),
    ("Room - Club",
     {"Pre Delay": 8, "Decay": 40, "Damping": 55, "Size": 55,
      "Early Mix": 45, "Width": 70, "Wet Level": 25},
     "Medium venue with absorbent walls."),

    ("Space - Cathedral",
     {"Pre Delay": 60, "Decay": 80, "Damping": 25, "Size": 190, "Low Cut": 15,
      "Early Mix": 20, "Width": 100},
     "Vast stone space with a very long tail."),
    ("Space - Arena",
     {"Pre Delay": 80, "Decay": 70, "Damping": 40, "Size": 200, "Low Cut": 15,
      "Early Mix": 30, "Width": 100},
     "Stadium-sized space with a late onset."),
    ("Space - Canyon",
     {"Pre Delay": 150, "Decay": 75, "Damping": 30, "Size": 200, "Mod Depth": 10,
      "Low Cut": 18, "Early Mix": 55, "Width": 100},
     "Long pre-delay and strong reflections, like an open canyon."),

    ("Vocal - Lead Vocal",
     {"Pre Delay": 60, "Decay": 50, "Damping": 45, "Size": 100, "Low Cut": 30,
      "Early Mix": 15, "Width": 90, "Wet Level": 22},
     "Pre-delay keeps the words clear; low cut stops mud."),
    ("Vocal - Backing Wash",
     {"Pre Delay": 30, "Decay": 65, "Damping": 40, "Size": 140, "Mod Depth": 40,
      "Low Cut": 30, "Early Mix": 10, "Width": 100, "Wet Level": 35},
     "Wide wash to push backing vocals behind the lead."),
    ("Drums - Snare Hall",
     {"Pre Delay": 10, "Decay": 45, "Damping": 30, "Size": 90, "Low Cut": 25,
      "Early Mix": 45, "Width": 90},
     "Punchy hall for snares and toms."),
    ("Drums - Room Kit",
     {"Pre Delay": 0, "Decay": 22, "Damping": 45, "Size": 35, "Low Cut": 20,
      "Early Mix": 65, "Width": 80, "Wet Level": 25},
     "Short ambience that thickens a whole kit."),
    ("Keys - Piano Hall",
     {"Pre Delay": 20, "Decay": 55, "Damping": 40, "Size": 110, "Low Cut": 15,
      "Early Mix": 30, "Width": 85, "Wet Level": 25},
     "Natural hall for piano and acoustic instruments."),
    ("Guitar - Ambient Guitar",
     {"Pre Delay": 40, "Decay": 70, "Damping": 35, "Size": 150, "Mod Rate": 20,
      "Mod Depth": 55, "Low Cut": 25, "Early Mix": 15, "Width": 100, "Wet Level": 35},
     "Modulated, spacious tail for clean guitar."),

    ("Pad - Lush Wash",
     {"Pre Delay": 0, "Decay": 85, "Damping": 35, "Size": 160, "Mod Rate": 25,
      "Mod Depth": 70, "Low Cut": 15, "Early Mix": 0, "Width": 100,
      "Wet Level": 45, "Dry Level": 80},
     "Long, chorused wash for pads and strings."),
    ("Pad - Endless",
     {"Pre Delay": 0, "Decay": 100, "Damping": 30, "Size": 200, "Mod Rate": 15,
      "Mod Depth": 60, "Low Cut": 15, "Early Mix": 0, "Width": 100,
      "Wet Level": 50, "Dry Level": 70},
     "Near-infinite tail; turn Wet down if it builds up."),

    ("Send - Hall 100% Wet",
     {"Pre Delay": 25, "Decay": 55, "Damping": 35, "Size": 110, "Low Cut": 12,
      "Early Mix": 35, "Width": 90, "Wet Level": 70, "Dry Level": 0},
     "For an aux or send bus: no dry signal."),
    ("Send - Room 100% Wet",
     {"Pre Delay": 5, "Decay": 30, "Damping": 45, "Size": 40,
      "Early Mix": 55, "Width": 75, "Wet Level": 70, "Dry Level": 0},
     "Short room for a send bus: no dry signal."),

    ("FX - Freeze",
     {"Pre Delay": 0, "Decay": 70, "Damping": 30, "Size": 160, "Mod Depth": 40,
      "Early Mix": 0, "Width": 100, "Wet Level": 60, "Dry Level": 80, "Freeze": 1},
     "Holds whatever is in the tank and mutes new input. Set Freeze Off to release."),
    ("FX - Distant",
     {"Pre Delay": 120, "Decay": 60, "Damping": 75, "Size": 180, "Low Cut": 35,
      "Early Mix": 10, "Width": 100, "Wet Level": 45, "Dry Level": 35},
     "Pushes a source far away: quiet dry, dark late tail."),
]

TANK_LOOP_SEC = (1008 + 6680 + 2700 + 5580 + 1362 + 6326 + 3984 + 4745) / 29761.0

ALLPASS_TAIL_SEC = 1.72   # mirrors AllpassTailSec in PedalHallverb.cs

def rt60(decay, size, m=1.0, diffusion=100):
    # Mirrors Rt60 in PedalHallverb.cs: tank decay x band multiplier, combined
    # root-sum-square with the tank allpasses' own tail (scales with Size).
    dec = decay / 100 * 0.95
    if dec <= 0.001:
        return None
    t = 3 * TANK_LOOP_SEC * size / 100 / (-4 * math.log10(dec)) * m
    g = 0.70 * (0.5 + 0.5 * diffusion / 100)          # tank allpass gain
    k = ALLPASS_TAIL_SEC * size / 100 * math.log(1 / 0.70) / math.log(1 / g)
    return math.sqrt(t * t + k * k)

def eff_mult(dec, expo):
    # Mirrors EffectiveMult in PedalHallverb.cs (shelf limited to 0.03..8)
    g = min(max(dec ** expo / dec, 0.03), 8.0)
    l = 2 * math.log(dec)
    return l / (l + math.log(g))

def check():
    src = open(SOURCE, encoding="utf-8").read()
    decls = re.findall(r"\[ParameterDecl\((.*?)\)\]", src, re.S)
    found = []
    for d in decls:
        def num(key):
            m = re.search(key + r"\s*=\s*(-?\d+)", d)
            return int(m.group(1)) if m else None
        name = re.search(r'Name\s*=\s*"([^"]+)"', d).group(1)
        found.append((name, num("DefValue"), num("MinValue"), num("MaxValue")))
    ok = True
    if found != PARAMS:
        ok = False
        print("Parameter list disagrees with PedalHallverb.cs:")
        for i in range(max(len(found), len(PARAMS))):
            a = found[i] if i < len(found) else None
            b = PARAMS[i] if i < len(PARAMS) else None
            if a != b:
                print(f"  [{i}] source={a}  script={b}")
    names = {p[0]: p for p in PARAMS}
    seen = set()
    for pname in BASS:
        if pname not in {p[0] for p in PRESETS}:
            ok = False; print(f"BASS entry for unknown preset: {pname}")
        bm, xo = bass_raw(*BASS[pname])
        if not (0 <= bm <= 30 and 0 <= xo <= 100):
            ok = False; print(f"{pname}: Bass Mult/Crossover out of range ({bm}, {xo})")
    for pname, (pat, size) in ERPAT.items():
        if pname not in {p[0] for p in PRESETS}:
            ok = False; print(f"ERPAT entry for unknown preset: {pname}")
        if pat not in ER_PATTERNS or not (0 <= ersize_raw(size) <= 100):
            ok = False; print(f"{pname}: ER pattern/size invalid")
    for pname, v in DIFF.items():
        if pname not in {p[0] for p in PRESETS}:
            ok = False; print(f"DIFF entry for unknown preset: {pname}")
        if not (0 <= v <= 100):
            ok = False; print(f"{pname}: Diffusion out of range")
    for pname, (lo, hi) in WETEQ.items():
        if pname not in {p[0] for p in PRESETS}:
            ok = False; print(f"WETEQ entry for unknown preset: {pname}")
        lv, hv = weteq_raw(lo, hi)
        if not (1 <= lv <= 100 or lo is None) or not (0 <= hv <= 99 or hi is None):
            ok = False; print(f"{pname}: wet EQ out of range ({lv}, {hv})")
    for pname, hz in DAMPF.items():
        if pname not in {p[0] for p in PRESETS}:
            ok = False; print(f"DAMPF entry for unknown preset: {pname}")
        if not (0 <= dampf_raw(hz) <= 100):
            ok = False; print(f"{pname}: Damp Freq out of range")
    for pname, ov, _ in PRESETS:
        if pname in seen:
            ok = False; print(f"Duplicate preset name: {pname}")
        seen.add(pname)
        if '"' in pname:
            ok = False; print(f"Double quote in preset name: {pname}")
        for k, v in ov.items():
            if k not in names:
                ok = False; print(f"{pname}: unknown parameter {k}")
            elif not (names[k][2] <= v <= names[k][3]):
                ok = False; print(f"{pname}: {k}={v} outside {names[k][2]}..{names[k][3]}")
    return ok

def write():
    for i, (pname, ov, c) in enumerate(PRESETS):
        if pname in BASS:
            bm, xo = bass_raw(*BASS[pname])
            ov = dict(ov, **{"Bass Mult": bm, "Crossover": xo})
        if pname in DAMPF:
            ov = dict(ov, **{"Damp Freq": dampf_raw(DAMPF[pname])})
        if pname in ERPAT:
            pat, size = ERPAT[pname]
            ov = dict(ov, **{"ER Pattern": ER_PATTERNS.index(pat), "ER Size": ersize_raw(size)})
        if pname in DIFF:
            ov = dict(ov, **{"Diffusion": DIFF[pname]})
        if pname in WETEQ:
            lv, hv = weteq_raw(*WETEQ[pname])
            ov = dict(ov, **{"Wet Low Cut": lv, "Wet High Cut": hv})
        PRESETS[i] = (pname, ov, c)
    lines = ['<?xml version="1.0" encoding="utf-8"?>', "<PresetDictionary>"]
    for pname, ov, comment in PRESETS:
        vals = {n: ov.get(n, dflt) for n, dflt, _, _ in PARAMS}
        t = rt60(vals["Decay"], vals["Size"], 1.0, vals["Diffusion"])
        dec = vals["Decay"] / 100 * 0.95
        if vals["Freeze"]:
            tail = "Freeze on"
        elif not t:
            tail = "very short tail"
        else:
            lo = rt60(vals["Decay"], vals["Size"], eff_mult(dec, 2 / (0.5 + vals["Bass Mult"] * 0.05) - 1), vals["Diffusion"])
            hi = rt60(vals["Decay"], vals["Size"], eff_mult(dec, 2 / (1 - vals["Damping"] * 0.008) - 1), vals["Diffusion"])
            tail = f"RT60 about {t:.1f} s, lows {lo:.1f} s, highs {hi:.1f} s"

        lines.append(f"  <Item Key={quoteattr(pname)}>")
        lines.append(f"    <Preset Machine={quoteattr(MACHINE)}>")
        lines.append("      <Parameters>")
        for idx, (n, _, _, _) in enumerate(PARAMS):
            lines.append(f'        <Parameter Name={quoteattr(n)} Group="1" Index="{idx}" Track="0" Value="{vals[n]}" />')
        lines.append("      </Parameters>")
        lines.append("      <Attributes />")
        lines.append(f"      <Comment>{escape(comment + ' (' + tail + ')')}</Comment>")
        lines.append("    </Preset>")
        lines.append("  </Item>")
    lines.append("</PresetDictionary>")
    with open(OUT, "w", encoding="utf-8-sig", newline="\r\n") as f:
        f.write("\n".join(lines) + "\n")
    print(f"Wrote {len(PRESETS)} presets to {OUT}")

if __name__ == "__main__":
    if not check():
        sys.exit(1)
    print("Check passed.")
    if "--check" not in sys.argv:
        write()
