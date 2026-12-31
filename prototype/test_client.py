"""Business checks use only new profiles, a loopback server and child processes we own."""
import http.server, threading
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
    def __init__(self,folder,nickname='隔离测试 + 桌面',targets=(),**config):
        self.folder=folder
        folder.mkdir(exist_ok=True)
        self.profile=folder/'control.json'
        self.targets=list(targets)
        (folder/'settings.json').write_text(json.dumps(dict(nickname=nickname,targets=self.targets,serverTargets=[],**config)),encoding='utf8')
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
    def rpc(self,op_name,**params):
        v=self.ui('rpc',command=op_name,arguments=params)
        if not v['success']:raise ValueError(op_name,v.get('error'))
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
            '--data-dir',str(folder),'--upload-dir',str(root/'uploads'),'--server-name','隔离工作区','--discovery-enabled','false','--admin-lan','false','--watchdog-enabled','false'],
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
        print('PASS C# <-> Rust signed hello and catalogs')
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


def library(t):
    with workspace(t) as (address,_),Client(t/'a') as a, Client(t/'b') as b:
        one=a.rpc('add_server',name='隔离A',address=address)['id']
        two=b.rpc('add_server',name='隔离B',address=address)['id']
        def A(op,**kw):return a.rpc('library_'+op,serverId=one,**kw)
        def B(op,**kw):return b.rpc('library_'+op,serverId=two,**kw)
        f=A('create_folder',name="装配")
        sub=A('create_folder',parent="装配",name="电气")
        folder=tree(t)
        p=A('publish',path=str(folder),name="机器人控制",category='模型',tags=['#机械','控制'],description='验证',coverStyle='auto',coverBadge='ARM')
        item=p['item']
        key=item['id']
        assert B('search',query="jqr",tag='机械')['items'][0]['id']==key
        cover=B('get_cover',itemId=key)
        assert cover['mimeType']=='image/png' and cover['_image'].startswith('iVBOR')
        A('reference',itemId=key,folder='装配/电气')
        assert not A('get',itemId=key)['canDelete']
        assert B('search',folder='装配')['total']==1
        assert A('list_folders')['folders'][0]['path']=='装配'
        cached=B('cache')
        assert Path(cached['directory'],'library.json').exists()
        result=B('fetch',itemId=key,targetDirectory=str(t))
        check_tree(folder,Path(result['path']))
        assert A('get',itemId=key)['item']['downloads']==1
        print('PASS live catalog, cover, pinyin, references, signed folder fetch')
        b.denied('library_edit',serverId=two,itemId=key,name="无权",revision=item['revision'])
        q=B('propose_change',itemId=key,requestEdit=True,message="协作")
        assert A("list_requests")['total']==1
        A("review_requests",requestIds=[q["id"]],approve=True)
        assert B('get',itemId=key)['canEdit']
        src=t/'新图纸.txt'
        src.write_bytes('版本二'.encode())
        B('commit',path=str(src),itemId=key,note='v2',baseVersion=1)
        assert len(B('check_updates')['updates'])==1
        B('ignore_update',itemId=key,version=2)
        assert B('check_updates')['updates'][0]['ignored']
        result=A('fetch',itemId=key,targetDirectory=str(t))
        assert Path(result['path']).read_bytes()==src.read_bytes()
        a.denied('library_commit',serverId=one,path=str(src),itemId=key,note='stale',baseVersion=1)
        A("set_editor",itemId=key,deviceId=b.device,allow=False)
        print("PASS editor grant/withdraw, version conflict, update and ignore")
        A('unreference',itemId=key,folder='装配/电气')
        item=A('get',itemId=key)['item']
        item=A('edit',itemId=key,revision=item['revision'],name='更新名称',coverStyle='project')['item']
        item=A('move',itemId=key,revision=item['revision'],folder='装配/电气')['item']
        A("set_project_member",projectId=f['folder']['id'],deviceId=b.device,allow=True)
        assert B('get',itemId=key)['canEdit']
        item=A('set_visibility',itemId=key,revision=item['revision'],hidden=True)['item']
        assert B('search')['total']==0
        item=A('set_visibility',itemId=key,revision=item['revision'],hidden=False)['item']
        A('delete',itemId=key,revision=item['revision'],baseVersion=2)
        trash=A("list_trash")['items'][0]
        item=A("restore",itemId=key,revision=trash['revision'],baseVersion=2)['item']
        A('delete',itemId=key,revision=item['revision'],baseVersion=2)
        trash=A("list_trash")['items'][0]
        assert A('purge',itemId=key,revision=trash['revision'],baseVersion=2)['purged']
        A('delete_folder',folder='装配/电气')
        A('rename_folder',folder='装配',name='训练')
        A('delete_folder',folder='训练')
        print('PASS project rights, visibility, restore, purge, folder management')
        skill=t/'skill'
        skill.mkdir()
        a.denied('library_publish',serverId=one,path=str(skill),name='Skill',category='Skill')
        (skill/'SKILL.md').write_text('# test',encoding='utf8')
        assert A('publish',path=str(skill),name='Skill',category='Skill')['item']['category']=='Skill'
        print('PASS SkillsHub folder validation')


def sites(t):
    import zipfile
    with workspace(t) as (address,_),Client(t/'web-a') as a,Client(t/'web-b') as b:
        sid=a.rpc("add_server",name="隔离",address=address)['id']
        sid2=b.rpc("add_server",name="隔离",address=address)['id']
        def send(op,**kw):return a.rpc(op,serverId=sid,**kw)
        a.denied("publish_website",serverId=sid,name='测试',address='file:///c:/')
        s=send("publish_website",name="旧网站",address="https://example.org")['website']
        assert s['publisher']=='' and not s['hosted']
        assert send("list_websites",query="jwwz"[:2])["total"]==1
        b.denied('remove_website',serverId=sid2,websiteId=s['id'],revision=s['revision'])
        k=send('update_website',websiteId=s['id'],revision=s['revision'],name='新名称')['website']
        assert k['revision']>s['revision']
        assert send("remove_website",websiteId=k['id'],revision=k['revision'])['removed']
        zip_path=t/'站点.zip'
        for i in [1,2]:
            with zipfile.ZipFile(zip_path,'w') as z:z.writestr('index.html',f'<!doctype html><body>Version {i}</body>')
            if i==1:s=send('deploy_website',path=str(zip_path),name='演示')['website']
            else:s=send('replace_website_package',websiteId=s['id'],revision=s['revision'],path=str(zip_path))['website']
            assert s['hosted'] and send('check_website',websiteId=s['id'])['status']=='在线'
            c=http.client.HTTPConnection('127.0.0.1',s['port'],timeout=3)
            c.request('GET','/')
            assert f'Version {i}'.encode() in c.getresponse().read()
            c.close()
        send("remove_website",websiteId=s['id'],revision=s['revision'])
        print('PASS blank publisher, ownership, deploy, replace, live HTTP and unlink')
        if os.environ.get('RM_TRIAL_SIGNED_SITE'):
            # The same signed WorkshopSite that the WPF checks use. Never contact a real workspace.
            backend=Path(os.environ['RM_TRIAL_SIGNED_SITE']).resolve(strict=True)
            site=send('deploy_website',path=str(backend),name='工作站访问记录')['website']
            def visit(method,path='/api/visits'):
                assert site['backend'] and site['address']==f"http://127.0.0.1:{site['port']}/"
                conn=http.client.HTTPConnection('127.0.0.1',site['port'],timeout=8)
                try:
                    conn.request(method,path)
                    response=conn.getresponse()
                    data=response.read()
                    assert response.status==200,response.status
                    return json.loads(data)['visits'] if path!="/" else data.decode('utf8')
                finally:conn.close()
            assert '工作站访问记录' in visit('GET','/') and visit('GET')==0
            assert visit('POST')==1 and visit('GET')==1
            old=site
            site=send('replace_website_package',websiteId=old['id'],revision=old['revision'],path=str(backend))['website']
            assert old['address']==site['address'] and old['revision']+1==site['revision']
            assert visit('GET')==1 and visit('POST')==2 and visit('GET')==2
            assert send('remove_website',websiteId=site['id'],revision=site['revision'])['removed']
            assert send("list_websites")['total']==0
            print('PASS signed WorkshopSite on loopback, GET 0, POST 1, GET 1, replace at same URL, GET 1, POST 2, GET 2, withdraw')


