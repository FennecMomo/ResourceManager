#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'Programs\ResourceManager.Server'),
    [string]$DataDirectory = (Join-Path $env:LOCALAPPDATA 'ResourceManager.Server'),
    [switch]$NoStartup,
    [switch]$NoStart
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
$data = [IO.Path]::GetFullPath($DataDirectory).TrimEnd('\')
$current = Join-Path $root 'current'
$startup = Join-Path $data 'startup'
$config = Join-Path $startup 'server.json'
$launcher = Join-Path $startup 'start-server.ps1'
$exe = 'ResourceManager.Server.exe'
if (Test-Path -LiteralPath $current) {
    throw '已安装服务端，请从管理页的“服务端更新”选择原始 ZIP 包升级。'
}
if (($data + '\').StartsWith($root + '\',[StringComparison]::OrdinalIgnoreCase)) { throw '数据目录必须独立于程序目录。' }
if (Test-Path -LiteralPath $launcher) { throw '存在旧启动脚本。请先停用并备份旧安装，防止重复启动。' }
& (Join-Path $PSScriptRoot $exe) verify-install
if ($LASTEXITCODE -ne 0) { throw '完整性验证失败。请使用完整解压的服务端安装包。' }
[IO.Directory]::CreateDirectory($startup) | Out-Null
if (-not (Test-Path -LiteralPath $config)) {
    $settings = [ordered]@{
        'data-dir'=$data; 'server-name'=$env:COMPUTERNAME; 'api-address'='0.0.0.0'; 'api-port'=37644
        'admin-port'=37646; 'discovery-enabled'=$true; 'discovery-port'=37645
    }
    [IO.File]::WriteAllText($config,($settings | ConvertTo-Json),[Text.UTF8Encoding]::new($false))
}
$settings = [IO.File]::ReadAllText($config) | ConvertFrom-Json
if ($settings.'data-dir' -ne $data) { throw '配置中的 data-dir 与指定的数据目录不一致。' }
& (Join-Path $PSScriptRoot $exe) check-config --config $config
if ($LASTEXITCODE -ne 0) { throw '请检查服务端配置。' }
$stage = Join-Path $root ('install-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory((Join-Path $stage 'wwwroot\admin')) | Out-Null
$manifest = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'update.json')) | ConvertFrom-Json
foreach ($item in $manifest.files) {
    if ($item.path -eq $exe -or $item.path -like 'wwwroot/admin/*') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $item.path) -Destination (Join-Path $stage $item.path)
    }
}
foreach ($file in @('update.json','update.sig')) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $stage }
[IO.Directory]::Move($stage,$current)
[IO.File]::WriteAllText((Join-Path $root 'managed-v1'),$config)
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
[IO.File]::WriteAllText($launcher,$script.Replace('__ROOT__',$root.Replace("'","''")),[Text.UTF8Encoding]::new($true))
if (-not $NoStartup) {
    $linkPath = Join-Path ([Environment]::GetFolderPath('Startup')) 'ResourceManager Server.lnk'
    if (Test-Path -LiteralPath $linkPath) { throw '启动目录已有同名快捷方式，请检查旧安装。' }
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($linkPath)
    $link.TargetPath = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $link.Arguments = '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "' + $launcher + '"'
    $link.WorkingDirectory = $startup
    $link.WindowStyle = 7
    $link.Save()
}
Write-Output "安装完成 $current"
if (-not $NoStart) { & $launcher }
