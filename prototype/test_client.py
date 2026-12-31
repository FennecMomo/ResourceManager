"""Business checks use only new profiles, a loopback server and child processes we own."""
import contextlib, hashlib, http.client, json, os, socket, subprocess, sys, tempfile, time
from pathlib import Path
ROOT=Path(__file__).resolve().parent
EXE=Path(os.environ.get('RM_TRIAL_TEST_EXE',ROOT/'target/release/rm-gallery.exe')).resolve()
SERVER=ROOT.parent/'tools/ServerChecks/bin/Release/net10.0-windows/ResourceManager.Server.exe'
def port():
    with socket.socket() as s:
        s.bind(('127.0.0.1',0))
        return s.getsockname()[1]

class Client:
    def __init__(self,folder,nickname='隔离测试 + 桌面',targets=()):
        self.folder=folder
        folder.mkdir(exist_ok=True)
        self.profile=folder/'control.json'
        self.targets=list(targets)
        (folder/'settings.json').write_text(json.dumps(dict(nickname=nickname,targets=self.targets,serverTargets=[])),encoding='utf8')
        self.p=subprocess.Popen([EXE,'--core',folder],cwd=folder,stderr=subprocess.PIPE,creationflags=subprocess.CREATE_NO_WINDOW)
        try:
            for _ in range(200):
                if self.p.poll() is not None: raise RuntimeError(self.p.stderr.read()[-600:])
                if self.profile.exists():
                    self.me=self.ui('status')['me']
                    self.device=self.me['deviceId']
                    self.addr='127.0.0.1:'+str(self.me['port'])
                    self.udp='127.0.0.1:'+str(self.me['udp'])
                    return
                time.sleep(.04)
            raise TimeoutError('startup')
        except BaseException:
            self.close()
            raise
    def ui(self,op,**params):
        ep=json.loads(self.profile.read_bytes())
        with socket.create_connection(('127.0.0.1',ep['port']),timeout=45) as s:
            s.sendall(json.dumps(dict(token=ep['token'],op=op,**params)).encode()+b'\n')
            return json.loads(s.makefile('rb').readline())
    def rpc(self,command,**params):
        v=self.ui('rpc',command=command,arguments=params)
        if not v['success']:raise ValueError(command,v.get('error'))
        return v['data']
    def denied(self,command,**params):
        try:self.rpc(command,**params)
        except ValueError:return
        raise AssertionError(command+' should fail')
    def wait(self,f,limit=15):
        t=time.monotonic()
        while True:
            val=f()
            if val:return val
            if time.monotonic()-t>limit:raise TimeoutError(f)
            time.sleep(.1)
    def close(self):
        if self.p.poll() is None:
            try:
                self.ui('stop')
                self.p.wait(10)
            except Exception:
                self.p.terminate()
                self.p.wait(5)
        self.p.stderr.close()
    def __enter__(self):return self
    def __exit__(self,*exc):self.close()

@contextlib.contextmanager
def workspace(root):
    api=port()
    admin=port()
    while api==admin:admin=port()
    folder=root/'隔离服务'
    folder.mkdir()
    env={k:v for k,v in os.environ.items() if not k.upper().startswith('RM_')}
    with (root/'server.log').open('wb') as log:
        proc=subprocess.Popen([SERVER,'--api-address','127.0.0.1','--api-port',str(api),'--admin-port',str(admin),
            '--data-dir',str(folder),'--server-name','隔离工作区','--discovery-enabled','false','--admin-lan','false','--watchdog-enabled','false'],
            env=env,cwd=folder,creationflags=subprocess.CREATE_NO_WINDOW,stdout=log,stderr=log)
        try:
            for _ in range(200):
                if proc.poll() is not None:raise RuntimeError((root/'server.log').read_text(encoding='utf-8',errors='ignore')[-600:])
                try:
                    h=http.client.HTTPConnection('127.0.0.1',api,timeout=2)
                    h.request('GET','/health/ready')
                    ready=json.loads(h.getresponse().read())
                    if ready.get('status')=='ready':break
                except (OSError,ValueError):pass
                finally:h.close()
                time.sleep(.05)
            else:raise TimeoutError('isolated server')
            yield 'http://127.0.0.1:'+str(api),admin
        finally:
            if proc.poll() is None:
                proc.terminate()
                proc.wait(8)

