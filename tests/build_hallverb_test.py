#!/usr/bin/env python3
"""Build HallverbTest.bmxml: a render test for Pedal Hallverb (v2.7.0 parameter set).

Sources (Plaits Kick/Snare/HatClosed/HatOpen + invFFT Pad) all feed one Pedal
Hallverb -> Master. Every machine block is spliced from a real ReBuzz save
(pedal-song-writer refs). The Hallverb block comes from MachineRef (saved with
v1.0); only its Global parameter list is regenerated from the current
[ParameterDecl]s so the editor has one column per parameter.

120 BPM, TPB 4: 1 row = 125 ms, 1 bar = 16 rows = 2 s.
Each test case writes the full Hallverb state on its first row and fires its
source 2 rows (250 ms) later, so parameter smoothing has settled.

Usage: python build_hallverb_test.py <path-to-pedal-song-writer> <PedalHallverb.cs> <out.bmxml>
"""
import json, os, re, sys

SW, CS, OUT = sys.argv[1], sys.argv[2], sys.argv[3]
sys.path.insert(0, os.path.join(SW, 'src'))
from rebuzz import (read, machine_blocks, lib_of, name_of, build_blob, build_blob_mt,
                    build_blob_cols, set_patterns, set_data, set_track_count, pattern_xml,
                    machines_xml, connections_xml_multi, sequences_xml_multi, splice,
                    set_tempo, set_loop_song_end, rename_song, clear_held_notes, write_bmxml)
from rebuzz.blocks import (find_machine, set_name, set_editor, set_position,
                           set_input_tracks, set_param_track)
from rebuzz.validate import assert_valid

REFS = os.path.join(SW, 'refs')
BPM, TPB = 120, 4
BAR = 16
HIT = 65                      # C-4: Plaits trigger / pad note
NOTE_OFF = 255
HV = 'PedalHV'

# ---------------------------------------------------------------- parameters
decls = []
for d in re.findall(r'\[ParameterDecl\((.*?)\)\]', open(CS, encoding='utf-8').read(), re.S):
    g = lambda k: int(re.search(k + r'\s*=\s*(-?\d+)', d).group(1))
    decls.append(dict(name=re.search(r'Name\s*=\s*"([^"]+)"', d).group(1),
                      desc=re.search(r'Description\s*=\s*"([^"]*)"', d).group(1),
                      min=g('MinValue'), max=g('MaxValue'), dflt=g('DefValue')))
NPARAM = len(decls)
assert NPARAM == 20, NPARAM
COL = {p['name']: i for i, p in enumerate(decls)}


def xenc(s):
    """XmlConvert.EncodeName-style escaping, as ReBuzz writes Name/Description."""
    out = []
    for i, ch in enumerate(s):
        ok = (ch.isalpha() or ch == '_') if i == 0 else (ch.isalnum() or ch in '-._')
        if ch == '_' and s[i + 1:i + 2] == 'x':
            ok = False
        out.append(ch if ok and ord(ch) < 128 else '_x%04X_' % ord(ch))
    return ''.join(out)


def global_params_xml(values):
    items = []
    for p in decls:
        word = p['max'] > 254
        items.append(
            '<Parameter>\r\n              <Values>\r\n                <Value>\r\n'
            '                  <Track>0</Track>\r\n                  <Value>%d</Value>\r\n'
            '                </Value>\r\n              </Values>\r\n'
            '              <Type>%s</Type>\r\n              <Name>%s</Name>\r\n'
            '              <Description>%s</Description>\r\n'
            '              <MinValue>%d</MinValue>\r\n              <MaxValue>%d</MaxValue>\r\n'
            '              <NoValue>%d</NoValue>\r\n              <Flags>State</Flags>\r\n'
            '              <DefValue>%d</DefValue>\r\n            </Parameter>'
            % (values[p['name']], 'Word' if word else 'Byte', xenc(p['name']), xenc(p['desc']),
               p['min'], p['max'], 65535 if word else 255, p['dflt']))
    return '<Parameters>\r\n            ' + '\r\n            '.join(items) + '\r\n          </Parameters>'