def projects(t):
    with workspace(t) as (address,admin),Client(t/'a') as a,Client(t/'b') as b:
        one=a.rpc("add_server",name="一",address=address)['id']
        two=b.rpc("add_server",name="二",address=address)['id']
        created=a.rpc('project_create',serverId=one,name='Rust 实训',teamDirectory='训练/设备',teamAlias='公共名称')
        p=created['project']
        pid=p['id']
        def A(op,**kwargs):return a.rpc('project_'+op,serverId=one,projectId=pid,**kwargs)
        def B(op,**kwargs):return b.rpc('project_'+op,serverId=two,projectId=pid,**kwargs)
        A('organize',scope='personal',alias='我的名称',directory='我的/常用')
        listed=A('list')
        print('Git',listed['gitRuntime'])
        assert listed['hasGit'] and listed['hasLfs']
        assert listed['projects'][0]['directory']=='我的/常用'
        edit=A('organize',scope='team',alias='团队标注',directory='研发/工具',organizationRevision=p['organizationRevision'])['project']
        assert edit["displayName"]=='我的名称'
        assert A('organize',scope='personal',alias='',inheritDirectory=True)['project']['directory']=='研发/工具'
        assert not B('list')['projects']
        B('request_access')
        edit=A('list')['projects'][0]
        A('set_member',deviceId=b.device,revision=edit['revision'],role='write')
        assert B('list')['projects'][0]['displayName']=='团队标注'
        print('PASS team organization, personal precedence, access request and role')
        root=t/'工程甲'
        root.mkdir()
        (root/'Assets').mkdir()
        (root/'ProjectSettings').mkdir()
        (root/'Assets/机械.fbx').write_bytes(os.urandom(1024*256))
        (root/'readme.md').write_text("1")
        st=A('attach',path=str(root),initialize=True)
        def expected(x):return dict(path=x['path'],expectedBranch=x['branch'],expectedHead=x['head'])
        old=expected(st)
        st=A('commit',files=[v['path'] for v in st['files']],message='第一版',**old)
        a.denied('project_push',projectId=pid,serverId=one,**old)
        st=A('push',**expected(st))
        assert st['head']==st['remoteHead']
        target=t/'工程乙'
        clone=B('clone',path=str(target))
        assert (target/'Assets/机械.fbx').read_bytes()==(root/'Assets/机械.fbx').read_bytes()
        print('PASS initialize, selective commit, expectedHead, push, clone, real LFS bytes')
        (root/'readme.md').write_text("2")
        st=A('commit',files=['readme.md'],message='第二版',**expected(st))
        A('push',**expected(st))
        fetched=B('fetch',path=str(target))
        assert fetched['behind']==1
        (target/'unsaved').write_text('keep')
        b.denied('project_pull',serverId=two,projectId=pid,**expected(fetched))
        assert (target/'unsaved').read_text()=='keep'
        (target/'unsaved').unlink()
        B('pull',**expected(fetched))
        assert (target/'readme.md').read_text()=='2'
        assert len(A('history')['commits'])==2
        assert len(B('history',path=str(target))['commits'])==2
        B('unlink',path=str(target))
        assert (target/'readme.md').read_text()=='2'
        fresh=A('list')['projects'][0]
        assert A('archive',revision=fresh['revision'],archived=True)['project']['archived']
        print('PASS fast-forward only, dirty state retained, histories, unlink and archive')


def text_and_chat(t):
    with Client(t/'a') as a, Client(t/'b') as b, Client(t/'c') as c:
        b.rpc('connect_peer',address=a.addr)
        c.rpc('connect_peer',address=a.addr)
        sent=a.rpc('send_message',deviceId=b.device,text='机械臂 + 资料')
        def messages(sender,peer):return sender.rpc('list_messages',deviceId=peer.device)['messages']
        b.wait(lambda:messages(b,a))
        assert messages(b,a)[0]['text']=='机械臂 + 资料'
        assert b.rpc('list_conversations')['conversations'][0]['unread']==1
        b.rpc('mark_conversation_read',deviceId=a.device)
        assert a.wait(lambda:messages(a,b)[0].get('progress',{}).get('read'))
        b.rpc('mute_conversation',deviceId=a.device,minutes=10)
        assert b.rpc('list_conversations')['conversations'][0]['mutedUntilUtc']
        picture=ROOT.parent/'ResourceManager.App'/'Assets'/'ResourceManager.png'
        job=a.rpc('send_private_resource',path=str(picture),deviceId=b.device,mode='Copy')
        def op():
            status=a.rpc('get_private_resource_operation',operationId=job['operationId'])
            if status['state']=='Failed':raise ValueError(status)
            if status['state']=='Completed':return status['messageId']
        mid=a.wait(op)
        b.wait(lambda:len(messages(b,a))==2)
        outgoing=messages(a,b)[-1]
        assert outgoing['resourceId'].startswith('private-') and outgoing['isImage']
        assert not a.rpc('list_publications')['publications']
        c.denied("download_resource",source="device",deviceId=a.device,private=True,resourceId=outgoing['resourceId'],targetDirectory=str(t))
        image=b.rpc("get_message_image",deviceId=a.device,messageId=mid,outgoing=False)
        assert image['_image'].startswith('iVBOR')
        dest=t/'dest';dest.mkdir()
        saved=a.rpc("save_sent_image",deviceId=b.device,messageId=mid,targetDirectory=str(dest))
        assert Path(saved['path']).read_bytes()==picture.read_bytes()
        task=b.rpc("download_message_resource",deviceId=a.device,messageId=mid,targetDirectory=str(t))
        assert Path(done(b,task['jobId'])['targetPath']).read_bytes()==picture.read_bytes()
        assert a.wait(lambda:messages(a,b)[-1]['progress']['downloadState']=='已完成')
        print("PASS signed conversations, delivery, read, mute, private images, no third-party access and progress")
        copied=Path(a.rpc('get_message_resource',deviceId=b.device,messageId=mid,outgoing=True)['path'])
        assert copied.is_file() and copied!=picture
        assert not a.rpc("cancel_message",deviceId=b.device,messageId=mid)['warnings']
        assert not copied.exists() and picture.is_file()
        assert Path(done(b,task['jobId'])['targetPath']).read_bytes()==picture.read_bytes()
        assert a.rpc('clean_private_copies')['removed']==0
        b.denied('get_message_resource',deviceId=a.device,messageId=mid,outgoing=False)
        folder=tree(t)
        pub=publish(a,folder)
        a.rpc('send_resource_card',deviceId=b.device,resourceId=pub)
        b.wait(lambda:len(messages(b,a))==3)
        a.rpc('send_resource_reminder',deviceId=b.device,resourceId=pub)
        assert len(b.rpc('list_resource_reminders')['reminders'])==1
        b.rpc('dismiss_resource_reminder',deviceId=a.device,resourceId=pub)
        assert len(b.rpc('list_resource_reminders')['reminders'])==0
        b.rpc('clear_conversation',deviceId=a.device)
        assert not messages(b,a)
        # Retire one conversation atomically without disturbing the neighbor or a source.
        def send_to(recipient,path,mode):
            k=a.rpc('send_private_resource',deviceId=recipient.device,path=str(path),mode=mode)['operationId']
            result=a.wait(lambda:(j if (j:=a.rpc('get_private_resource_operation',operationId=k))['state']=='Completed' else None))
            return Path(a.rpc('get_message_resource',deviceId=recipient.device,messageId=result['messageId'],outgoing=True)['path'])
        one=send_to(b,picture,'Copy')
        two=send_to(c,picture,'Copy')
        ref=send_to(b,picture,'Reference')
        assert ref==picture and one!=two and one.is_file() and two.is_file()
        assert not a.rpc('clear_conversation',deviceId=b.device)['warnings']
        assert not one.exists() and ref.is_file() and two.is_file() and not messages(a,b)
        assert messages(a,c) and Path(saved['path']).read_bytes()==ref.read_bytes()
        orphan=a.folder/'private'/('private-'+'b'*32)
        orphan.mkdir();(orphan/'orphan.tmp').write_bytes(b'orphan')
        assert a.rpc('clean_private_copies')['removed']==1 and not orphan.exists() and two.exists()
        print('PASS revoke and clear remove owned copies only, preserve sources, another conversation and downloads')
        # A 2x2 grayscale TIFF, stored as a single uncompressed strip. No extra decoder fixture.
        import struct
        fields=[(256,4,2),(257,4,2),(258,3,8),(259,3,1),(262,3,1),(273,4,122),(277,3,1),(278,4,2),(279,4,4)]
        tif=t/'现场图.tif'
        tif.write_bytes(b'II'+struct.pack('<HIH',42,8,len(fields))+b''.join(struct.pack('<HHII',tag,kind,1,value) for tag,kind,value in fields)+bytes([0,0,0,0,16,32,64,128]))
        send_to(c,tif,'Copy')
        c.wait(lambda:len(messages(c,a))==2)
        last=messages(c,a)[-1]
        assert last['isImage']
        result=c.rpc('ui_chat_image',deviceId=a.device,messageId=last['messageId'],outgoing=False)
        assert result['_image'].startswith('iVBOR') and Path(result["originalPath"]).read_bytes()==tif.read_bytes()
        print('PASS TIFF preview in extensionless receive cache, original bytes preserved')
        with official(t,a) as (tcp,info,read):
            a.rpc('connect_peer',address='127.0.0.1:'+str(tcp))
            assert isinstance(read("connect"),list)
            assert read('chat')['State']=='Delivered'
            ch=info['DeviceId']
            assert a.rpc('list_messages',deviceId=ch)['messages'][0]['text']=='来自 C# 的消息'
            a.rpc("send_message",deviceId=ch,text="收到 C# 消息")
            a.wait(lambda:a.rpc('list_messages',deviceId=ch)['messages'][-1]['state']=='Delivered')
            a.rpc("send_private_resource",deviceId=ch,path=str(picture))
            a.wait(lambda:any(m['kind']=='PrivateResource' and m['state']=='Delivered' for m in a.rpc('list_messages',deviceId=ch)['messages']))
            print("PASS cards and reminders, revoke, C# <-> Rust chat, C# receives Rust private image")


