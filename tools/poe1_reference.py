"""Regenerate the two embedded data tables from an offline RePoE data directory.

Source https://github.com/repoe-fork/repoe-fork.github.io/tree/d106df28700db65c33d74306033763ca93114d7d/data
PoE 1 3.30.0.6. Game data belongs to Grinding Gear Games.
Usage: python tools/poe1_reference.py /path/to/data
"""
import collections
import json
import pathlib
import sys

root = pathlib.Path(__file__).resolve().parents[1] / 'src'
source = pathlib.Path(sys.argv[1])


def load(name):
    return json.loads((source / (name + '.json')).read_text(encoding='utf8'))


def write(name, data):
    with (root / name).open('w', encoding='utf8') as f:
        json.dump(data, f, ensure_ascii=False, separators=(',', ':'))
        f.write('\n')


write('POE2Radar.Core/Game/Poe1MapNames.json', {
    k: v['name'] for k, v in load('world_areas').items()
    if v.get('name') and (k.startswith('MapWorlds') or (v.get('area_level') or 0) >= 60)
})

# Keep value positions, conditional phrases and handlers. Never approximate
# an unsupported unit conversion by printing the raw number in a sentence.
rules = {}
for entry in load('Russian/stat_translations'):
    if not entry.get('Russian') or entry.get('hidden'):
        continue
    variants = []
    for line in entry['Russian']:
        if line.get('is_markup') or any(c.get('negated') for c in line['condition']):
            continue
        variants.append([line['string'], [[c['min'], c['max'], fmt, handlers]
            for c, fmt, handlers in zip(line['condition'], line['format'], line['index_handlers'])]])
    if variants:
        rules.setdefault(tuple(entry['ids']), variants)

templates = []
indices = {}
groups = collections.defaultdict(list)
translations = {}
affix_types = {}
for key, mod in load('mods').items():
    if mod['domain'] not in ('item','flask','crafted','unveiled','jewel','abyss_jewel',
                             'affliction_jewel','tincture','area','brequel_graft','watchstone'):
        continue
    # Classification does not depend on translation or tier eligibility.
    if mod['generation_type'] in ('prefix','suffix'):
        affix_types[key] = mod['generation_type']
    stats = tuple(x['id'] for x in mod['stats'])
    parts = []
    pos = 0
    while pos < len(stats):
        for stop in range(len(stats), pos, -1):
            seq = stats[pos:stop]
            if seq in rules:
                if seq not in indices:
                    indices[seq] = len(templates)
                    templates.append(rules[seq])
                parts.append([pos, indices[seq]])
                pos = stop
                break
        else:
            break
    if parts and pos == len(stats):
        translations[key] = parts
    if (mod['domain'] not in ('item','flask','jewel','abyss_jewel','tincture')
            or mod['is_essence_only'] or mod['generation_type'] not in ('prefix','suffix')
            or not mod['spawn_weights'] or not stats):
        continue
    # A family must share stat semantics, generation type and mod group.
    family = (mod['domain'],mod['generation_type'],mod['type'],tuple(mod['groups']),stats)
    weights = [[e['tag'], int(e['weight']>0)] for e in mod['spawn_weights']]
    groups[family].append([key,mod['required_level'],weights])

families = [sorted(rows,key=lambda x:-x[1]) for rows in groups.values() if len(rows)>1]
tags = {tag for rows in families for _,_,weights in rows for tag,_ in weights}
bases = {k:[tag for tag in v['tags'] if tag in tags] for k,v in load('base_items').items()
         if v['domain'] in ('item','flask','jewel','abyss_jewel','tincture')}
write('POE2Radar.Overlay/Web/Poe1Affixes.json', dict(version='3.30.0.6', templates=templates,
      translations=translations, families=families, bases=bases, affixTypes=affix_types))
