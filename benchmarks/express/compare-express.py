"""Compares an express ABBA run: before (A1, A2) against after (B1, B2), median read time by step, format, dataset, schema, readers and pass.

A change counts only when it is larger than the noise: the larger of the two builds' own run-to-run spreads, and at least 3 %.
Usage: python compare-express.py <express run folder>
"""
import glob
import json
import os
import sys

FLOOR = 0.03
LABELS = ('A1', 'A2', 'B1', 'B2')


def load(root, label, fmt):
    """Median read times of one run, by (step, dataset, schema, readers, repeat), random and sequential passes averaged."""
    found = {}
    for path in glob.glob(os.path.join(root, f'{label}-{fmt}', 'results', '**', 'query-*.json'), recursive=True):
        with open(path, encoding='utf-8-sig') as f:
            step = json.load(f)
        mismatches = step['Values'].get('Mismatches', 0)
        if mismatches:
            raise SystemExit(f'{label} {fmt} {step["Name"]}: {mismatches} mismatches')
        for q in step['Queries']:
            key = (step['Name'], q.get('Dataset') or '', q.get('Schema') or '', q['Readers'], q['Repeat'])
            found.setdefault(key, []).append(q['P50Ms'])
    return {key: sum(values) / len(values) for key, values in found.items()}


def main(root):
    formats = sorted({os.path.basename(p).split('-', 1)[1] for p in glob.glob(os.path.join(root, 'A1-*')) if os.path.isdir(p)})
    if not formats:
        raise SystemExit(f'{root} holds no express run')
    print(f'{root}\nmedian ms per read, random and sequential averaged; A = before, B = after; noise = larger own run-to-run spread, at least 3 %\n')
    print(f'{"step":15} {"format":8} {"dataset":12} {"schema":8} {"pass":9} {"A":>8} {"B":>8} {"change":>7} {"noise":>6}  verdict')
    for fmt in formats:
        runs = {label: load(root, label, fmt) for label in LABELS}
        keys = set(runs['A1'])
        for label in LABELS[1:]:
            missing = keys ^ set(runs[label])
            if missing:
                print(f'skipped, not in every run of {fmt}: {sorted(missing)}', file=sys.stderr)
            keys &= set(runs[label])
        for key in sorted(keys):
            step, dataset, schema, readers, repeat = key
            a1, a2, b1, b2 = (runs[label][key] for label in LABELS)
            a, b = (a1 + a2) / 2, (b1 + b2) / 2
            noise = max(abs(a1 - a2) / a, abs(b1 - b2) / b, FLOOR)
            change = b / a - 1
            verdict = 'faster' if change < -noise else 'slower' if change > noise else 'within noise'
            where = 'dayfiles' if step == 'query-dayfiles' else fmt
            print(f'{step:15} {where:8} {dataset:12} {schema:8} {"r" + str(readers) + (" repeat" if repeat else " first"):9} '
                  f'{a:8.3f} {b:8.3f} {change:+7.1%} {noise:6.1%}  {verdict}')


if __name__ == '__main__':
    if len(sys.argv) != 2:
        raise SystemExit(__doc__)
    main(sys.argv[1])