def ai_scope(t):
    exe=t/'codex.exe'
    subprocess.run(['rustc',ROOT/'fixture_classifier.rs','-o',exe],creationflags=subprocess.CREATE_NO_WINDOW,check=True)
    scope=t/'approved'
    scope.mkdir()
    (scope/'.git').mkdir()
    (scope/'.git'/'secret.txt').write_bytes(b'private-key')
    (scope/'model.txt').write_bytes(b'fixture sample 42')
    (t/'other.txt').write_bytes(b'private-key')
    with Client(t/'a') as a,Client(t/'b') as b:
        b.rpc('connect_peer',address=a.addr)
        b.rpc('set_ai_cli',executable=str(exe))
        auth=b.rpc('save_ai_scope',deviceId=a.device,directory=str(scope),autoApprove=False)
        row=a.rpc('request_ai_search',deviceId=b.device,question='find sample')
        req=dict(deviceId=b.device,requestId=row['id'])
        assert row['state']=='AwaitingApproval' and 'directory' not in row
        assert b.rpc('list_ai_requests')['requests'][0]['question']=='find sample'
        b.rpc('approve_incoming_ai_request',deviceId=a.device,requestId=row['id'],scopeId=auth['id'])
        def wait():
            s=a.rpc('get_ai_request',**req)
            if s['state'] not in ['Sending','Running']:return s
        ready=a.wait(wait)
        assert ready['state']=='Ready' and ready['files'][0]['relativePath']=='model.txt',ready
        a.rpc('continue_ai_request',question='select sample',**req)
        next_turn=a.wait(wait)
        assert next_turn['turns']==2 and 'directory' not in next_turn
        a.rpc('send_ai_result',fileId=next_turn['files'][0]['id'],**req)
        assert a.wait(wait)['files'][0]['messageId']
        a.wait(lambda:a.rpc('list_messages',deviceId=b.device)['total']==1)
        a.rpc('cancel_ai_request',**req)
        b.rpc('save_ai_scope',deviceId=a.device,directory=str(scope),autoApprove=True)
        row=a.rpc('request_ai_search',deviceId=b.device,question='try-outside',scopeId=auth['id'])
        req['requestId']=row['id']
        assert a.wait(wait)['state']=='Failed'
        b.rpc('remove_ai_scope',deviceId=a.device,scopeId=auth['id'])
        assert b.rpc('get_ai_settings')['scopes']==[]
        print('PASS mock CLI request, approval, excerpts, next turn, scoped transfer and rejection of outside path')


def feedback(t):
    with workspace(t) as (address,admin),Client(t/'a') as a:
        sid=a.rpc('add_server',name='隔离反馈',address=address)['serverIdentity']
        v=a.rpc('refresh_feedback_targets')
        assert v["serverIdentity"]==sid
        a.rpc('select_feedback_target',target='LanServer')
        draft=a.rpc('get_feedback_draft')
        src=t/'日志.txt';src.write_bytes('独立模拟附件'.encode())
        edit=a.rpc('save_feedback_draft',draftVersion=draft['draftVersion'],category="Problem",title='测试',body='隔离环境反馈',addAttachmentPaths=[str(src)])
        assert len(edit['attachments'])==1
        a.denied('save_feedback_draft',draftVersion=draft['draftVersion'],title='冲突')
        a.denied('submit_feedback',draftVersion=edit['draftVersion'],target="LanServer",serverIdentity='wrong')
        receipt=a.rpc('submit_feedback',draftVersion=edit['draftVersion'],target="LanServer",serverIdentity=sid)
        assert receipt['status']=='PendingReview'
        sub=receipt['submissionId']
        assert a.rpc('get_feedback',submissionId=sub)['title']=='测试'
        a.denied('delete_feedback_history',submissionId=sub)
        assert a.rpc('refresh_feedback',submissionId=sub)['status']=='PendingReview'
        assert a.rpc('close_feedback',submissionId=sub)['status']=='UserClosed'
        a.rpc('delete_feedback_history',submissionId=sub)
        assert a.rpc('list_feedback')['total']==0 and src.exists()
        print('PASS private draft, stale version, attachment upload, refreshed status and local history')


class LocalRouter(http.server.BaseHTTPRequestHandler):
    def log_message(self,*args):pass
    def send_xml(self,s):
        self.send_response(200)
        self.end_headers()
        self.wfile.write(s.encode())
    def do_GET(self):
        self.send_xml('<root><device><UDN>fixture</UDN><friendlyName>Test</friendlyName><serviceList><service><serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType><controlURL>/control</controlURL></service></serviceList></device></root>')
    def do_POST(self):
        self.rfile.read(int(self.headers.get('Content-Length',0)))
        assert self.path=='/control' and 'GetExternalIPAddress' in self.headers['SOAPAction']
        self.send_xml('<root><NewExternalIPAddress>192.0.2.11</NewExternalIPAddress></root>')

