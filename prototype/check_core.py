"""Loopback-only integration test. No production files or live workspaces."""
from pathlib import Path
import os, shutil, sys, subprocess, tempfile, json, socket, time, hashlib, threading, http.server

exe = Path(sys.argv[1]).resolve()
children = {}
def request(root, op='status', **data):
    ep=json.loads((root/'control.json').read_bytes())
    with socket.create_connection(('127.0.0.1', ep['port']), 3) as s:
        s.sendall(json.dumps(dict(op=op,token=ep['token'],**data)).encode()+b'\n')
        return json.loads(s.makefile('rb').readline())

def launch(root):
    p=subprocess.Popen([exe,'--core',root],creationflags=subprocess.CREATE_NO_WINDOW)
    children[root]=p
    for _ in range(100):
        if p.poll() is not None: raise RuntimeError('core failed')
        if (root/'control.json').exists():return request(root)
        time.sleep(.05)
    raise TimeoutError('core')

def wait(root):
    for _ in range(200):
        v=request(root)
        if not v['busy'] and (v.get('job') or {}).get('status')!='接收中':return v
        time.sleep(.05)
    raise TimeoutError('job')

class Workspace(http.server.BaseHTTPRequestHandler):
    def log_message(self,*args): pass
    def do_GET(self):
        assert self.path in ('/health/ready','/api/v1/workspace/capabilities')
        self.send_response(200)
        self.end_headers()
        self.wfile.write(json.dumps(dict(protocol='workspace-v1',serverId='a'*32,status='ready',publicKey='fixture',name='隔离测试',version='0.14.3')).encode())

with tempfile.TemporaryDirectory(prefix='rm-core-') as tmp, http.server.HTTPServer(('127.0.0.1',0),Workspace) as server:
    threading.Thread(target=server.serve_forever,daemon=True).start()
    a,b=[Path(tmp)/name for name in ('测试甲','测试乙')]
    try:
        dest=launch(b)['me']
        cfg=dict(targets=['127.0.0.1:'+str(dest['udp'])],server=dict(address='127.0.0.1:'+str(server.server_port),id='a'*32,publicKey='fixture'))
        a.mkdir()
        def save(): (a/'settings.json').write_text(json.dumps(cfg),encoding='utf8')
        save()
        pid=launch(a)['pid']
        assert subprocess.run([exe,'--core',a],timeout=4,creationflags=subprocess.CREATE_NO_WINDOW).returncode==0
        assert request(a)['pid']==pid
        request(a,'inspect')
        assert wait(a)['server']['online']
        cfg['server']['publicKey']='wrong'
        save()
        request(a,'inspect')
        assert not wait(a)['server']['online']
        print('PASS single core, reconnect, workspace identity and mismatch')
        name='机械臂 数据.bin'
        src=b/'shared'/name
        src.write_bytes(bytes(range(256))*65536)
        request(a,'discover')
        peers=wait(a)['peers']
        assert len(peers)==1 and peers[0]['deviceId']==dest['deviceId']
        request(a,'browse',deviceId=dest['deviceId'])
        item=wait(a)['files'][0]
        def fetch():
            return request(a,'download',id=item['id'],deviceId=dest['deviceId'])
        assert fetch()['job']['status']=='接收中'
        # Disconnect the controller, then reconnect without re-launching the worker.
        time.sleep(.5)
        v=wait(a)
        output=a/'downloads'/name
        assert v['pid']==pid and v['job']['status']=='完成',v['job']
        assert output.read_bytes()==src.read_bytes()
        assert hashlib.sha256(src.read_bytes()).hexdigest()==v['job']['sha256']
        print('PASS UDP discovery, HTTP list and download, detached controller, SHA-256', v['job']['bytes'])
        output.write_bytes(b'keep')
        fetch()
        assert '未覆盖' in wait(a)['job']['status'] and output.read_bytes()==b'keep'
        output.unlink()
        src.write_bytes(b'short')
        fetch()
        assert '失败' in wait(a)['job']['status'] and not list((a/'downloads').iterdir())
        print('PASS conflict and truncated response cleanup')
        if len(sys.argv)>2:
            cfg['server']['publicKey']='fixture'
            base=Path(tmp)/'hidden'
            rt=base/'runtime'
            (rt/'shared').mkdir(parents=True)
            (rt/'shared'/'RM-Example.txt').write_bytes(b'RM isolated test file')
            (rt/'settings.json').write_text(json.dumps(cfg),encoding='utf8')
            shutil.copytree(sys.argv[2],base/'sample')
            try:
                ids=[]
                for _ in range(2):
                    r=subprocess.run([exe,'--check-core',base/'sample'],capture_output=True,check=True,
                        env={**os.environ,'RM_PREVIEW_DIR':str(base),'RM_LOOPBACK_CHECK':'1'},timeout=20)
                    ids.append(int(r.stdout.splitlines()[0]))
                    assert request(rt)['server']['online']
                assert ids[0]==ids[1] and request(rt)['job']['status']=='完成'
                print('PASS hidden pages, actual self-download, reopen, same PID')
            finally:
                if (rt/'control.json').exists():
                    request(rt,'stop')
                    for _ in range(100):
                        if not (rt/'control.json').exists():break
                        time.sleep(.05)
                    assert not (rt/'control.json').exists()
    finally:
        for path,p in children.items():
            if p.poll() is None:
                try:
                    request(path,'stop')
                    p.wait(4)
                except Exception:
                    p.terminate()
                    p.wait(4)
        server.shutdown()