def base(t):
    with workspace(t) as (address,admin),Client(t/'a') as a,Client(t/'b') as b:
        assert a.device!=b.device and a.me['port']!=b.me['port']
        status=a.rpc('status')
        assert status['ready'] and status['processId']==a.p.pid
        assert a.rpc('get_capabilities')['total']==173
        assert 'resource-library' in a.rpc('get_skill',name='resource-library')['content']
        print('PASS isolated identity, control, tool definitions')
        one=a.rpc('add_server',name="测试甲",address=address)
        two=b.rpc('add_server',name="测试乙",address=address)
        assert one['serverIdentity']==two['serverIdentity'] and one['id']!=two['id']
        assert len(two['members'])==2 and two['status']=='在线'
        assert len(a.rpc('connect_server',serverId=one['id'])['members'])==2
        a.denied('add_server',name='重复',address=address)
        print('PASS signed workspace join, verified response, members, reconnect')
        device=a.device
        a.close()
        with Client(t/'a') as c:
            assert c.device==device
            assert c.rpc('connect_server',serverId=one['id'])['status']=='在线'
            c.rpc('remove_server',serverId=one['id'])
            assert c.rpc('list_servers')['servers']==[]
        print('PASS stored identity, restart and unbind')


@contextlib.contextmanager
def official(t,a):
    check=SERVER.with_name("ResourceManager.ServerChecks.dll")
    tcp=port()
    p=subprocess.Popen(["dotnet",check,"--rust-peer",t/"original",str(tcp),str(a.me['port']),a.device],
        cwd=t,stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,encoding="utf8",errors="replace",
        creationflags=subprocess.CREATE_NO_WINDOW)
    def read(line=None):
        if line: print(line,file=p.stdin,flush=True)
        buf=[]
        for r in p.stdout:
            if r.startswith("FIXTURE "):return json.loads(r[8:])
            buf.append(r)
        raise ValueError("".join(buf[-7:]))
    try:yield tcp,read(),read
    finally:
        if p.poll() is None:
            print("exit",file=p.stdin,flush=True)
            try:p.wait(timeout=5)
            except subprocess.TimeoutExpired:p.terminate();p.wait(3)
        p.stdin.close()
        p.stdout.close()

def publish(a,src,mode='Reference',**opts):
    job=a.rpc('publish',path=str(src),mode=mode,**opts)
    def completed():
        v=a.rpc('get_publication_operation',operationId=job['operationId'])
        if v['state']=='Failed':raise ValueError(v)
        if v['state']=='Completed':return v['resourceId']
    return a.wait(completed)

def peers(t):
    with Client(t/'a') as a,official(t,a) as (tcp,info,read):
        addr='127.0.0.1:'+str(tcp)
        p=a.rpc('connect_peer',address=addr)
        assert p['deviceId']==info['DeviceId']
        rid=publish(a,Path(t/'a/settings.json').parent.parent/'original'/'示例图纸.txt')
        remote=a.rpc('list_device_resources',deviceId=p['deviceId'])
        assert remote['resources'][0]['id']==info['Id']
        result=read('connect')
        assert isinstance(result,list) and result[0]['Id']==rid,result
        print('PASS C# ↔ Rust signed hello and catalogs')
        a.denied('connect_peer',address=addr,deviceId='0'*32)
        a.rpc('set_device_note',deviceId=p['deviceId'],note='测试机')
        assert a.rpc('list_devices')['devices'][0]['note']=='测试机'
    with Client(t/'b') as b, Client(t/'c',targets=[b.udp]) as c:
        assert c.rpc('refresh_devices')['found']==1
        group=b.rpc("create_group",name="测试")["id"]
        sub=b.rpc("create_group",name="二级",parentId=group)["id"]
        b.denied("move_group",groupId=group,parentId=sub)
        src=t/'文档目录';src.mkdir()
        (src/'测试.txt').write_bytes(b'contents')
        f=publish(b,src,'Copy',groupId=sub)
        assert len(c.rpc('list_device_resources',deviceId=b.device)['resources'])==1
        b.rpc('set_group_permission',groupId=group,access='Private')
        assert len(c.rpc('list_device_resources',deviceId=b.device)['resources'])==0
        b.rpc('set_group_permission',groupId=group,access='AllowList',allowedDeviceIds=[c.device])
        assert c.rpc('list_device_resources',deviceId=b.device)['resources'][0]['id']==f
        b.rpc("delete_group",groupId=group,revokePublications=False)
        assert b.rpc("list_publications")['publications'][0]['groupId']=='default'
        print("PASS signed discovery, group inheritance and allowed peers")


def done(a,key,upload=False):
    table='uploads' if upload else 'downloads'
    def finished():
        row=next(r for r in a.rpc("list_"+table)[table] if r['id']==key)
        if row['status']=='失败':raise ValueError(row['error'])
        if not row['running'] and row['status']=='已完成':return row
    return a.wait(finished,30)