def router(t):
    with http.server.HTTPServer(('127.0.0.1',0),LocalRouter) as igd:
        threading.Thread(target=igd.serve_forever,daemon=True).start()
        try:
            with Client(t/'gate',igd='http://127.0.0.1:'+str(igd.server_port)) as a:
                assert a.rpc('get_router')['router']['wanIp']=='192.0.2.11'
                a.denied('remove_router_mapping')
                k=a.rpc('save_gateway',wanIp='192.0.2.10',name='测试')['id']
                assert a.rpc('list_gateways')['gateways'][0]['name']=='测试'
                a.denied('save_gateway',wanIp='192.0.2.10',name='重复')
                assert a.rpc('remove_gateway',gatewayId=k)['removed']
                assert not a.rpc('list_gateways')['gateways']
                print("PASS loopback IGD discovery data and saved gateway guards")
        finally:igd.shutdown()


def software(t):
    import shutil,zipfile
    app='TrialUpdateFixture'
    fixture=ROOT.parent/'dist/port'
    original=fixture/'trial1'
    latest=fixture/'trial2'/(app+'.exe')
    digest=hashlib.sha256(latest.read_bytes()).hexdigest().upper()
    for name in ['one','two']:
        shutil.copytree(original,t/name)
        (t/name/'trial-expected.sha256').write_text(digest)
    exe=t/'one'/(app+'.exe')
    other=t/'two'/(app+'.exe')
    with workspace(t) as (address,admin),Client(t/'runtime',offlineUpdates=True) as a:
        server=a.rpc("add_server",name="独立托管",address=address)
        package=t/'TrialUpdateFixture-0.6.2.0-win-x64.zip'
        with zipfile.ZipFile(package,'w') as z:z.write(latest,latest.name)
        rid=a.rpc('library_publish',path=str(package),name="测试客户端",category="软件",note="新版本",serverId=server['id'])['item']['id']
        def action(p,command,**kw):
            return dict(protocol=1,command=command,appId=app,exePath=str(p),**kw)
        def ask(p,cmd,ok=True):
            res=subprocess.run([p,"pipe",str(a.p.pid)],input=json.dumps(cmd).encode()+b'\n',capture_output=True,timeout=15,creationflags=subprocess.CREATE_NO_WINDOW)
            assert res.returncode==0,res.stderr
            result=json.loads(res.stdout)
            assert result['success']==ok,result
            return result.get('data',result)
        def registration(p,mode):
            return action(p,'register',displayName="测试客户端",resourceName="测试客户端",serverIdentity=server['serverIdentity'],itemId=rid,policy=mode)
        def row(p):
            return next(v for v in a.rpc("software_list")["applications"] if v['exePath']==str(p))
        def until(p,state):
            def f():
                r=row(p)
                assert r['state'] not in ('failed','offline'),r
                return r if r['state']==state else None
            return a.wait(f,30)
        assert ask(exe,registration(other,'automatic'),False)['error']=='caller_mismatch'
        x=ask(other,registration(other,'paused'))
        y=ask(exe,registration(exe,'automatic'))
        assert x['instanceId']!=y['instanceId']
        updated=until(exe,"installed")
        assert updated['installedVersion']=='0.6.2.0' and updated['releaseNotes']=='新版本'
        assert hashlib.sha256(exe.read_bytes()).hexdigest().upper()==digest
        assert (t/'one/runs.txt').read_text().splitlines()==["0.6.2.0"]
        assert row(other)['installedVersion']=='0.6.1.0'
        print('PASS verified registration PID, unattended upgrade, version and bytes, second directory unchanged')
        assert ask(other,registration(other,'automatic'))['policy']=='paused'
        ask(other,action(other,'prepare'))
        ready=until(other,'ready')
        assert ready['downloadedBytes']==package.stat().st_size
        (t/'sample').mkdir()
        (t/'sample/library.json').write_text('{"folders":[],"items":[],"references":[]}')
        (t/'runtime/ui-check.json').write_text(json.dumps(dict(device=a.device,server=server['id'],purpose='software',root=str(t))))
        result=subprocess.run([EXE,"--check-work",t/'sample'],env=dict(os.environ,RM_PREVIEW_DIR=str(fixture)),capture_output=True,timeout=40,creationflags=subprocess.CREATE_NO_WINDOW)
        print(result.stdout.decode(errors='ignore')[-800:])
        assert result.returncode==0,result.stderr.decode(errors='ignore')[-900:]
        assert row(other)['policy']=='paused' and row(other)['state']=='ready'
        assert row(exe)['policy']=='notify'
        with subprocess.Popen([other,'pipe-hold',str(a.p.pid)],stdin=subprocess.PIPE,stdout=subprocess.PIPE,creationflags=subprocess.CREATE_NO_WINDOW) as running:
            running.stdin.write(json.dumps(action(other,'install',restartAfterInstall=False)).encode()+b'\n')
            running.stdin.flush()
            assert json.loads(running.stdout.readline())['success']
            until(other,'waitingForExit')
            a.rpc('software_action',protocol=1,command='cancelInstall',instanceId=x['instanceId'])
            until(other,'ready')
            assert not (t/'two/runs.txt').exists()
            a.rpc('software_action',protocol=1,command='install',instanceId=x['instanceId'])
            until(other,'waitingForExit')
            running.stdin.write(b'quit\n');running.stdin.flush()
            running.wait(4)
        updated=until(other,'installed')
        assert updated['jobId']==ready['jobId']
        assert ask(other,action(other,'unregister'))['managed']==False
        assert ask(other,action(other,'status'),False)['error']=='not_registered'
        print('PASS prepare, byte progress, defer while running, cancel and reuse staged package, install after exit')


