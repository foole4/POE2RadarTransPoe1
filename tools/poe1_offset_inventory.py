"""Read-only source inventory. Run with Python 3 from any directory."""
from pathlib import Path
import json
import re

ROOT = Path(__file__).resolve().parents[1]
GAME = ROOT / 'src/POE2Radar.Core/Game'


def constants():
    group = 'Root'
    for line in (GAME / 'Poe1Offsets.cs').read_text(encoding='utf-8-sig').splitlines():
        match = re.search(r'static class (Ui|ItemMods)\b', line)
        if match:
            group = match[1]
        if 'public const ' in line:
            for name, value in re.findall(r'(\w+)\s*=\s*("[^"]*"|0x[\da-fA-F]+|\d+)', line):
                yield group + '.' + name, value.strip('"')
        if 'TextCandidates =' in line:
            yield group + '.TextCandidates', re.findall(r'0x[\da-fA-F]+', line)


def sites():
    # Includes sizes, masks and bounds. These are review locations, not approved offsets.
    for path in sorted(GAME.glob('Poe1Live*.cs')):
        for number, line in enumerate(path.read_text(encoding='utf-8-sig').splitlines(), 1):
            code = line.split('//')[0].strip()
            if re.search(r'0x[\da-fA-F]+|[+*\[]\s*\d+|\b(?:Ptr|Value<\w+>|read|BitConverter\.\w+)\(', code):
                yield dict(file=path.name, line=number, expression=code)


if __name__ == '__main__':
    catalog = json.loads((ROOT/'Poe1Offsets.json').read_text(encoding='utf-8-sig'))
    current = dict(constants())
    saved = {k: v['value'] for k, v in catalog['sourceConstants'].items()}
    changes = {k: dict(code=current.get(k), catalog=saved.get(k))
               for k in sorted(current.keys() | saved.keys()) if current.get(k) != saved.get(k)}
    print(json.dumps(dict(constantDifferences=changes, reviewSites=list(sites())), ensure_ascii=False, indent=2))
