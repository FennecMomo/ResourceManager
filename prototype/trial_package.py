"""Make a portable, explicitly private trial in a fresh folder. No user profile copy."""
import argparse
import shutil
import subprocess
from pathlib import Path
ROOT=Path(__file__).resolve().parent.parent

def assemble(exe:Path,host:Path,sample:Path,out:Path):
    if not all(p.is_file() for p in (exe,host/'ResourceManager.Server.exe',sample/'library.json',sample/'display.json')):
        raise ValueError('Build the executable, the loopback server and an offline sample first')
    out.mkdir(parents=True,exist_ok=True)
    if any(out.iterdir()):raise ValueError('Select an empty trial directory')
    target=out/'RM-Gallery.exe'
    shutil.copyfile(exe,target)
    local=out/'lab/host'
    local.mkdir(parents=True)
    for src in host.iterdir():
        if src.is_file() and src.suffix in ('.dll','.exe','.json') and not src.name.startswith(('server-settings','config')):
            shutil.copyfile(src,local/src.name)
    for relative in ['wwwroot','runtimes/win','runtimes/win-x64']:
        if (host/relative).is_dir():shutil.copytree(host/relative,local/relative)
    # No private signing material, tokens, preferences, running caches, chat history or databases.
    offline=out/'sample';offline.mkdir()
    for src in [sample/'library.json',sample/'display.json',*sample.glob('*.img')]:
        if src.suffix=='.img' and (len(src.stem)!=32 or not all(x in '0123456789abcdefABCDEF' for x in src.stem)):continue
        shutil.copyfile(src,offline/src.name)
    if (sample/'artwork').is_dir():shutil.copytree(sample/'artwork',offline/'artwork')
    licenses=out/'licenses';licenses.mkdir()
    for name in ['GitLfs.LICENSE.md','NOTICE.md']:
        path=ROOT/'tools/embedded-git'/name
        if path.exists():shutil.copyfile(path,licenses/name)
    shutil.copyfile(ROOT/'tools/delta/LICENSE',licenses/'xdelta3.LICENSE')
    doc=ROOT/'prototype/TRIAL.md'
    if doc.is_file():shutil.copyfile(doc,out/'试用说明.md')
    record=ROOT/'prototype/VALIDATION.md'
    if record.is_file():shutil.copyfile(record,out/'VALIDATION.md')
    return target

def launcher(target:Path):
    """Create only a local launcher in the fresh package, never a desktop or auto-start item."""
    script=r"""
$ErrorActionPreference='Stop'
$folder=(Get-Location).Path
$exe=(Resolve-Path -LiteralPath (Join-Path $folder 'RM-Gallery.exe')).Path
$path=Join-Path $folder '本机联调.lnk'
if(Test-Path -LiteralPath $path){throw 'Launcher already exists'}
$shell=New-Object -ComObject WScript.Shell
$link=$shell.CreateShortcut($path)
$link.TargetPath=$exe
$link.WorkingDirectory=$folder
$link.Arguments='--lab'
$link.IconLocation=$exe+',0'
$link.Description='资源管理器 Rust 本机联调'
$link.Save()
$verify=$shell.CreateShortcut($path)
if($verify.TargetPath -ne $exe -or $verify.WorkingDirectory -ne $folder -or $verify.Arguments -ne '--lab'){throw 'Invalid trial launcher'}
"""
    subprocess.run(['powershell.exe','-NoProfile','-NonInteractive','-Command',script],
                   cwd=target.resolve().parent,creationflags=subprocess.CREATE_NO_WINDOW,check=True)

if __name__=='__main__':
    p=argparse.ArgumentParser(description=__doc__)
    for key in ('exe','host','sample','out'):p.add_argument(key,type=Path)
    p.add_argument('--launcher',action='store_true',help='add a local --lab shortcut inside the package')
    args=p.parse_args()
    program=assemble(args.exe,args.host,args.sample,args.out)
    if args.launcher:launcher(program)
    print(program)