def upgrade(t):
    import shutil
    global EXE
    newer=EXE
    original=Path(os.environ.get('RM_TRIAL_PRIOR_EXE',ROOT.parent/'dist/port/trial-old.exe'))
    provider=t/'publisher'
    provider.mkdir()
    package=provider/'RM-Gallery.exe'
    shutil.copyfile(newer,package)
    with Client(t/'source',offlineUpdates=True) as a:
        rid=publish(a,package)
        for rollback in [False,True]:
            folder=t/('success' if not rollback else 'rollback')
            (folder/'sample').mkdir(parents=True)
            (folder/'sample/library.json').write_text('{"items":[],"folders":[],"references":[]}')
            target=folder/'RM-Gallery.exe'
            shutil.copyfile(original,target)
            root=folder/'runtime'
            EXE=target
            c=Client(root,offlineUpdates=True)
            EXE=newer
            device=c.device
            old=c.rpc("status")['version']
            try:
                c.rpc("connect_peer",address=a.addr)
                offered=next(r for r in c.rpc('check_updates')['sources'] if r['resourceId']==rid)
                version=offered['version']
                assert version!=old
                selection=dict(version=version,sha256=offered['sha256'],trustedDeviceId=a.device)
                c.denied("prepare_update",**{**selection,'sha256':'0'*64})
                c.denied("prepare_update",**{**selection,'trustedDeviceId':'wrong'})
                c.rpc("prepare_update",**selection)
                assert c.rpc("get_update_status")['staged']['version']==version
                if rollback:
                    # Use a dedicated test-only invalid bootstrap pointer once the old process is live.
                    (root/'profile.json').write_text(json.dumps(dict(directory=str(t/'unavailable'))))
                c.rpc('install_update',restart=True,**selection)
                c.p.wait(20)
                deadline=time.monotonic()+25
                if rollback:
                    while time.monotonic()<deadline:
                        if (root/'last-update.json').is_file() and json.loads((root/'last-update.json').read_bytes())['state']=='rolledBack':break
                        time.sleep(.25)
                    assert json.loads((root/'last-update.json').read_bytes())['state']=='rolledBack'
                    assert target.read_bytes()==original.read_bytes()
                    time.sleep(.4)
                    (root/'profile.json').unlink()
                    EXE=target
                    with Client(root,offlineUpdates=True) as old_app:
                        assert old_app.device==device and old_app.rpc("status")["version"]==old
                    EXE=newer
                    print('PASS failed restart restored exact old executable')
                else:
                    while time.monotonic()<deadline:
                        if (root/'control.json').exists() and not list(folder.glob('.previous-*.exe')):break
                        time.sleep(.25)
                    assert target.read_bytes()==package.read_bytes()
                    status=c.rpc('status')
                    assert status['deviceId']==device and status['version']==version
                    details=c.rpc('get_update_status')
                    assert Path(details['logPath'])==root/'client-update.log' and details['previousAttempt']['state']=='installed'
                    print('PASS trusted source, hash rejection, self-update, startup handshake and identity',old,version)
                log=(root/'client-update.log').read_text(encoding='utf8')
                record=json.loads((root/'last-update.json').read_bytes())
                assert all(f"[{n}/4]" in log for n in range(1,5)) and record['previousVersion']==old and record['version']==version
                assert record['state'] in log and record['stage']==3 and not list(folder.glob('.new-*.exe'))
                print('PASS four-stage log and result for',record['state'])
            finally:
                if (root/'control.json').exists():
                    try:c.ui('stop')
                    except Exception:pass
                    time.sleep(1)
                c.close()
        time.sleep(1)


def compatibility(t):
    import shutil
    global EXE
    old=EXE
    EXE=t/'RM-Gallery.exe'
    shutil.copyfile(old,EXE)
    try:
        with Client(t/'runtime',offlineUpdates=True) as c:
            v=c.rpc('status')
            subprocess.run(['python',ROOT.parent/'tools/mcp-smoke.py',EXE,v['version'],str(v['processId'])],timeout=18,check=True)
            assert c.rpc('check_updates')['sources']==[]
    finally: EXE=old

def desktop(t):
    """Exercise the same native window, editor, layout and action paths without showing it."""
    import shutil
    sample=ROOT.parent/'dist/rust-classic/sample'
    t=t.resolve()
    (t/'sample').mkdir()
    # Only demo content, never the original device identity or connected workspaces.
    (t/'sample/library.json').write_text('{"folders":[],"items":[],"references":[]}',encoding='utf8')
    (t/'sample/display.json').write_text('{"name":"只读演示"}',encoding='utf8')
    if sample.exists():
        if (sample/'artwork').exists():shutil.copytree(sample/'artwork',t/'sample/artwork')
    folder=t/'本地仓库'
    folder.mkdir()
    (folder/'装配说明.md').write_text('关联测试\n',encoding='utf8')
    src=t/'试验资源.txt';src.write_text('离线检查\n',encoding='utf8')
    with workspace(t) as (address,_),Client(t/'runtime','测试甲',offlineUpdates=True) as a,Client(t/'对照','测试乙',offlineUpdates=True) as b,Client(t/'对照丙','测试丙',offlineUpdates=True) as c:
        sid=a.rpc('add_server',name='隔离工作区',address=address)['id']
        bid=b.rpc('add_server',name='隔离工作区',address=address)['id']
        a.rpc('connect_server',serverId=sid)
        a.rpc('connect_peer',address=b.addr)
        a.rpc('library_create_folder',name='独立项目',serverId=sid)
        own=a.rpc('library_publish',name='私有资料',path=str(src),description='回归用资料',category='其他',tags=['试验'],coverStyle='auto',serverId=sid)
        b.rpc('library_propose_change',serverId=bid,itemId=own['item']['id'],requestEdit=False,message='修改说明')
        b.rpc('library_publish',name='对照资源',path=str(src),category='其他',serverId=bid)
        a.rpc('project_create',name='机械臂',teamAlias="装配",teamDirectory="实训/机械",serverId=sid)
        a.rpc('publish_website',serverId=sid,name='隔离站点',address='https://rm-test.invalid/preview')
        b.rpc('send_message',deviceId=a.device,text='收到工程了吗？')
        picture=ROOT.parent/'ResourceManager.App'/'Assets'/'ResourceManager.png'
        b.rpc('send_private_resource',path=str(picture),deviceId=a.device,mode='Copy')
        group=b.rpc('create_group',name="技术资料",parentId='default')['id']
        group=b.rpc('create_group',name="培训工程",parentId=group)['id']
        rid=publish(b,src,groupId=group)
        b.rpc('set_publication_note',resourceId=rid,note="设备资源备注")
        b.rpc('send_resource_reminder',resourceId=rid,deviceId=a.device)
        uploading=a.rpc('upload_to_server',serverId=sid,path=str(src),access='Public')
        done(a,uploading['id'],True)
        a.wait(lambda:len(a.rpc('list_messages',deviceId=b.device)['messages'])==2)
        a.rpc('select_feedback_target',target='LanServer')
        check=dict(device=a.device,server=sid,peer=b.device,resource=rid,root=str(t),other=c.addr,otherId=c.device)
        (t/'runtime/ui-check.json').write_text(json.dumps(check),encoding='utf8')
        env=dict(os.environ)
        env['RM_PREVIEW_DIR']=str(ROOT.parent/'dist/port')
        p=subprocess.run([EXE,'--check-work',t/'sample'],env=env,timeout=160,capture_output=True,creationflags=subprocess.CREATE_NO_WINDOW)
        for output in [p.stdout,p.stderr]:print(output.decode('utf8','replace')[-3000:])
        assert p.returncode==0,p.returncode
        assert a.rpc("get_settings")['nickname']=='测试甲已更名'
        def transferred():
            return [m for m in b.rpc('list_messages',deviceId=a.device)['messages'] if not m['outgoing'] and m['isImage']]
        b.wait(lambda:len(transferred())==2)
        remote=transferred()
        received=[Path(b.rpc('ui_chat_image',deviceId=a.device,messageId=row['messageId'],outgoing=False,pathOnly=True)['originalPath']) for row in remote]
        assert remote[0]['resourceName']=='副本传输.png' and received[0].read_bytes()==picture.read_bytes()
        assert received[1].read_bytes()[:8]==bytes.fromhex("89504e470d0a1a0a") and received[1].read_bytes()[16:24]==bytes.fromhex("0000000a00000008")
        assert (t/'副本传输.png').read_bytes()==picture.read_bytes()
        assert not c.rpc('list_messages',deviceId=a.device)['messages']
        assert sum(m["text"]=='已收到' for m in b.rpc('list_messages',deviceId=a.device)['messages'])==1
        print('PASS other peer read original PNG and 10x8 clipboard bitmap, no duplicate text after submit')
        assert (t/'runtime/downloads/试验资源.txt').read_bytes()==src.read_bytes()
        assert len(a.rpc("list_memos")['memos'])==1
        assert a.rpc("list_feedback")['feedback'][0]['title']=='隔离界面反馈'
        assert a.rpc("project_list",serverId=sid)['projects'][0]['displayName']=='本机装配'
        assert a.rpc('library_search',serverId=sid,query='新增资源')['total']==1
        ownid=own['item']['id']
        current=a.rpc('library_get',serverId=sid,itemId=ownid)
        assert current['item']['description']=='资料和文件同一次更新' and current['currentVersion']==2 and current['item']['tags']==['保存','二版'],current
        for version,expect in [(1,src),(2,t/'第二版.txt')]:
            result=b.rpc('library_fetch',serverId=bid,itemId=ownid,version=version,targetDirectory=str(t))
            assert Path(result['path']).read_bytes()==expect.read_bytes()
        assert a.rpc('library_list_requests',serverId=sid,filter='handled')['total']==1
        print('PASS hidden window writes verified via separate API reader',a.p.pid)

