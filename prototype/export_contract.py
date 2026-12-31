"""Capture the official, unconnected stdio catalog for Rust (no profile calls)."""
import json
import os
import subprocess
import sys
from pathlib import Path

def export(exe):
    with subprocess.Popen([exe,'--mcp'],creationflags=subprocess.CREATE_NO_WINDOW,
                          env={**os.environ, 'RESOURCEMANAGER_CLIENT_PID':'0'},
                          stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,
                          encoding='utf-8') as process:
        def rpc(n,method,**params):
            msg=dict(jsonrpc='2.0',method=method,params=params)
            if n: msg['id']=n
            print(json.dumps(msg),file=process.stdin,flush=True)
            if n:
                for line in process.stdout:
                    obj=json.loads(line)
                    if obj.get('id')==n:return obj['result']
                raise RuntimeError(method)
        init=rpc(1,'initialize',protocolVersion='2025-03-26',capabilities={},clientInfo=dict(name='catalog',version='1'))
        rpc(None,'notifications/initialized')
        tools=rpc(2,'tools/list')['tools']
        process.stdin.close()
    assert len({t['name'] for t in tools})==len(tools)==173
    assert all(t['name'].startswith("resource_manager_") and not t['name'].startswith("resource_manager_admin_") for t in tools)
    return dict(instructions=init['instructions'],tools=sorted(tools,key=lambda t:t['name']))

if __name__=='__main__':
    data=export(sys.argv[1])
    out=Path(__file__).with_name('contract.json')
    out.write_text(json.dumps(data,ensure_ascii=False,indent=1)+'\n',encoding='utf8')
    fixture=Path(sys.argv[1]).resolve().with_name('ResourceManager.ServerChecks.dll')
    for name in ['help','tool-help']:
        result=subprocess.check_output(['dotnet',fixture,'--rust-'+name],creationflags=subprocess.CREATE_NO_WINDOW)
        out.with_name(name+'.json').write_text(json.dumps(json.loads(result),ensure_ascii=False,indent=1)+'\n',encoding='utf8')
    print(len(data['tools']),out.stat().st_size)