# Baseline for the measurement sections: wet only, no early reflections,
# no modulation, no damping, filters off.
BASE = {'Pre Delay': 20, 'Decay': 50, 'Damping': 0, 'Size': 100, 'Mod Rate': 15,
        'Mod Depth': 0, 'Low Cut': 0, 'Early Mix': 0, 'Width': 100, 'Wet Level': 100,
        'Dry Level': 0, 'Freeze': 0, 'Bass Mult': 10, 'Crossover': 60,
        'Damp Freq': 72, 'Wet Low Cut': 0, 'Wet High Cut': 100, 'Diffusion': 100,
        'ER Pattern': 0, 'ER Size': 50}
assert set(BASE) == set(COL)

# Concert Hall preset (from the bundle), for the listening section
CONCERT = dict(BASE, **{'Pre Delay': 25, 'Decay': 55, 'Damping': 40, 'Size': 110,
               'Mod Depth': 25, 'Low Cut': 12, 'Early Mix': 35, 'Width': 90,
               'Wet Level': 30, 'Dry Level': 100, 'Bass Mult': 16, 'Crossover': 48})

# ---------------------------------------------------------------- test plan
# (id, start bar, length bars, source, params, description)
CASES = [
    ('A1',  0, 2, 'Snare',     {},                                   'Onset: Pre Delay 20 ms, Early Mix 0'),
    ('A2',  2, 2, 'Snare',     {'Pre Delay': 150},                   'Onset: Pre Delay 150 ms'),
    ('A3',  4, 2, 'Snare',     {'Early Mix': 100},                   'Early reflections 7-89 ms, then tail at 20 ms'),
    ('B1',  6, 2, 'Snare',     {'Decay': 30},                        'Decay 30 (readout ~1.5 s)'),
    ('B2',  8, 4, 'Snare',     {'Decay': 70},                        'Decay 70 (readout ~4.6 s)'),
    ('C1', 12, 3, 'Kick',      {'Decay': 60, 'Bass Mult': 0},        'Bass Mult 0.50x'),
    ('C2', 15, 3, 'Kick',      {'Decay': 60, 'Bass Mult': 10},       'Bass Mult 1.00x'),
    ('C3', 18, 4, 'Kick',      {'Decay': 60, 'Bass Mult': 30},       'Bass Mult 2.00x'),
    ('D1', 22, 3, 'HatClosed', {'Decay': 60, 'Damping': 0},          'Damping 0 (1.00x)'),
    ('D2', 25, 3, 'HatClosed', {'Decay': 60, 'Damping': 50},         'Damping 50 (0.60x) at 6 kHz'),
    ('D3', 28, 3, 'HatClosed', {'Decay': 60, 'Damping': 50, 'Damp Freq': 28}, 'Damping 50 at 2 kHz'),
    ('E1', 31, 2, 'Snare',     {'Wet Low Cut': 69, 'Wet High Cut': 37}, 'Wet EQ 300 Hz - 3 kHz'),
    ('E2', 33, 2, 'Snare',     {},                                   'Wet EQ off'),
    ('F1', 35, 2, 'HatOpen',   {'Width': 100},                       'Source hard left, Width 100'),
    ('F2', 37, 2, 'HatOpen',   {'Width': 0},                         'Source hard left, Width 0'),
    ('G',  39, 9, 'Pad',       {'Decay': 60, 'Mod Depth': 25, 'Size': 30}, 'Size glide 30-200-30 under a held pad'),
    ('H',  48, 9, 'Pad',       {'Decay': 50, 'Mod Depth': 25},       'Freeze on at +2 bars, off at +6 bars'),
    ('J1', 57, 2, 'HatClosed', {'Diffusion': 100},                   'Diffusion 100 (smooth onset)'),
    ('J2', 59, 2, 'HatClosed', {'Diffusion': 50},                    'Diffusion 50'),
    ('J3', 61, 2, 'HatClosed', {'Diffusion': 0},                     'Diffusion 0 (discrete echoes, onset ~45 ms later)'),
    # Early reflection patterns: reflections loud, tail short and quiet
    ('K1', 63, 2, 'HatClosed', {'Early Mix': 100, 'Decay': 20, 'ER Pattern': 0}, 'ER Hall'),
    ('K2', 65, 2, 'HatClosed', {'Early Mix': 100, 'Decay': 20, 'ER Pattern': 1}, 'ER Church'),
    ('K3', 67, 2, 'HatClosed', {'Early Mix': 100, 'Decay': 20, 'ER Pattern': 2}, 'ER Stage'),
    ('K4', 69, 2, 'HatClosed', {'Early Mix': 100, 'Decay': 20, 'ER Pattern': 3}, 'ER Chamber'),
    ('K5', 71, 2, 'HatClosed', {'Early Mix': 100, 'Decay': 20, 'ER Pattern': 4}, 'ER Arena'),
    ('K6', 73, 2, 'HatClosed', {'Early Mix': 100, 'Decay': 20, 'ER Pattern': 4, 'ER Size': 100}, 'ER Arena at 200%'),
    ('I',  75, 10, 'Groove',   None,                                 'Listening: Concert Hall with dry'),
]
TOTAL_BARS = 85
TOTAL = TOTAL_BARS * BAR