def queue(t):
    """Delay only our temporary workspace's test chunks so queue order is deterministic."""
    import urllib.parse
    with workspace(t) as (address,_):
        peer=urllib.parse.urlsplit(address)
        release=threading.Event()
        waiting=threading.Barrier(3,timeout=20)
        class HoldChunks(http.server.BaseHTTPRequestHandler):
            def relay(self):
                raw=self.rfile.read(int(self.headers.get('Content-Length',0)))
                if self.path.endswith('/storage/read') and raw:
                    v=json.loads(raw)
                    if v.get('operation')=='chunk' and not release.is_set():
                        if not v.get('offset'):time.sleep(.29)
                        else:
                            waiting.wait()
                            release.wait(20)
                target=http.client.HTTPConnection('127.0.0.1',peer.port,timeout=10)
                try:
                    keep={k:v for k,v in self.headers.items() if k.lower() not in {'host','connection','content-length','accept-encoding'}}
                    target.request(self.command,self.path,raw or None,keep)
                    res=target.getresponse();body=res.read()
                    self.send_response(res.status)
                    for k,v in res.getheaders():
                        if k.lower() not in {'connection','content-length','transfer-encoding','date','server'}:self.send_header(k,v)
                    self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body)
                finally:target.close()
            do_GET=do_POST=do_PUT=do_DELETE=do_PATCH=relay
            def log_message(self,*args):pass
        slow=http.server.ThreadingHTTPServer(('127.0.0.1',0),HoldChunks)
        threading.Thread(target=slow.serve_forever,daemon=True).start()
        try:
            with Client(t/'runtime',offlineUpdates=True) as a:
                server=a.rpc("add_server",name="本地验证",address="http://127.0.0.1:"+str(slow.server_port))["id"]
                src=t/'装配工程.bin';src.write_bytes(os.urandom(2*1024*1024))
                item=a.rpc("library_publish",serverId=server,path=str(src),name="工程资料",category="其他")["item"]
                into=t/'dest';into.mkdir()
                request=dict(serverId=server,itemId=item['id'],targetDirectory=str(into),version=1)
                def jobs():return a.rpc('list_downloads')['downloads']
                try:
                    tasks=[a.rpc("ui_download_item",**request) for _ in range(3)]
                    waiting.wait()
                    assert len(set(r['targetPath'] for r in tasks))==3
                    snapshot=jobs()
                    assert sum(1 for r in snapshot if r['status']=='下载中')==2,snapshot
                    assert sum(1 for r in snapshot if r['status']=='排队中')==1,snapshot
                    (t/'sample').mkdir();(t/'sample/library.json').write_text('{"folders":[],"items":[],"references":[]}')
                    (t/'runtime/ui-check.json').write_text(json.dumps(dict(device=a.device,server=server,purpose='queue',root=str(t))))
                    result=subprocess.run([EXE,'--check-work',t/'sample'],env=dict(os.environ,RM_PREVIEW_DIR=str(ROOT.parent/'dist/port')),capture_output=True,timeout=10,creationflags=subprocess.CREATE_NO_WINDOW)
                    print(result.stdout.decode(errors='ignore')[-800:])
                    assert result.returncode==0,result.stderr.decode(errors='ignore')[-900:]
                    waiter=t/'waiter';waiter.mkdir()
                    with subprocess.Popen([EXE,'--mcp',a.folder],stdin=subprocess.PIPE,stdout=subprocess.PIPE,creationflags=subprocess.CREATE_NO_WINDOW) as mcp:
                        mcp.stdin.write(json.dumps(dict(jsonrpc='2.0',id=1,method='tools/call',params=dict(name='resource_manager_library_fetch',arguments={**request,'targetDirectory':str(waiter)}))).encode()+b'\n')
                        mcp.stdin.flush()
                        a.wait(lambda:len(jobs())==4,4)
                        assert any(r['status']=='排队中' and r.get('targetDirectory')==str(waiter) for r in jobs())
                        mcp.terminate();mcp.wait(4)
                    a.wait(lambda:len(jobs())==3,4)
                    assert not list(waiter.iterdir())
                    assert a.rpc('pause_download',jobId=tasks[2]['id'])['status']=='已暂停'
                    assert a.rpc('resume_download',jobId=tasks[2]['id'])['status']=='排队中'
                finally:release.set()
                for r in tasks:
                    assert Path(done(a,r['id'])['targetPath']).read_bytes()==src.read_bytes()
                assert len(jobs())==3
                print('PASS two slots, queued pause/resume, disconnected MCP waiter cleanup, no lost desktop jobs, three unique intact outputs')
        finally:
            release.set();slow.shutdown();slow.server_close()

def batches(t):
    with workspace(t) as (address,_),Client(t/'send') as a,Client(t/'recv') as b,Client(t/'second') as c:
        sid=a.rpc('add_server',name='本机暂存',address=address)['id']
        a.rpc('connect_peer',address=b.addr)
        paths=[t/'engine.txt',t/'维护',t/'缺失文件',t/'engine.txt']
        paths[0].write_bytes(b'original')
        paths[1].mkdir()
        (paths[1]/'装配.md').write_text('Test')
        def batch(kind,paths,**args):
            return a.rpc('ui_start_files',kind=kind,paths=[str(p) for p in paths],**args)['operationId']
        def finish(key):
            def poll():
                v=a.rpc("ui_files",operationId=key)
                return v if v["state"]!='Running' else None
            return a.wait(poll)
        msg=finish(batch('publish',paths,mode="Copy",groupId='default'))
        assert msg['sent']==2 and msg['count']==3 and '缺失文件' in msg['error'],msg
        pubs=a.rpc("list_publications")["publications"]
        assert len(pubs)==2,pubs
        file=next(v for v in pubs if v['kind']=='File')
        directory=next(v for v in pubs if v['kind']=='Folder')
        copy=Path(file['sourcePath'])
        assert copy.read_bytes()==b'original'
        link=t/'engine-new.txt';link.write_bytes(b'new')
        a.rpc("replace_publication_reference",resourceId=file['id'],sourcePath=str(link))
        assert link.is_file() and not copy.exists() and paths[0].read_bytes()==b'original'
        a.rpc("revoke_publication",resourceId=directory['id'])
        assert not Path(directory['sourcePath']).exists() and (paths[1]/'装配.md').read_text()=='Test'
        a.rpc('connect_peer',address=c.addr)
        status=a.rpc("ui_send_cards",resourceId=file['id'],deviceIds=[b.device,c.device])
        assert status["count"]==2 and not status['failures'],status
        c.wait(lambda:c.rpc('list_messages',deviceId=a.device)['messages'])
        b.wait(lambda:b.rpc('list_messages',deviceId=a.device)['messages'])
        a.rpc('revoke_publication',resourceId=file['id'])
        assert link.read_bytes()==b'new'
        print('PASS duplicate removal, partial failures, multi-selection, reference, copied file/folder cleanup and message cards')
        start=finish(batch('upload',paths[:2],access='Private',serverId=sid))
        assert start['sent']==2,start
        uploads=a.rpc('list_uploads')['uploads']
        assert len(uploads)==2
        for row in uploads:done(a,row['id'],True)
        private=finish(batch('private',paths[:2],mode="Reference",deviceId=b.device))
        assert private["sent"]==2,private
        b.wait(lambda:len(b.rpc('list_messages',deviceId=a.device)['messages'])>=3)
        tree=t/'大目录';tree.mkdir()
        for i in range(150):(tree/(str(i)+'.dat')).write_bytes(b'x'*100)
        key=batch('private',[tree],mode="Copy",deviceId=b.device)
        a.rpc('ui_cancel_files',operationId=key)
        status=finish(key)
        assert status['state']=='Canceled' and (tree/'149.dat').exists(),status
        assert not list((a.folder/'private').iterdir())
        print('PASS multi upload, multi private messages, cancelled preparation and original files unchanged')

