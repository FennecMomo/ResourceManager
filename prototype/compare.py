"""Run from repo root after Release builds. Only metadata and local thumbnails are read."""
import json,os
import statistics
import subprocess
import sys
from pathlib import Path

folder = Path(sys.argv[1]).resolve()
tools = {
    'WPF': ['dotnet', 'tools/ServerChecks/bin/Release/net10.0-windows/ResourceManager.ServerChecks.dll', '--gallery-snapshot'],
    'Rust': [os.environ.get('RM_TRIAL_TEST_EXE','prototype/target/release/rm-gallery.exe'), '--bench']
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
        key = [data.pop(k) for k in ('counts','covers','matches','firstIds','ready')]
        if reference is None:
            reference = key
            print('counts / decoded:', key[:2], 'visible covers',key[4],flush=True)
        if key != reference:
            raise ValueError('Search IDs or decoded covers differ')
        samples[name].append(data)
        print(name, {k:round(v,2) for k,v in data.items()}, flush=True)
for name, rows in samples.items():
    print(name, 'median', {k:round(statistics.median(r[k] for r in rows),2) for k in rows[0]})

if len(sys.argv)>2:
    stats={name:{k:round(statistics.median(row[k] for row in records),3) for k in records[0]} for name,records in samples.items()}
    out={'medians':stats,'runs':samples,'validated':{'counts':reference[0],'covers':reference[1],'ready':reference[4],'sameFirstSix':True,'sameSearchResults':True}}
    Path(sys.argv[2]).write_text(json.dumps(out,ensure_ascii=False,indent=2),encoding='utf8')