hv_ev = {}            # Hallverb column -> [(row, value)]
src_ev = {'Kick': [], 'Snare': [], 'HatClosed': [], 'HatOpen': [], 'Pad': []}
timeline = []


def set_state(row, params):
    for n, v in params.items():
        hv_ev.setdefault(COL[n], []).append((row, v))


for cid, bar0, nbars, src, over, desc in CASES:
    r0 = bar0 * BAR
    state = dict(CONCERT if src == 'Groove' else BASE, **(over or {}))
    set_state(r0, state)
    hit = r0 + 2
    if src in ('Kick', 'Snare', 'HatClosed', 'HatOpen'):
        src_ev[src].append((hit, HIT))
    elif cid == 'G':
        src_ev['Pad'] += [(hit, HIT), (r0 + 7 * BAR, NOTE_OFF)]
        for k in range(1, 8 * BAR + 1):                       # Size every row: 30 -> 200 -> 30
            ph = k / (8 * BAR)
            size = 30 + 170 * (2 * ph if ph <= 0.5 else 2 * (1 - ph))
            hv_ev[COL['Size']].append((r0 + 2 + k, round(size)))
    elif cid == 'H':
        src_ev['Pad'] += [(hit, HIT), (r0 + 3 * BAR, NOTE_OFF)]
        hv_ev[COL['Freeze']] += [(r0 + 2 * BAR, 1), (r0 + 6 * BAR, 0)]
    elif src == 'Groove':
        for b in range(8):
            base = r0 + 2 + b * BAR
            src_ev['Kick'] += [(base, HIT), (base + 8, HIT)]
            src_ev['Snare'] += [(base + 4, HIT), (base + 12, HIT)]
            src_ev['HatClosed'] += [(base + k, HIT) for k in range(0, 16, 2)]
    timeline.append(dict(case=cid, start_s=bar0 * 2.0, hit_s=hit * 0.125,
                         length_s=nbars * 2.0, source=src, desc=desc,
                         params={n: state[n] for n in COL if state[n] != BASE[n] or n in (over or {})}))

for c in hv_ev:                                                # one event per row per column
    d = {}
    for r, v in hv_ev[c]:
        d[r] = v
    hv_ev[c] = sorted(d.items())

# ---------------------------------------------------------------- blocks
syn = read(os.path.join(REFS, 'synthref.bmxml'))
drm = read(os.path.join(REFS, 'DrumTest.bmxml'))
chd = read(os.path.join(REFS, 'chordref.bmxml'))
mref = read(os.path.join(REFS, 'MachineRef.bmxml'))
MPE = next(b for b in machine_blocks(chd) if lib_of(b) == 'Modern Pattern Editor'
           and name_of(b) == '_x0001_pe3')
PAT = pattern_xml('00', TOTAL)

blocks, seqs, editors = [], [], []
pe_next = [3]


def pe():
    n = '_x0001_pe%d' % pe_next[0]; pe_next[0] += 1
    return n