def project_modes(t):
    with workspace(t) as (address,_), Client(t/'a') as a,Client(t/'b') as b:
        sid=a.rpc("add_server",name="本地",address=address)['id']
        sid2=b.rpc("add_server",name="对照",address=address)['id']
        args=dict(serverId=sid,defaultBranch="trunk",teamDirectory="项目/设备",teamAlias="机械臂",personalAlias="我的机械臂",personalDirectory="个人/近期",inheritDirectory=False)
        project=a.rpc("ui_create_project",name="已有仓库",localMode='remote',**args)['project']
        assert not project['checkouts']
        root=t/'设备'
        root.mkdir();(root/'示范.txt').write_bytes(b"trial")
        made=a.rpc('ui_create_project',name='初始化',localMode='init',path=str(root),**args)
        assert made['checkout']['branch']=='trunk' and made['checkout']['path']==str(root),made
        a.denied('ui_create_project',name='重复初始化',localMode='init',path=str(root),**args)
        a.denied('ui_create_project',name='上级已是工程',localMode='init',path=str(root/'子项目'),**args)
        a.denied('ui_create_project',name='错误目录',localMode='existing',path=str(t/'不存在'),**args)
        a.denied('ui_create_project',name='重复绑定',localMode='existing',path=str(root),**args)
        a.rpc("project_unlink",projectId=made["project"]["id"],serverId=sid,path=str(root))
        known=a.rpc('ui_create_project',name='使用已有工程',localMode='existing',path=str(root),**{**args,'defaultBranch':'main'})
        assert known['project']['defaultBranch']=='trunk',known
        assert known['checkout']['path']==str(root)
        listing=a.rpc("project_list",serverId=sid)
        assert listing['total']==3
        assert all(p['displayName']=='我的机械臂' and p['directory']=='个人/近期' for p in listing['projects'])
        a.rpc('project_set_member',serverId=sid,projectId=project['id'],role='read',revision=project['revision'],deviceId=b.device)
        other=b.rpc('project_list',serverId=sid2)['projects'][0]
        assert other['displayName']=='机械臂' and other['directory']=='项目/设备'
        print("PASS remote-only, init, existing Git, invalid targets rejected before create, detected branch, separate aliases and folders")

def git_cancel(t):
    """Own loopback server. Hold upload-pack advertisement until our native process is cancelled."""
    import urllib.parse, concurrent.futures
    with workspace(t) as (address,_):
        peer=urllib.parse.urlsplit(address)
        waiting=threading.Event();release=threading.Event()
        class HoldGit(http.server.BaseHTTPRequestHandler):
            def relay(self):
                if '.git/info/refs' in self.path:
                    waiting.set();release.wait(15);self.close_connection=True;return
                body=self.rfile.read(int(self.headers.get('Content-Length',0)))
                target=http.client.HTTPConnection('127.0.0.1',peer.port,timeout=10)
                try:
                    hdr={k:v for k,v in self.headers.items() if k.lower() not in {'host','connection','content-length','accept-encoding'}}
                    target.request(self.command,self.path,body or None,hdr)
                    res=target.getresponse();body=res.read()
                    self.send_response(res.status)
                    for k,v in res.getheaders():
                        if k.lower() not in {'connection','content-length','transfer-encoding','date','server'}:self.send_header(k,v)
                    self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body)
                finally:target.close()
            do_GET=do_POST=do_PUT=do_DELETE=do_PATCH=relay
            def log_message(self,*args):pass
        slow=http.server.ThreadingHTTPServer(('127.0.0.1',0),HoldGit)
        threading.Thread(target=slow.serve_forever,daemon=True).start()
        try:
            with Client(t/'runtime',offlineUpdates=True) as a,concurrent.futures.ThreadPoolExecutor() as pool:
                server=a.rpc('add_server',name="取消实验",address="http://127.0.0.1:"+str(slow.server_port))['id']
                project=a.rpc('project_create',serverId=server,name='取消实验')['project']['id']
                dest=t/'克隆目标'
                key=os.urandom(16).hex()
                clone=pool.submit(a.rpc,'project_clone',serverId=server,projectId=project,path=str(dest),_gitTask=key)
                try:
                    if not waiting.wait(12):raise AssertionError(clone.result(1) if clone.done() else 'no git traffic')
                    a.rpc('ui_cancel_git',taskId=key)
                    try:clone.result(5)
                    except ValueError as err:assert '已取消' in str(err),err
                    else:raise AssertionError("cancel did not prevent clone")
                    assert not dest.exists() and not list(t.glob(".rm-clone-*"))
                    assert a.rpc('project_list',serverId=server)['projects'][0]['id']==project
                finally:release.set()
        finally:release.set();slow.shutdown();slow.server_close()
    print('PASS cancel only the trial Git clone, no temporary checkout or damage to server project')

def removal(t):
    with Client(t/'a') as a,Client(t/'b') as b,Client(t/'c') as c:
        for peer in [b,c]:a.rpc('connect_peer',address=peer.addr)
        group=a.rpc("create_group",name="机床")["id"]
        a.rpc("set_group_permission",groupId=group,access="AllowList",allowedDeviceIds=[b.device,c.device])
        src=t/'试验.txt';src.write_bytes(b'removal')
        scope=t/'授权目录';scope.mkdir()
        a.rpc("save_ai_scope",deviceId=b.device,directory=str(scope),autoApprove=False)
        a.rpc('set_device_note',deviceId=b.device,note='即将移除')
        pub=publish(b,src)
        a.rpc("add_favorite",deviceId=b.device,resourceId=pub,source='device')
        a.rpc("send_private_resource",deviceId=b.device,path=str(src),mode='Copy')
        a.wait(lambda:len(b.rpc("list_messages",deviceId=a.device)["messages"])>0)
        b.rpc("send_resource_reminder",deviceId=a.device,resourceId=pub)
        a.rpc("remove_device",deviceId=b.device,deleteChatHistory=False)
        assert not a.rpc('get_ai_settings')['scopes']
        assert not a.rpc("list_favorites")["favorites"]
        assert not a.rpc("list_resource_reminders")["reminders"]
        assert a.rpc("get_publication_permissions",kind="group",id=group)["allowedDeviceIds"]==[c.device]
        assert a.rpc('list_conversations')['conversations'][0]['removed']
        assert len(a.rpc('list_messages',deviceId=b.device)['messages'])>0
        assert list((a.folder/'private').iterdir()) and src.is_file()
        a.rpc('connect_peer',address=b.addr)
        assert not next(row for row in a.rpc('list_devices')['devices'] if row['deviceId']==b.device).get('note')
        a.rpc("remove_device",deviceId=b.device,deleteChatHistory=True)
        assert not a.rpc("list_conversations")['conversations']
        assert not a.rpc('list_messages',deviceId=b.device)['messages']
        assert not list((a.folder/'private').iterdir()) and src.read_bytes()==b'removal'
        assert a.rpc("list_devices")["devices"][0]['deviceId']==c.device
        print("PASS removal resets scope, favorites, allow-list and reminders, retains or removes private history on request, unrelated peer unchanged")

