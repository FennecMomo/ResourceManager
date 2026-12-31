"""Export a private read-only library fixture from the running ResourceManager MCP."""
import argparse
import base64
import json
import os
from pathlib import Path
import re
import subprocess

parser = argparse.ArgumentParser()
parser.add_argument('server', help='exact server binding ID')
parser.add_argument('out', type=Path, help='new private directory outside source control')
parser.add_argument('--covers', type=int, default=32)
args = parser.parse_args()
args.out.mkdir(parents=True, exist_ok=False)
exe = Path(os.environ['LOCALAPPDATA'])/'Programs/ResourceManager/ResourceManager.exe'
with subprocess.Popen([exe, '--mcp'], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                      text=True, encoding='utf8', creationflags=subprocess.CREATE_NO_WINDOW) as client:
    def rpc(method, params, notify=False):
        msg = dict(jsonrpc='2.0', method=method, params=params)
        if not notify:
            msg['id'] = 1
        print(json.dumps(msg), file=client.stdin, flush=True)
        if not notify:
            for line in client.stdout:
                r = json.loads(line)
                if r.get('id') == 1:
                    return r['result']
            raise RuntimeError('MCP closed')

    def call(tool, **args):
        result = rpc('tools/call', dict(name='resource_manager_'+tool, arguments=args))
        if result.get('isError'):
            raise RuntimeError(result['content'][0]['text'][:180])
        return result['content']

    def read(tool, **opts):
        return json.loads(call(tool, **opts)[0]['text'])

    rpc('initialize', dict(protocolVersion='2025-03-26', capabilities={}, clientInfo=dict(name='catalog-bench', version='1')))
    rpc('notifications/initialized', {}, True)
    print(read('status')['version'])
    read('get_skill', name='resource-library')
    read('get_capabilities', query='library_')
    server = next(x for x in read('list_servers')['servers'] if x['id']==args.server and x['status']=='在线')
    folders = read('library_list_folders', serverId=args.server)['folders']
    items, refs, seen = [], [], set()
    while True:
        result = read('library_search', serverId=args.server, offset=len(items))
        for i in result['items']:
            if not re.fullmatch('[0-9a-f]{32}', i['id']) or i['id'] in seen:
                raise ValueError('Invalid or changing catalog')
            seen.add(i['id'])
            i.pop('contacts', None)
            items.append(i)
        for loc in result['locations']:
            for ref in loc['references']:
                refs.append(dict(itemId=loc['itemId'], folderId=ref['folderId'], creator=''))
        if len(items)==result['total']:
            break
        if not result['items']:
            raise ValueError('Incomplete snapshot')
    print('items/folders/refs:', len(items),len(folders),len(refs),flush=True)
    covers = 0
    for item in items:
        if covers >= args.covers:
            break
        if item['hasCover']:
            parts = call('library_get_cover',serverId=args.server,itemId=item['id'])
            image = next(p for p in parts if p['type']=='image')
            (args.out/(item['id']+'.img')).write_bytes(base64.b64decode(image['data'],validate=True))
            covers += 1
    mine = read('get_settings')['deviceId']
    visible = {mine} | {i['owner'] for i in items} | {v['author'] for i in items for v in i['versions']}
    names = {member['deviceId']:member['nickname'] for member in server['members'] if member['deviceId'] in visible}
    (args.out/'display.json').write_text(json.dumps(dict(mine=mine,names=names,name=server['name']),ensure_ascii=False),encoding='utf8')
    fixture = dict(items=items, folders=folders, references=refs, collaboration=True)
    (args.out/'library.json').write_text(json.dumps(fixture,ensure_ascii=False),encoding='utf8')
    print('covers:', covers)
    client.stdin.close()
