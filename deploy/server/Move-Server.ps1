#requires -Version 5.1
[CmdletBinding()]
param([string]$ParentDirectory, [int]$AdminPort=37646, [switch]$ConfirmMove)
$ErrorActionPreference = 'Stop'
$base = "http://127.0.0.1:$AdminPort/admin/api"
$serverId = ''
$servicePid = 0
function Invoke-LocalServer([string]$Route, [switch]$Post, [string]$Zip) {
    $req = [Net.HttpWebRequest]::Create("$base/$Route")
    $req.Proxy = $null
    $req.AllowAutoRedirect = $false
    $req.Timeout = 10000
    if ($Post) {
        $req.Method = 'POST'
        $req.Timeout = 7200000
        $req.ReadWriteTimeout = 7200000
        $req.Headers['X-ResourceManager-Update'] = '1'
        $req.Headers['X-ResourceManager-Server'] = $serverId
        $req.Headers['X-ResourceManager-Pid'] = "$servicePid"
        $req.ContentLength = 0
        if ($Zip) {
            $req.ContentType = 'application/zip'
            $req.AllowWriteStreamBuffering = $false
            $source = [IO.File]::OpenRead($Zip)
            try {
                $req.ContentLength = $source.Length
                $dest = $req.GetRequestStream()
                try { $source.CopyTo($dest) } finally { $dest.Dispose() }
            } finally { $source.Dispose() }
        }
    }
    try { $response = $req.GetResponse() }
    catch [Net.WebException] {
        if (!$_.Exception.Response) { throw }
        $response = $_.Exception.Response
    }
    try {
        $reader = [IO.StreamReader]::new($response.GetResponseStream(), [Text.Encoding]::UTF8)
        try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
        if ([int]$response.StatusCode -ge 300) { throw "$Route 请求失败 $($response.StatusCode) $text" }
        if ($text) { return ($text | ConvertFrom-Json) }
    } finally { $response.Dispose() }
}
function Read-MoveState {
    $state = (Invoke-LocalServer 'state').server
    if ($state.serverId -ne $serverId) { throw '服务器身份发生变化，已停止。' }
    $updates = Invoke-LocalServer 'updates'
    if (!$updates.enabled -or $updates.last.state -eq 'restarting') { throw '需要正常运行的 Windows 安装版，请等待已有更新完成。' }
    return (Invoke-LocalServer 'updates/storage')
}
function Get-CheckedProcess([string]$Root) {
    $number = [int][IO.File]::ReadAllText((Join-Path $startup 'server.pid')).Trim()
    $proc = Get-Process -Id $number
    if ($proc.Path -ne (Join-Path $Root 'current\ResourceManager.Server.exe')) { throw '服务进程路径与安装记录不一致。' }
    return $proc
}
function Test-InstalledFiles([string]$Exe, [string]$Folder) {
    & $Exe verify-payload $Folder
    if ($LASTEXITCODE -ne 0) { throw "程序签名或文件清单校验失败 $Folder" }
}
function Confirm-Storage([string]$Path) {
    $current = Read-MoveState
    if ($current.installRoot -ne $Path -or $current.resources -lt $before.resources -or $current.published -lt $before.published) {
        throw '服务目录或资源数与迁移前不符，请保留所有文件。'
    }
    return $current
}