def lab(t):
    import ctypes,trial_package
    packaged=EXE.parent
    if not (packaged/'lab/host/ResourceManager.Server.exe').exists():
        packaged=ROOT.parent/'dist'
        host=packaged/'port/host'
        sample=packaged/'rust-classic/sample'
    else:host,sample=packaged/'lab/host',packaged/'sample'
    target=trial_package.assemble(EXE,host,sample,t/'private')
    api=Client.__new__(Client)
    api.folder=t/'private/lab/runtime'
    api.profile=api.folder/'control.json'
    run=dict(creationflags=subprocess.CREATE_NO_WINDOW,cwd=target.parent)
    reports=[]
    k=ctypes.windll.kernel32
    k.OpenProcess.restype=ctypes.c_void_p
    k.CloseHandle.argtypes=[ctypes.c_void_p]
    k.WaitForSingleObject.argtypes=[ctypes.c_void_p,ctypes.c_ulong]
    def stopped(pid):
        h=k.OpenProcess(0x100000,False,pid)
        if not h:return True
        try:return k.WaitForSingleObject(h,3000)==0
        finally:k.CloseHandle(h)
    for trial in range(2):
        start=time.monotonic()
        api.p=subprocess.Popen([target,'--lab-core'],stderr=subprocess.PIPE,**run)
        try:
            def startup():
                if api.p.poll() is not None:raise AssertionError(api.p.stderr.read().decode(errors="replace")[-1400:])
                if not api.profile.is_file():return None
                value=api.rpc("ui_lab_status")
                if not value:return None
                if value['state']=='failed':
                    log=t/'private/lab/server/host.log'
                    raise RuntimeError(value, log.read_text(encoding='utf8',errors='ignore')[-800:] if log.is_file() else '')
                return value if value['state']=='ready' else None
            state=api.wait(startup,70)
            print("Lab ready",trial,round(time.monotonic()-start,2),"s")
            assert state["ownerPid"]==api.p.pid and state['address'].startswith("http://127.0.0.1:")
            s=state['serverId']
            visible=api.rpc('ui_state',tab=0)
            assert visible.get("tray") is None and not visible["settings"].get("lanSharing")
            assert visible['settings']['autoStart']==False
            assert len(visible['servers'])==1
            assert len(visible['devices'])==1 and visible['devices'][0]['deviceId']==state['device']
            p=api.rpc("project_list",serverId=s)
            assert p["hasGit"] and p["hasLfs"]
            lib=api.rpc("library_search",serverId=s)
            assert lib["total"]==6 and len(p["projects"])==1
            demo=p["projects"][0]
            assert len(demo["checkouts"])==1,demo
            checkout=demo['checkouts'][0]['path']
            changes=api.rpc("project_status",serverId=s,projectId=demo['id'],path=checkout)
            assert changes["total"]==1 and changes["files"][0]["path"]=="待提交示例.csv",changes
            assert len(api.rpc("project_history",serverId=s,projectId=demo["id"])["commits"])==1
            assert "lab" in api.rpc("ui_ai_config")["prompt"]
            assert len(api.rpc("list_servers")["servers"])==1
            urls=api.rpc("list_websites",serverId=s)["websites"]
            assert len(urls)==1 and urls[0]['hosted']
            website=http.client.HTTPConnection('127.0.0.1',urls[0]['port'],timeout=3)
            website.request("GET","/")
            assert '工位点检表' in website.getresponse().read().decode()
            website.close()
            reports.append((state['identity'],s,state['device'],p['projects'][0]['id'],sorted(r['id'] for r in lib['items']),urls[0]['id']))
            if trial==0:
                testdir=t/'试用数据';testdir.mkdir()
                task=api.rpc("library_fetch",serverId=s,itemId=lib["items"][0]["id"],targetDirectory=str(testdir))
                assert Path(task['path']).exists()
                check=subprocess.run([target,"--check-lab"],env=dict(os.environ,RM_PREVIEW_DIR=str(ROOT.parent/'dist/port')),timeout=65,capture_output=True,**run)
                print(check.stdout.decode(errors='replace')[-650:])
                assert check.returncode==0,check.stderr.decode(errors='replace')[-900:]
            else:assert reports[0]==reports[1]
            api.ui("stop");api.p.wait(18)
            assert api.p.returncode==0 and not api.profile.exists()
            assert stopped(state['peerPid']) and stopped(state['serverPid'])
        finally:
            api.close()
    print("PASS two cold starts, one workspace, six resources, same IDs, real file and site, owned processes exited")

def preferences(t):
    with workspace(t) as (address,_):
        with Client(t/'profile',offlineUpdates=True) as a:
            original=a.rpc("diagnose_server",address=address)
            assert not original["failed"] and original["checks"][-1]["result"]=='Skipped',original
            assert not a.rpc("list_servers")["servers"]
            unreachable=a.rpc('diagnose_server',address='http://127.0.0.1:'+str(port()))
            assert unreachable['failed'] and unreachable['checks'][2]['result']=='Failed'
            sid=a.rpc("add_server",name="本机试验",address=address)['id']
            active=a.rpc("diagnose_server",address=address)
            assert not active["failed"] and active['checks'][4]['result']=='Passed' and active['checks'][5]['result']=='Passed'
            assert 'Bearer' not in active['copyText'] and len(active['checks'])==6
            print('PASS single endpoint diagnosis, offline check does not join, closed port, verified server identity and existing session')
            a.rpc("update_settings",autoConnectServer=False,closeToTray=False,nickname="测试连接")
        with Client(t/'profile',offlineUpdates=True) as a:
            assert a.rpc("status")["connectedServers"]==0
            assert a.rpc("list_servers")['servers'][0]['status']=='未连接'
            assert a.rpc("ui_state",tab=0)["servers"][0]["saved"] and a.rpc("status")["connectedServers"]==0
            assert a.rpc("get_settings")["closeToTray"]==False
            a.rpc("update_settings",autoConnectServer=True)
            a.wait(lambda:a.rpc("list_servers")['servers'][0]['status']=='在线')
        with Client(t/'profile',offlineUpdates=True) as a:
            a.wait(lambda:a.rpc("list_servers")['servers'][0]['status']=='在线')
            assert a.rpc("status")["connectedServers"]==1
            assert a.rpc("list_servers")["servers"][0]["id"]==sid
            assert a.rpc('get_settings')['nickname']=='测试连接'
        print("PASS retained binding, offline restart, switch on and automatic reconnect with same ID")

def channel(t):
    import shutil
    fake=t/'ResourceManager.exe'
    shutil.copyfile(SERVER,fake)
    with Client(t/'provider',offlineUpdates=True) as a,Client(t/'reader',offlineUpdates=True) as b:
        b.rpc('connect_peer',address=a.addr)
        publish(a,fake)
        assert not b.rpc('check_updates')['sources']
        wrong=t/'RM-Gallery.exe'
        shutil.copyfile(SERVER,wrong)
        publish(a,wrong)
        assert not b.rpc('check_updates')['sources']
        same=t/'current';same.mkdir()
        shutil.copyfile(EXE,same/'RM-Gallery.exe')
        publish(a,same/'RM-Gallery.exe')
        assert not b.rpc('check_updates')['sources']
        state=b.rpc('get_update_status')
        assert not state['checkingUpdate'] and state['status']=='未发现试用版更新'
        print("PASS unrelated Windows PE and same version excluded from trial update list")

if __name__=='__main__':
    for check in sys.argv[1:] or ['base']:
        with tempfile.TemporaryDirectory(prefix='rm-trial-',dir=(ROOT.parent.parent if check in ('projects','desktop','project_modes') else ROOT.parent/'dist')) as d:
            globals()[check](Path(d))