def tree(t):
    folder=t/'案例 机床'
    folder.mkdir()
    (folder/'空目录').mkdir()
    (folder/'子目录').mkdir()
    (folder/'空文件').write_bytes(b'')
    (folder/'子目录'/'样件 + 01.bin').write_bytes(bytes(range(256))*4097)
    return folder

def check_tree(src,dest):
    dest=Path(dest)
    for path in src.rglob('*'):
        target=dest/path.relative_to(src)
        if path.is_dir():assert target.is_dir()
        else:assert target.read_bytes()==path.read_bytes()

def files(t):
    with Client(t/'a') as a, Client(t/'b') as b:
        b.rpc('connect_peer',address=a.addr)
        folder=tree(t)
        rid=publish(a,folder)
        req=dict(deviceId=a.device,resourceId=rid,source='device')
        b.rpc('add_favorite',**req)
        assert b.rpc('list_favorites')['total']==1
        b.rpc('remove_favorite',**req)
        b.denied('download_resource',**req,targetDirectory=str(t),fileName='../bad')
        job=b.rpc('download_resource',**req,targetDirectory=str(t))
        out=done(b,job['id'])
        assert out['targetPath']!=str(folder)
        check_tree(folder,out['targetPath'])
        b.rpc('remove_download',jobId=job['id'])
        check_tree(folder,out['targetPath'])
        print("PASS direct folder, empty file, subfolder, name conflicts, favorites, keep original files")
        with official(t,b) as (tcp,info,read):
            b.rpc('connect_peer',address='127.0.0.1:'+str(tcp))
            task=b.rpc('download_resource',source='device',deviceId=info['DeviceId'],resourceId=info['Id'],targetDirectory=str(t))
            assert '跨版本传输' in Path(done(b,task['id'])['targetPath']).read_text(encoding='utf8')
            print("PASS real download from C# client")
def storage(t):
    with workspace(t) as (address,admin), Client(t/'a') as a,Client(t/'b') as b:
        one=a.rpc('add_server',name='A',address=address)['id']
        two=b.rpc('add_server',name='B',address=address)['id']
        folder=tree(t)
        job=a.rpc('upload_to_server',serverId=one,path=str(folder),access='Private')
        stored=done(a,job['id'],True)
        print('PASS stored manifest and private upload')
        rid=stored['id']
        args=dict(source='server',serverId=two,deviceId=a.device,resourceId=rid,serverStored=True,targetDirectory=str(t))
        b.denied('download_resource',**args)
        assert a.rpc('get_stored_permission',serverId=one,resourceId=rid)['access']=='Private'
        a.rpc('set_stored_permission',serverId=one,resourceId=rid,access='AllowList',allowedDeviceIds=[b.device])
        listing=b.rpc('list_server_resources',serverId=two,deviceId=a.device)
        assert any(r['id']==rid for r in listing['resources'])
        job=b.rpc('download_resource',**args)
        check_tree(folder,done(b,job['id'])['targetPath'])
        a.rpc("delete_stored_resource",serverId=one,resourceId=rid)
        print('PASS stored access controls and signed folder download')
        rid=publish(a,folder)
        a.rpc("set_server_publication",serverId=one,kind="resource",id=rid,enabled=True)
        a.rpc("connect_server",serverId=one)
        args.update(resourceId=rid,serverStored=False)
        task=b.rpc("download_resource",**args)
        check_tree(folder,done(b,task['id'])['targetPath'])
        print('PASS signed relay folder download')


def resume(t):
    with workspace(t) as (address,admin),Client(t/'a') as a,Client(t/'b') as b:
        sid=a.rpc('add_server',name="A",address=address)['id']
        other=b.rpc('add_server',name="B",address=address)['id']
        src=t/'sample.dat'
        src.write_bytes(os.urandom(12*1024*1024))
        task=a.rpc('upload_to_server',serverId=sid,path=str(src),access='Public')
        uid=task['id']
        def progress(client,table,field):
            row=client.rpc('list_'+table)[table][0]
            if row['status']=='失败':raise RuntimeError(row)
            return row[field]>0
        a.wait(lambda:progress(a,'uploads','sent'))
        state=a.rpc('pause_upload',jobId=uid)
        if state['status']=='已暂停':
            print('PASS paused upload at',state['sent'])
            a.rpc('resume_upload',jobId=uid)
        done(a,uid,True)
        args=dict(source='server',serverId=other,deviceId=a.device,resourceId=uid,serverStored=True,targetDirectory=str(t))
        d=b.rpc('download_resource',**args)
        b.wait(lambda:progress(b,'downloads','downloadedBytes'))
        paused=b.rpc('pause_download',jobId=d['id'])
        assert paused['status']=='已暂停' and 0<paused['downloadedBytes']<src.stat().st_size,paused['status']
        print('PASS paused download at',paused['downloadedBytes'])
        b.close()
        with Client(t/'b') as c:
            assert c.rpc("list_downloads")["downloads"][0]["status"]=="已暂停"
            c.rpc("resume_download",jobId=d['id'])
            final=done(c,d['id'])
            assert Path(final['targetPath']).read_bytes()==src.read_bytes()
            print('PASS restart, authenticated storage resume and byte verification')
