#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'Programs\ResourceManager.Server'),
    [string]$DataDirectory = (Join-Path $env:LOCALAPPDATA 'ResourceManager.Server'),
    [switch]$NoStartup,
    [switch]$NoStart,
    [switch]$Interactive,
    [switch]$EnableLanRepair,
    [switch]$CheckLanRepair,
    [ValidatePattern('^[0-9a-f]{32}$')][string]$RemoveLanRepair,
    [switch]$WebsiteAccess,
    [switch]$CheckWebsiteAccess,
    [ValidateRange(1,65535)][int]$WebsiteAdminPort = 37646
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'WebsiteAccess.ps1')
. (Join-Path $PSScriptRoot 'LanRepair.ps1')
if ($CheckWebsiteAccess -or $WebsiteAccess) {
    if ($CheckWebsiteAccess) { Invoke-WebsiteAccess $WebsiteAdminPort -CheckOnly }
    else { Start-WebsiteSetup $WebsiteAdminPort }
    return
}

$root = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
$data = [IO.Path]::GetFullPath($DataDirectory).TrimEnd('\')
$current = Join-Path $root 'current'
$startup = Join-Path $data 'startup'
$config = Join-Path $startup 'server.json'
$launcher = Join-Path $startup 'start-server.ps1'
$exe = 'ResourceManager.Server.exe'
$source = Join-Path $PSScriptRoot $exe
$marker = Join-Path $root 'managed-v1'
$pending = Join-Path $root 'installing-v1'
$utf8 = [Text.UTF8Encoding]::new($false)
if (($data + '\').StartsWith($root + '\',[StringComparison]::OrdinalIgnoreCase)) { throw '数据目录必须独立于程序目录。' }
if (-not [IO.File]::Exists($source)) { throw '缺少服务端程序。请完整解压 ZIP 后再运行 Install.cmd。' }
& $source verify-install
if ($LASTEXITCODE -ne 0) { throw '完整性验证失败。请使用完整解压的服务端安装包。' }

if ($EnableLanRepair -or $RemoveLanRepair -or $CheckLanRepair) {
    if (([int][bool]$EnableLanRepair + [int][bool]$RemoveLanRepair + [int][bool]$CheckLanRepair) -ne 1) {
        throw '一次只能选择一项网络修复助手操作。'
    }
    Invoke-LanRepairSetup -Source $source -AdminPort $WebsiteAdminPort -RemoveId $RemoveLanRepair -CheckOnly:$CheckLanRepair
    return
}

function Get-InstallFileDigest([string]$Path) {
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        $stream = [IO.File]::OpenRead($Path)
        try { return [BitConverter]::ToString($hash.ComputeHash($stream)) }
        finally { $stream.Dispose() }
    } finally { $hash.Dispose() }
}

$manifestPath = Join-Path $PSScriptRoot 'update.json'
$manifest = [IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json
$ticket = (Get-InstallFileDigest $manifestPath) + '|' + $config
$resuming = [IO.File]::Exists($pending)
if ($resuming) {
    if ([IO.File]::ReadAllText($pending) -ne $ticket) { throw '其他版本或数据目录的安装尚未完成，请用原安装包重试。' }
} elseif ((Test-Path -LiteralPath $current) -or (Test-Path -LiteralPath $marker)) {
    throw '已安装服务端，请从管理页的“服务端更新”选择原始 ZIP 包升级。'
} elseif (Test-Path -LiteralPath $launcher) {
    throw '存在旧启动脚本。请先停用并备份旧安装，防止重复启动。'
}
if (-not $NoStartup) {
    $startupFolder = [Environment]::GetFolderPath('Startup', 'Create')
    $linkPath = Join-Path $startupFolder 'ResourceManager Server.lnk'
    if (-not $resuming -and (Test-Path -LiteralPath $linkPath)) { throw '启动目录已有同名快捷方式，请检查旧安装。' }
}

function Read-InstallationIdentity {
    $json = & $source install-info $data
    if ($LASTEXITCODE -ne 0) { throw "无法读取原服务器身份，已停止安装。请核对数据目录 $data" }
    return ($json | ConvertFrom-Json)
}

function Read-LocalServer([int]$Port) {
    $request = [Net.WebRequest]::Create("http://127.0.0.1:$Port/admin/api/state")
    $request.Proxy = $null
    $request.AllowAutoRedirect = $false
    $request.Timeout = 2000
    try {
        $response = $request.GetResponse()
        try {
            $reader = [IO.StreamReader]::new($response.GetResponseStream())
            try { return ($reader.ReadToEnd() | ConvertFrom-Json).server }
            finally { $reader.Dispose() }
        } finally { $response.Dispose() }
    } catch [Net.WebException] { return $null }
}

$identity = Read-InstallationIdentity
$existing = [IO.File]::Exists($config)
if ($existing) {
    $settings = [IO.File]::ReadAllText($config) | ConvertFrom-Json
    if ($settings.'data-dir' -ne $data) { throw '配置中的 data-dir 与指定的数据目录不一致。' }
} else {
    $settings = [ordered]@{
        'data-dir'=$data; 'server-name'=$env:COMPUTERNAME; 'api-address'='0.0.0.0'; 'api-port'=37644
        'admin-port'=37646; 'discovery-enabled'=$true; 'discovery-port'=37645
    }
    if (-not (Test-Path -LiteralPath (Join-Path $data 'uploads')) -and -not $identity.serverId) {
        $settings['upload-dir'] = './uploads'
    }
}
$adminPort = if ($settings.'admin-port') { [int]$settings.'admin-port' } else { 37646 }
$apiPort = if ($settings.'api-port') { [int]$settings.'api-port' } else { 37644 }
$running = Read-LocalServer $adminPort
if ($running) {
    if (-not $identity.serverId -or $identity.serverId -ne $running.serverId) {
        throw "运行中的服务器与数据目录 $data 身份不符。请核对原服务端的 data-dir 和启动配置，未切换服务。"
    }
    if (-not $Interactive) { throw '请先停止正在运行的旧服务端，再执行安装。' }
    Write-Host "已识别服务端「$($running.serverName)」$($running.version)，将保留原数据目录 $data"
    Write-Host '请在旧服务端窗口按 Ctrl+C 正常退出，并停用原来的启动脚本。不要关闭本安装窗口。'
    $null = Read-Host '旧服务退出后，回到这里按回车继续'
}
if ($running -or -not $NoStart) {
    for ($attempt = 0; ; $attempt++) {
        $ports = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()
        if ($ports.Port -notcontains $adminPort -and $ports.Port -notcontains $apiPort) { break }
        if (-not $running -or $attempt -ge 32) {
            throw "端口 $apiPort 或 $adminPort 仍在使用。请先正常退出旧服务，再运行 Install.cmd。"
        }
        Start-Sleep -Milliseconds 250
    }
}
if ($running) {
    $identity = Read-InstallationIdentity
    if ($identity.serverId -ne $running.serverId) { throw '原服务器身份已变化，已停止安装。' }
}

if ($identity.serverId) {
    $snapshot = Join-Path $data ('backups\before-install-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($snapshot) | Out-Null
    foreach ($database in @('server.db','workspace.db')) {
        foreach ($suffix in @('','-wal','-shm','-journal')) {
            $file = Join-Path $data ($database + $suffix)
            if ([IO.File]::Exists($file)) { [IO.File]::Copy($file, (Join-Path $snapshot ($database + $suffix))) }
        }
    }
    if ($existing) { [IO.File]::Copy($config, (Join-Path $snapshot 'server.json')) }
    Write-Host "保留服务器 ID $($identity.serverId)，原数据库与配置已备份到 $snapshot"
}
[IO.Directory]::CreateDirectory($startup) | Out-Null
# A failed 0.7.x attempt may have created a default config before copying any program files.
if ($identity.serverName -and $settings.'server-name' -eq $env:COMPUTERNAME -and $identity.serverName -ne $env:COMPUTERNAME) {
    $settings.'server-name' = $identity.serverName
    $existing = $false
}
if (-not $existing) { [IO.File]::WriteAllText($config,($settings | ConvertTo-Json),$utf8) }
& $source check-config --config $config
if ($LASTEXITCODE -ne 0) { throw '请检查服务端配置。' }

# Do not rename a populated directory. An open handle anywhere below it can deny Directory.Move on Windows.
# The ticket permits a retry only for this signed manifest and this configuration, never for an existing installation.
[IO.Directory]::CreateDirectory($root) | Out-Null
if (-not $resuming) {
    $claim = [IO.File]::Open($pending, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $bytes = $utf8.GetBytes($ticket)
        $claim.Write($bytes, 0, $bytes.Length)
    } finally { $claim.Dispose() }
}
$payload = @($manifest.files | Where-Object { $_.path -eq $exe -or $_.path -like 'wwwroot/admin/*' })
[IO.Directory]::CreateDirectory((Join-Path $current 'wwwroot\admin')) | Out-Null
foreach ($name in @($payload.path) + @('update.json','update.sig')) {
    $from = Join-Path $PSScriptRoot $name
    $to = Join-Path $current $name
    if ([IO.File]::Exists($to)) {
        if ((Get-InstallFileDigest $from) -eq (Get-InstallFileDigest $to)) { continue }
        if (-not $resuming -or [IO.File]::Exists($marker)) { throw "安装目录中存在不同的文件，已停止安装。$to" }
        # Preserve any incomplete copy on recovery.
        $save = Join-Path $root ('partial-' + [Guid]::NewGuid().ToString('N') + '-' + [IO.Path]::GetFileName($to))
        [IO.File]::Copy($to,$save)
    }
    for ($tryNumber = 0; ; $tryNumber++) {
        try { [IO.File]::Copy($from,$to,$resuming -and -not [IO.File]::Exists($marker)); break }
        catch [IO.IOException], [UnauthorizedAccessException] {
            if ($tryNumber -ge 9) { throw "无法写入 $to。请检查文件占用或目录权限，解除后可重试同一安装包。$($_.Exception.Message)" }
            Start-Sleep -Milliseconds 300
        }
    }
}
& $source verify-payload $current
if ($LASTEXITCODE -ne 0) { throw '安装目录文件验证失败，未启动服务端。请用同一安装包重试。' }
$script = @'
$ErrorActionPreference = 'Stop'
$exe = Join-Path '__ROOT__' 'current\ResourceManager.Server.exe'
$config = Join-Path $PSScriptRoot 'server.json'
$settings = [IO.File]::ReadAllText($config) | ConvertFrom-Json
$port = if ($settings.'admin-port') { [int]$settings.'admin-port' } else { 37646 }
$mutex = [Threading.Mutex]::new($false, "Local\ResourceManager.Server.Launch.$port")
$locked = $false
try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { return }
    if (Get-Process -Name 'ResourceManager.Server' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) { return }
    $version = (Get-Item -LiteralPath $exe).VersionInfo.FileVersion
    $version = ([version]$version).ToString(3)
    $argsList = @('--config',('"' + $config + '"'))
    $server = Start-Process -FilePath $exe -ArgumentList $argsList -WorkingDirectory (Split-Path -Parent $exe) -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $PSScriptRoot 'server.stdout.log') -RedirectStandardError (Join-Path $PSScriptRoot 'server.stderr.log')
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($server.HasExited) { throw "启动失败，退出代码 $($server.ExitCode)。请检查启动日志。" }
        try {
            $state = Invoke-RestMethod "http://127.0.0.1:$port/admin/api/state" -TimeoutSec 2
            if ($state.server.version -eq $version -and -not $server.HasExited) {
                $server.Id | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'server.pid') -Encoding ascii
                Write-Output "ResourceManager.Server $version (PID $($server.Id)) http://127.0.0.1:$port/admin/"
                return
            }
        } catch { }
        Start-Sleep -Milliseconds 250
    }
    throw '服务尚未就绪，请检查启动日志。'
} catch {
    [string]$_ | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'startup-error.log') -Encoding utf8
    throw
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
'@
$script = $script.Replace('__ROOT__',$root.Replace("'","''"))
if ([IO.File]::Exists($launcher)) {
    if ([IO.File]::ReadAllText($launcher) -cne $script) { throw '已有不同的启动脚本，已停止安装。' }
} else { [IO.File]::WriteAllText($launcher,$script,[Text.UTF8Encoding]::new($true)) }
if ([IO.File]::Exists($marker)) {
    if ([IO.File]::ReadAllText($marker) -ne $config) { throw '已安装的配置路径不同，已停止安装。' }
} else { [IO.File]::WriteAllText($marker,$config,$utf8) }
if (-not $NoStartup) {
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($linkPath)
    $arguments = '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "' + $launcher + '"'
    if (Test-Path -LiteralPath $linkPath) {
        if ($link.Arguments -ne $arguments) { throw '启动目录已有其他安装的快捷方式，已停止安装。' }
    } else {
        $link.TargetPath = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $link.Arguments = $arguments
        $link.WorkingDirectory = $startup
        $link.WindowStyle = 7
        $link.Save()
    }
}
if (-not $NoStart) {
    & $launcher
    $started = Read-LocalServer $adminPort
    if ($started.version -ne $manifest.version -or ($identity.serverId -and $started.serverId -ne $identity.serverId)) {
        throw "服务端身份或版本检查未通过，请检查 $startup 下的启动日志。"
    }
    $updates = Invoke-RestMethod "http://127.0.0.1:$adminPort/admin/api/updates" -TimeoutSec 5
    if (-not $updates.enabled) { throw '服务端尚未启用在线更新，请核对启动目录。' }
    Write-Host "已启动「$($started.serverName)」$($started.version)，服务端在线更新已启用。"
}
Remove-Item -LiteralPath $pending
Write-Output "安装完成 $current"
if ($Interactive -and !$NoStart -and $settings.'api-address' -notin @('127.0.0.1','::1')) {
    if ((Read-Host '需要让同一办公网段访问托管网站吗？输入 Y 打开一次性设置，直接回车跳过') -eq 'Y') {
        try { Start-WebsiteSetup $adminPort (Join-Path $current $exe) }
        catch { Write-Warning "网站设置未完成。$($_.Exception.Message) 可另行运行 Install.cmd -WebsiteAccess。服务端已安装并启动。" }
    }
}
