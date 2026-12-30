"""Checks the signed Windows installer in isolated roots. No startup registration or desktop interaction."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import threading
import time
import urllib.request
import zipfile

parser = argparse.ArgumentParser()
parser.add_argument("package", type=Path)
parser.add_argument("--portable", type=Path, help="optional trusted previous Windows ZIP")
args = parser.parse_args()
if os.name != "nt":
    parser.error("Windows only")

hidden = subprocess.CREATE_NO_WINDOW
powershell = ["powershell.exe", "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass"]
exe = "ResourceManager.Server.exe"
http = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def read(url):
    with http.open(url, timeout=2) as result:
        return json.load(result)


def output(data):
    try:
        return data.decode()
    except UnicodeDecodeError:
        return data.decode("gbk", "replace")


def run(command, location, expected=0):
    result = subprocess.run(command, creationflags=hidden, cwd=location, env=env, input=b"\r\n\r\n",
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=80)
    text = output(result.stdout)
    assert result.returncode == expected, (result.returncode, text)
    return text


def while_locked(command, location, install, old=False):
    """Holding a child directory open reproduces Access Denied on Directory.Move of its parent."""
    process = subprocess.Popen(command, cwd=location, creationflags=hidden, env=env, stdin=subprocess.DEVNULL,
                               stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    original = Path.cwd()
    locked = False
    deadline = time.monotonic() + 25
    try:
        while time.monotonic() < deadline and process.poll() is None:
            candidates = install.glob("install-*/wwwroot/admin") if old else [install / "current/wwwroot/admin"]
            for folder in candidates:
                try:
                    os.chdir(folder)
                    locked = True
                    break
                except FileNotFoundError:
                    pass
            if locked:
                break
            time.sleep(.002)
        data, _ = process.communicate(timeout=65)
        log = output(data)
        assert locked, log
        if old:
            assert process.returncode != 0 and "Move" in log, log
        else:
            assert process.returncode == 0, log
    finally:
        os.chdir(original)
        if process.poll() is None:
            process.terminate()
            process.wait(timeout=10)


with tempfile.TemporaryDirectory(prefix="rm-install-") as temp:
    root = Path(temp).resolve()
    package = root / "完整解压 (x64) [新] & test"
    local = root / "临时用户"
    data = local / "ResourceManager.Server"
    install = local / "Programs/ResourceManager.Server"
    startup = data / "startup"
    startup.mkdir(parents=True)
    env = {k: v for k, v in os.environ.items() if not k.startswith("RM_")}
    env["LOCALAPPDATA"] = str(local)
    env["RM_WATCHDOG_ENABLED"] = "false"  # This installer check terminates its own child, unlike the recovery fixture.
    with zipfile.ZipFile(args.package) as archive:
        archive.extractall(package)
    version = json.loads((package / "update.json").read_bytes())["version"]
    assert "-NoStartup" in (package / "Install.cmd").read_text(), "batch file must support isolation"
    with socket.socket() as first, socket.socket() as second:
        first.bind(("127.0.0.1", 0))
        second.bind(("127.0.0.1", 0))
        api, admin = first.getsockname()[1], second.getsockname()[1]
    settings = {"data-dir": str(data), "api-port": api, "admin-port": admin, "api-address": "127.0.0.1",
                "discovery-enabled": False, "server-name": "测试办公室"}
    config = startup / "server.json"
    config.write_text(json.dumps(settings), encoding="utf-8")
    base = f"http://127.0.0.1:{admin}/admin/api/"
    initial = root / "portable"
    if args.portable:
        with zipfile.ZipFile(args.portable) as archive:
            archive.extractall(initial)
        while_locked(powershell + ["-File", str(initial / "Install-Server.ps1"), "-NoStartup", "-NoStart"],
                     initial, install, old=True)
        print("PASS reproduced old Move failure with an open child directory")
    else:
        initial = package
    run([str(initial / exe), "migrate", "--config", str(config)], initial)
    identity = json.loads(run([str(package / exe), "install-info", str(data)], package))
    assert identity["serverId"] and identity["serverName"] == "测试办公室"
    # A previous installation attempt generated the Windows computer name, not the existing server name.
    config.write_text(json.dumps({**settings, "server-name": os.environ["COMPUTERNAME"]}), encoding="utf-8")
    old_db = (data / "server.db").read_bytes()
    while_locked(powershell + ["-File", str(package / "Install-Server.ps1"), "-NoStartup", "-NoStart"],
                 package, install)
    assert (install / "current" / exe).exists() and not (install / "installing-v1").exists()
    assert (data / "server.db").read_bytes() == old_db
    backup = next((data / "backups").glob("before-install-*/server.db"))
    assert backup.read_bytes() == old_db and (backup.parent / "workspace.db").exists()
    assert json.loads(config.read_bytes())["server-name"] == identity["serverName"]
    run([str(package / exe), "verify-payload", str(install / "current")], package)
    print("PASS installation under identical lock, original ID, name, configuration and database backup")
    original = (install / "current/update.sig").read_bytes()
    run(powershell + ["-File", str(package / "Install-Server.ps1"), "-NoStartup", "-NoStart"], package, expected=1)
    assert (install / "current/update.sig").read_bytes() == original
    print("PASS existing managed installation protected")

    # Simulate a power interruption after the signed manifest was claimed and a partial file written.
    retry = root / "中断的安装"
    interrupted = retry / "current" / exe
    interrupted.parent.mkdir(parents=True)
    interrupted.write_bytes(b"incomplete")
    retry_config = root / "retry-data/startup/server.json"
    retry_config.parent.mkdir(parents=True)
    retry_config.write_text(json.dumps({**settings, "data-dir": str(retry_config.parent.parent)}), encoding="utf-8")
    ticket = retry / "installing-v1"
    digest = hashlib.sha256((package / "update.json").read_bytes()).digest().hex("-").upper()
    resume = powershell + ["-File", str(package / "Install-Server.ps1"), "-InstallRoot", str(retry),
                           "-DataDirectory", str(retry_config.parent.parent), "-NoStartup", "-NoStart"]
    ticket.write_text("different-package", encoding="utf-8")
    run(resume, package, expected=1)
    assert interrupted.read_bytes() == b"incomplete"
    ticket.write_text(digest + "|" + str(retry_config), encoding="utf-8")
    run(resume, package)
    run([str(package / exe), "verify-payload", str(retry / "current")], package)
    assert not ticket.exists() and next(retry.glob("partial-*")).read_bytes() == b"incomplete"
    print("PASS unfinished installation only resumes for identical package and config")

    # Exercise the actual double-click entry point without registering anything on the user's desktop.
    local = root / "办公室用户"
    data = local / "ResourceManager.Server"
    install = local / "Programs/ResourceManager.Server"
    startup = data / "startup"
    startup.mkdir(parents=True)
    env["LOCALAPPDATA"] = str(local)
    config = startup / "server.json"
    config.write_text(json.dumps({**settings, "data-dir": str(data)}), encoding="utf-8")
    portable = subprocess.Popen([str(initial / exe), "--config", str(config)], cwd=initial, env=env,
                                creationflags=hidden, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    setup = None
    try:
        for _ in range(80):
            assert portable.poll() is None, "portable fixture failed to start"
            try:
                before = read(base + "state")["server"]
                break
            except OSError:
                time.sleep(.15)
        else:
            raise AssertionError("portable fixture not ready")
        assert not read(base + "updates")["enabled"]
        assert before["serverName"] == "测试办公室"
        wrong = root / "wrong-data"
        (wrong / "startup").mkdir(parents=True)
        (wrong / "startup/server.json").write_text(json.dumps({**settings, "data-dir": str(wrong)}), encoding="utf-8")
        run(powershell + ["-File", str(package / "Install-Server.ps1"), "-DataDirectory", str(wrong),
                          "-NoStartup"], package, expected=1)
        assert not (wrong / "server.db").exists() and not (install / "current").exists()
        assert read(base + "state")["server"]["serverId"] == before["serverId"]
        print("PASS active server and mismatched data directory rejected without starting a new database")
        command = [os.environ["ComSpec"], "/d", "/v:off", "/c", "Install.cmd", "-NoStartup"]
        setup = subprocess.Popen(command, cwd=package, creationflags=hidden, env=env, stdin=subprocess.PIPE,
                                 stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        prompt = threading.Event()
        lines = []

        def collect():
            for line in setup.stdout:
                lines.append(line)
                if b"Ctrl+C" in line:
                    prompt.set()

        reader = threading.Thread(target=collect, daemon=True)
        reader.start()
        assert prompt.wait(18), output(b"".join(lines))
        assert portable.poll() is None and not (install / "current").exists()
        portable.terminate()
        portable.wait(timeout=12)
        setup.stdin.write(b"\r\n\r\n")
        setup.stdin.close()
        setup.wait(timeout=75)
        reader.join(timeout=3)
        assert setup.returncode == 0, output(b"".join(lines))
        after = read(base + "state")["server"]
        assert after["serverId"] == before["serverId"] and after["serverName"] == before["serverName"]
        assert after["version"] == version and read(base + "updates")["enabled"]
        caps = read(f"http://127.0.0.1:{api}/api/v1/workspace/capabilities")
        assert "library-folders-v1" in caps["features"]
        print("PASS Install.cmd detects portable process, waits for exit, preserves identity and enables online updates")
        if tuple(map(int, version.split("."))) >= (0, 12, 1):
            pid = (startup / "server.pid").read_text()
            report = run(powershell + ["-File", str(package / "Install-Server.ps1"),
                                      "-CheckWebsiteAccess", "-WebsiteAdminPort", str(admin)], package)
            assert version in report and "IPv4" in report, report
            assert read(base + "state")["server"] == after and (startup / "server.pid").read_text() == pid
            print("PASS website setup checks the managed process and skips loopback-only installations")
    finally:
        if portable.poll() is None:
            portable.terminate()
            portable.wait(timeout=12)
        if setup and setup.poll() is None:
            setup.stdin.close()
            setup.wait(timeout=65)
        # Only the exact executable launched under this fresh test root is eligible for cleanup.
        env["QA_SERVER_EXE"] = str(install / "current" / exe)
        run(powershell + ["-Command", """
            $ErrorActionPreference='Stop'
            foreach ($server in Get-Process -Name 'ResourceManager.Server' -ErrorAction SilentlyContinue) {
                if ($server.Path -eq $env:QA_SERVER_EXE) {
                    Stop-Process -InputObject $server
                    if (-not $server.WaitForExit(12000)) { throw 'fixture still running' }
                }
            }"""], root)
