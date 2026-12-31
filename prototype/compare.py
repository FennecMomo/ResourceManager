"""Run from repo root after Release builds. Only metadata and local thumbnails are read."""
import json
import statistics
import subprocess
import sys
from pathlib import Path

folder = Path(sys.argv[1]).resolve()
tools = {
    'WPF': ['dotnet', 'tools/ServerChecks/bin/Release/net10.0-windows/ResourceManager.ServerChecks.dll', '--gallery-snapshot'],
    'Rust': ['prototype/target/release/rm-gallery.exe', '--bench']
}
samples = {k: [] for k in tools}
reference = None
for n in range(5):
    for name in list(tools)[::1 if n%2==0 else -1]:
        result = subprocess.run([*tools[name], folder], capture_output=True, timeout=60,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        if result.returncode:
            raise RuntimeError((name, result.returncode, result.stderr[-800:]))
        data = json.loads(result.stdout.splitlines()[-1])
        key = [data.pop(k) for k in ('counts','covers','matches')]
        if reference is None:
            reference = key
            print('counts / decoded:', key[:2], flush=True)
        if key != reference:
            raise ValueError('Search IDs or decoded covers differ')
        samples[name].append(data)
        print(name, {k:round(v,2) for k,v in data.items()}, flush=True)
for name, rows in samples.items():
    print(name, 'median', {k:round(statistics.median(r[k] for r in rows),2) for k in rows[0]})
