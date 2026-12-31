"""Small idle sample of processes launched for this trial. No systemwide tracing.
Run on Windows with RM_TRIAL_TEST_EXE pointing at an assembled local package.
"""
import ctypes as C
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import time
from test_client import Client,EXE,ROOT
from trial_package import assemble

kernel=C.WinDLL('kernel32',use_last_error=True)
kernel.OpenProcess.argtypes=[C.c_uint32,C.c_int,C.c_uint32]
kernel.OpenProcess.restype=C.c_void_p
kernel.CloseHandle.argtypes=[C.c_void_p]
kernel.GetProcessTimes.argtypes=[C.c_void_p]+[C.POINTER(C.c_int64)]*4
class Memory(C.Structure):
    _fields_=[('size',C.c_uint32),('faults',C.c_uint32)]+[(k,C.c_size_t) for k in
        ('peak','working','peakPaged','paged','peakNonPaged','nonPaged','pagefile','peakPagefile','private')]
psapi=C.WinDLL('psapi',use_last_error=True)
psapi.GetProcessMemoryInfo.argtypes=[C.c_void_p,C.POINTER(Memory),C.c_uint32]

def read(pid):
    handle=kernel.OpenProcess(0x410,False,pid)
    if not handle:raise C.WinError(C.get_last_error())
    try:
        memory=Memory()
        memory.size=C.sizeof(Memory)
        times=[C.c_int64() for _ in range(4)]
        if not psapi.GetProcessMemoryInfo(handle,C.byref(memory),memory.size):raise C.WinError(C.get_last_error())
        if not kernel.GetProcessTimes(handle,*map(C.byref,times)):raise C.WinError(C.get_last_error())
        return (memory.working/1048576,memory.private/1048576,(times[2].value+times[3].value)/10000000)
    finally:kernel.CloseHandle(handle)

def sample(pids):
    time.sleep(1)
    pre={k:read(v) for k,v in pids.items()}
    then=time.monotonic()
    time.sleep(3)
    elapsed=time.monotonic()-then
    out={}
    for k,pid in pids.items():
        ws,commit,cpu=read(pid)
        out[k]={'workingSetMiB':round(ws,2),'privateMiB':round(commit,2),
                'cpuSeconds':round(cpu-pre[k][2],4),'elapsedSeconds':round(elapsed,2)}
    return out

def run(t):
    with Client(t/'empty',offlineUpdates=True) as standalone:
        empty=sample({'standaloneCore':standalone.p.pid})
    program=assemble(EXE,EXE.parent/'lab/host',EXE.parent/'sample',t/'bundle')
    test=Client.__new__(Client)
    test.folder=program.parent/'lab/runtime';test.profile=test.folder/'control.json'
    test.p=subprocess.Popen([program,'--lab-core'],cwd=program.parent,stderr=subprocess.PIPE,
        creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        def ready():
            if test.p.poll() is not None:raise RuntimeError(test.p.stderr.read()[-400:])
            if not test.profile.exists():return None
            state=test.rpc('ui_lab_status')
            if state and state['state']=='failed':raise RuntimeError(state['message'])
            return state if state and state['state']=='ready' else None
        status=test.wait(ready,70)
        assert status['ownerPid']==test.p.pid
        ids={'labCore':test.p.pid,'labServer':status['serverPid'],'labPeer':status['peerPid']}
        assert len(set(ids.values()))==3
        populated=sample(ids)
        test.ui("stop")
        test.p.wait(20)
        assert test.p.returncode==0
        return {**empty,**populated}
    finally:test.close()

if __name__=='__main__':
    with tempfile.TemporaryDirectory(prefix='rm-trial-mem-',dir=ROOT.parent/'dist') as work:
        result=run(Path(work))
    print(json.dumps(result,indent=2))
    if len(sys.argv)>1:Path(sys.argv[1]).write_text(json.dumps(result,indent=2),encoding='utf8')