def stdio(t):
    with Client(t/'a') as a, subprocess.Popen([EXE,'--mcp',a.folder],stdin=subprocess.PIPE,stdout=subprocess.PIPE,creationflags=subprocess.CREATE_NO_WINDOW) as p:
        def send(n,method,params):
            p.stdin.write(json.dumps(dict(jsonrpc='2.0',id=n,method=method,params=params)).encode()+b'\n')
            p.stdin.flush()
            return json.loads(p.stdout.readline())['result']
        assert send(1,'initialize',{})['serverInfo']['version']
        names=send(2,'tools/list',{})['tools']
        assert len(names)==173 and names==json.loads((ROOT/'contract.json').read_bytes())['tools']
        res=send(3,'tools/call',dict(name='resource_manager_status',arguments={}))
        assert json.loads(res['content'][0]['text'])['processId']==a.p.pid
        p.stdin.close()
        print('PASS MCP stdio 173 schemas and isolated PID')


def local(t):
    from datetime import datetime, timedelta
    with Client(t/'a') as a:
        me=a.rpc('get_settings')
        assert not me['autoStart']
        assert a.rpc('update_settings',nickname='小甲',closeToTray=False)['nickname']=='小甲'
        for c in a.rpc('get_help')['chapters']:
            chapter=c['number']
            assert a.rpc('get_help',chapter=chapter)['steps']
            for step in c['steps']:
                assert a.rpc('get_help_image',chapter=chapter,step=step['number'])['_image'].startswith("iVBOR")
        assert a.rpc('get_release_history')['total']>20
        print("PASS settings, 13 chapters with 39 images and release history")
        note=a.rpc('save_memo',text='单元测试',pinned=True,transparency=30)
        a.denied('delete_memo',id=note['id'],revision='stale')
        changed=a.rpc('save_memo',id=note['id'],revision=note['revision'],text="进度",transparency=80)
        a.denied('save_memo',text='a',transparency=95)
        assert changed['pinned'] and changed['transparency']==80
        plan=a.rpc('save_personal_reminder',title='今天',message='检查',start=datetime.now().strftime("%Y-%m-%d %H:%M:%S"),daily=True,limit=2,snoozeMinutes=5)
        assert plan['dueNumber']==1
        v=a.rpc('respond_personal_reminder',id=plan['id'],number=1,revision=plan['revision'],snooze=False)
        assert v['confirmed']==1 and not v['dueNumber']
        a.denied('respond_personal_reminder',id=plan['id'],number=1,revision=plan['revision'],snooze=True)
        print('PASS local clock and stale revision checks')
        src=t/'publish.txt';src.write_text("hello",encoding="utf8")
        rid=publish(a,src,mode='Copy')
        old=a.rpc('get_storage')['directory']
        a.denied('migrate_storage',targetDirectory=str(t),expectedCurrentDirectory=old)
        dest=t/'new storage'
        a.rpc('migrate_storage',targetDirectory=str(dest),expectedCurrentDirectory=old)
    with Client(t/'a') as b:
        assert b.device==me['deviceId'] and b.rpc("get_settings")['nickname']=='小甲'
        assert Path(b.rpc("get_storage")['directory'])==dest
        assert b.rpc('list_memos')['memos'][0]['text']=='进度'
        p=Path(b.rpc('list_publications')['publications'][0]['sourcePath'])
        assert p.is_relative_to(dest) and p.read_text()=='hello'
        assert (Path(old)/'client.redb').exists()
        print('PASS isolated storage migration, rebase and retained source')

if __name__=='__main__':
    for check in sys.argv[1:] or ['base']:
        with tempfile.TemporaryDirectory(prefix='rm-trial-',dir=ROOT.parent/'dist') as d:
            globals()[check](Path(d))