# Master + tempo editor, Pad (invFFT, 1 track) + its editor renamed to pe2
for b in machine_blocks(syn):
    lib, nm = lib_of(b), name_of(b)
    if lib == 'Master':
        blocks.append(b.replace('<Patterns />', PAT, 1)); seqs.append(('Master', [(0, TOTAL, '00')]))
    elif nm == '_x0001_pe1':
        blocks.append(set_data(b, build_blob_cols('Master', '00', 3, {1: [(0, BPM)], 2: [(0, TPB)]})))
        editors.append('_x0001_pe1')
    elif nm == 'Pad':
        pb = set_track_count(set_patterns(set_editor(b, '_x0001_pe2'), PAT), 1)
        blocks.append(set_position(pb, -0.35, 0.95)); seqs.append(('Pad', [(0, TOTAL, '00')]))
    elif nm == '_x0001_pe4':                                   # Pad's editor
        blocks.append(set_data(set_name(b, '_x0001_pe4', '_x0001_pe2'),
                               build_blob_mt('Pad', '00', [28], 1, {(0, 28): src_ev['Pad']})))
        editors.append('_x0001_pe2')

# Drums (Plaits)
DRUM_OLDPE = {'Kick': '_x0001_pe2', 'Snare': '_x0001_pe3', 'HatClosed': '_x0001_pe4', 'HatOpen': '_x0001_pe5'}
DRUM_POS = {'Kick': (-1.2, 0.4), 'Snare': (-0.6, 0.4), 'HatClosed': (-1.2, 1.0), 'HatOpen': (-0.6, 1.0)}
dgen = {name_of(b): b for b in machine_blocks(drm) if lib_of(b) == 'Pedal Plaits'}
dped = {name_of(b): b for b in machine_blocks(drm) if lib_of(b) == 'Modern Pattern Editor'}
for slot in ('Kick', 'Snare', 'HatClosed', 'HatOpen'):
    ped = pe()
    blocks.append(set_position(set_patterns(set_editor(dgen[slot], ped), PAT), *DRUM_POS[slot]))
    blocks.append(set_data(set_name(dped[DRUM_OLDPE[slot]], DRUM_OLDPE[slot], ped),
                           build_blob(slot, [dict(name='00', ncols=14, notecol=12,
                                                  events=src_ev[slot])])))
    editors.append(ped); seqs.append((slot, [(0, TOTAL, '00')]))

# Pedal Hallverb: real MachineRef block, Global parameters regenerated for v2.5
INPUTS = ['Kick', 'Snare', 'HatClosed', 'HatOpen', 'Pad']
hvb = find_machine(mref, 'Pedal Hallverb')
assert hvb is not None
ped = pe()
hvb = set_name(hvb, name_of(hvb), HV)
hvb = set_patterns(set_editor(hvb, ped), PAT)
hvb = set_input_tracks(hvb, len(INPUTS))
hvb = set_param_track(hvb, 'Pan', INPUTS.index('HatOpen'), 0)          # hard left
hvb, n = re.subn(r'(<ParameterGroup>\s*<Type>Global</Type>\s*)<Parameters>.*?</Parameters>',
                 lambda m: m.group(1) + global_params_xml(BASE), hvb, count=1, flags=re.S)
assert n == 1
blocks.append(set_position(hvb, 0.3, 0.2))
blocks.append(set_data(set_name(MPE, '_x0001_pe3', ped), build_blob_cols(HV, '00', NPARAM, hv_ev)))
editors.append(ped); seqs.append((HV, [(0, TOTAL, '00')]))

# ---------------------------------------------------------------- wiring
conns = list(editors)
for s in INPUTS:
    conns.append((s, HV, 16384, 0 if s == 'HatOpen' else 16384, 0, 0))
conns.append(HV)

out = splice(syn, machines_xml(blocks), connections_xml_multi(conns), sequences_xml_multi(seqs))
out = set_loop_song_end(out, TOTAL)
out = set_tempo(out, BPM, TPB)
out = rename_song(out, 'synthref', 'HallverbTest')
out = clear_held_notes(out)
out = assert_valid(out)
nbytes = write_bmxml(OUT, out)
json.dump(dict(bpm=BPM, tpb=TPB, row_s=0.125, total_s=TOTAL * 0.125, cases=timeline),
          open(os.path.splitext(OUT)[0] + '_plan.json', 'w'), indent=1)
print('WROTE', OUT, nbytes, 'bytes;', len(blocks), 'machine blocks;', TOTAL * 0.125, 's')
