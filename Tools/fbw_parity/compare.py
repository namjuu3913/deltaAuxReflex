"""Compare C++ / C# FBW output CSVs. Usage: python compare.py cpp.csv cs.csv"""
import sys

a = [l.split(",") for l in open(sys.argv[1]).read().split()]
b = [l.split(",") for l in open(sys.argv[2]).read().split()]
assert len(a) == len(b), (len(a), len(b))
worst, worst_i, flag_diff = 0.0, -1, 0
for ra, rb in zip(a, b):
    for x, y in zip(ra[1:7], rb[1:7]):
        x, y = float(x), float(y)
        d = abs(x - y) / max(1.0, abs(x))
        if d > worst:
            worst, worst_i = d, int(ra[0])
    flag_diff += ra[7:] != rb[7:]
holds = sum(int(r[7]) for r in a)
print(f"steps={len(a)}  holding steps={holds}  worst rel diff={worst:.3g} (step {worst_i})  flag mismatches={flag_diff}")
sys.exit(0 if worst < 1e-4 and flag_diff == 0 else 1)