$state = (Invoke-LocalServer 'state').server
$serverId = $state.serverId
if ($serverId -notmatch '^[0-9a-f]{32}$' -or $state.version -notin '0.10.1','0.10.2') { throw '本工具适用于 0.10.1 或 0.10.2 安装版。' }
$before = Read-MoveState
$old = $before.installRoot
$startup = Join-Path $before.dataDirectory 'startup'
$config = Join-Path $startup 'server.json'
$launcher = Join-Path $startup 'start-server.ps1'
$marker = Join-Path $old 'managed-v1'
$original = [IO.File]::ReadAllText($launcher)
$from = "'" + $old.Replace("'","''") + "'"
if ([IO.File]::ReadAllText($marker) -ne $config -or !$original.Contains($from)) { throw '启动脚本或安装标记与本机安装目录不符。' }
$null = Get-CheckedProcess $old
if (!$ParentDirectory) {
    Add-Type -AssemblyName System.Windows.Forms
    $picker = New-Object System.Windows.Forms.FolderBrowserDialog
    $picker.Description = '请选择非 C 盘的父文件夹，将在其中创建 ResourceManager.Server'
    try {
        if ($picker.ShowDialog() -ne 'OK') { Write-Host '已取消，未修改服务器。'; return }
        $ParentDirectory = $picker.SelectedPath
    } finally { $picker.Dispose() }
}
$parent = Get-Item -LiteralPath $ParentDirectory
if (!$parent.PSIsContainer -or $parent.FullName -notmatch '^[A-Za-z]:\\') { throw '请选择本机磁盘上的文件夹。' }
for ($dir=$parent; $dir; $dir=$dir.Parent) {
    if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '不要选择目录链接、映射盘或挂载点。' }
}
$drive = [IO.DriveInfo]::new($parent.Root.FullName)
if ($drive.DriveType -ne 'Fixed' -or $drive.Name -eq 'C:\' -or $drive.Name -eq ($env:SystemDrive+'\')) { throw '请选择非 C 盘、非系统盘的本机固定磁盘。' }
$target = Join-Path $parent.FullName 'ResourceManager.Server'
if ($parent.Name -eq 'ResourceManager.Server') { $target = $parent.FullName }
$uploads = Join-Path $target 'uploads'
if ($target -eq $old -and $before.uploadDirectory -eq $uploads) { Write-Host "已迁移，无需重复操作。$uploads"; return }
if ($before.uploadDirectory -ne (Join-Path $before.dataDirectory 'uploads') -or
    ([IO.File]::ReadAllText($config) | ConvertFrom-Json).PSObject.Properties['upload-dir'] -or $env:RM_UPLOAD_DIR) { throw '发现自定义上传目录，保持不变。' }
if ($target -ne $old -and (Test-Path -LiteralPath $target)) {
    $item = Get-Item -LiteralPath $target -Force
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or @(Get-ChildItem -LiteralPath $target -Force).Count) {
        throw "目标目录已有文件或为链接，请选择其他目录。$target"
    }
}
if ($drive.AvailableFreeSpace -lt ([long]$before.declaredBytes + 512MB)) { throw '目标盘剩余空间不足。' }
$zip = Join-Path $PSScriptRoot 'ResourceManager.Server-0.10.2-win-x64.zip'
if ($state.version -eq '0.10.1' -and ![IO.File]::Exists($zip)) { throw '未找到随附的签名升级包。请完整解压外层 ZIP。' }
Write-Host "服务端 $($state.serverName)  v$($state.version)   $($before.resources) 份资源"
Write-Host "原程序 $old"
Write-Host "原资源 $($before.uploadDirectory)"
Write-Host "新程序 $target\current"
Write-Host "新资源 $uploads"
Write-Host "数据库及启动入口保留在 $($before.dataDirectory)"
Write-Host '0.10.1 将先更新到 0.10.2。迁移会重启服务，请避开正在上传和下载的时段，完成前不要关闭窗口。'
if (!$ConfirmMove -and (Read-Host '输入 Y 开始，其他键取消') -ne 'Y') { Write-Host '已取消。'; return }
$probe = Join-Path $parent.FullName ('.rm-write-'+[guid]::NewGuid().ToString('N'))
[IO.File]::Open($probe,'CreateNew','Write','None').Dispose()
[IO.File]::Delete($probe)
if ($state.version -eq '0.10.1') {
    Write-Host '正在由原服务验证签名并更新，等待服务重新就绪…'
    $job = Invoke-LocalServer 'updates/prepare' -Post -Zip $zip
    if ($job.version -ne '0.10.2' -or $job.id -notmatch '^[a-f0-9]{32}$') { throw '更新包版本不符。' }
    $null = Invoke-LocalServer "updates/apply/$($job.id)" -Post
    $done = $false
    for ($i=0; $i -lt 120; $i++) {
        Start-Sleep -Seconds 1
        try { $u = Invoke-LocalServer 'updates' } catch { continue }
        if ($u.last.to -eq '0.10.2' -and $u.last.state -in 'error','rollback') { throw $u.last.message }
        if ($u.version -eq '0.10.2' -and $u.last.state -eq 'success') { $done=$true;break }
    }
    if (!$done) { throw '升级尚未确认，未搬迁资源，请核对管理页。' }
}
$checked = Confirm-Storage $old
if ($checked.uploadDirectory -ne $before.uploadDirectory -or $checked.dataDirectory -ne $before.dataDirectory) {
    throw '升级后数据路径发生变化，未搬迁，请核对配置。'
}
if ($target -ne $old) {
    $proc = Get-CheckedProcess $old
    $servicePid = $proc.Id
    $sourceFolder = Join-Path $old 'current'
    $newFolder = Join-Path $target 'current'
    $exe = Join-Path $sourceFolder 'ResourceManager.Server.exe'
    Test-InstalledFiles $exe $sourceFolder
    [IO.Directory]::CreateDirectory($target) | Out-Null
    if (@(Get-ChildItem -LiteralPath $target -Force).Count) { throw '目标目录已变化。' }
    Copy-Item -LiteralPath $sourceFolder -Destination $newFolder -Recurse
    Test-InstalledFiles $exe $newFolder
    [IO.File]::Copy($marker,(Join-Path $target 'managed-v1'))
    $token = [guid]::NewGuid().ToString('N')
    $backup = Join-Path $startup "start-before-move-$token.ps1.bak"
    $next = Join-Path $startup "start-next-$token.tmp"
    $updated = $original.Replace($from,("'"+$target.Replace("'","''")+"'"))
    [IO.File]::WriteAllText($next,$updated,[Text.UTF8Encoding]::new($true))
    if ([IO.File]::ReadAllText($launcher) -cne $original) { throw '启动脚本已变化。' }
    Write-Host '正在正常停止旧实例并切换启动位置…'
    $null = Invoke-LocalServer 'updates/storage/stop-for-move' -Post
    if (!$proc.WaitForExit(90000)) { throw '旧实例尚未退出，未启动第二个进程。' }
    try {
        [IO.File]::Replace($next,$launcher,$backup)
        & $launcher
        $null = Confirm-Storage $target
        $null = Get-CheckedProcess $target
    } catch {
        $failure = $_
        $active = @(Get-Process -Name 'ResourceManager.Server' -ErrorAction SilentlyContinue | Where-Object { $_.Path -in $exe,(Join-Path $newFolder 'ResourceManager.Server.exe') })
        if (!$active.Count) {
            if ([IO.File]::Exists($backup)) { [IO.File]::Replace($backup,$launcher,$next) }
            & $launcher
        }
        throw $failure
    }
}
Write-Host '正在迁移并逐文件校验，请等待完成…'
try { $result = Invoke-LocalServer 'updates/storage/migrate' -Post }
catch {
    Write-Warning "程序已切换到 $target 。请保留两边的目录，检查错误信息。修复问题后可重新运行工具，选择同一目标。"
    throw
}
$final = Confirm-Storage $target
if ($result.directory -ne $uploads -or $final.uploadDirectory -ne $uploads -or
    ([IO.File]::ReadAllText($config) | ConvertFrom-Json).'upload-dir' -ne './uploads') { throw '资源位置核对失败。请保留所有文件。' }
Write-Host "迁移完成。已核对 $($result.files) 个文件，服务端记录 $($final.resources) 份。"
Write-Host "当前资源目录 $uploads"
Write-Host "配置备份 $($result.backup)"
if ($result.retained) { Write-Warning "有 $($result.retained) 个旧副本未清理，请保留待核对。" }
Write-Host '旧程序目录暂留供核查，请勿重复启动。'
