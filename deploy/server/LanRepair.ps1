# Optional Windows service. This file is embedded in the signed Install-Server.ps1.
# No elevation, firewall changes or service installation during normal startup or upgrades.
function Invoke-LanRepairSetup {
    param([string]$Source, [int]$AdminPort, [string]$RemoveId, [switch]$CheckOnly, [string[]]$TrustedHashes)
    if (!$CheckOnly) {
        $who = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
        if (!$who.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw '请在服务端电脑上使用管理员 PowerShell 运行此命令。日常运行服务端不需要提升权限。'
        }
    }
    if ($RemoveId) {
        $id = $RemoveId
    } else {
        $local = "http://127.0.0.1:$AdminPort/admin/api"
        $state = (Read-WebsiteServer "$local/state").server
        $monitor = Read-WebsiteServer "$local/monitor"
        $hostInfo = Get-WebsiteHost $AdminPort
        $id = $state.serverId
        if (!$monitor.enabled -or $monitor.serverId -cne $id -or $hostInfo.Name -cne "ResourceManager.Websites.$id" -or
            $state.apiPort -ne $hostInfo.ApiPort -or $state.adminPort -ne $AdminPort) {
            throw '请先启动支持监测的受管版本，并核对服务器身份和端口。'
        }
        $proc = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$([int]$monitor.serverPid)"
        if (!$proc -or $proc.ExecutablePath -ne $hostInfo.Program) { throw '当前服务进程和安装路径不一致。' }
        $sid = (Invoke-CimMethod -InputObject $proc -MethodName GetOwnerSid).Sid
        if (!$sid) { throw '无法确认运行服务端的用户。' }
        $target = [ordered]@{
            serverId = $id; program = $hostInfo.Program; userSid = $sid; apiPort = [int]$state.apiPort
            discoveryPort = [int]$state.discoveryPort; adminPort = $(if ($state.adminLan) { $AdminPort } else { 0 })
        }
    }
    if ($id -cnotmatch '^[0-9a-f]{32}$') { throw '服务器编号不正确。' }
    $name = "ResourceManager.LanRepair.$id"
    $base = [Environment]::GetFolderPath('ProgramFiles')
    if (![Environment]::Is64BitProcess -or !$base) { throw '需要 64 位 Windows PowerShell。' }
    $folder = [IO.Path]::Combine($base, $name)
    $exe = Join-Path $folder 'ResourceManager.LanRepair.exe'
    $cfg = Join-Path $folder 'target.json'
    $command = '"' + $exe + '" lan-repair-service'
    $service = Get-CimInstance -ClassName Win32_Service -Filter "Name='$name'"
    if ($service -and $service.PathName -ne $command) { throw '同名服务的程序路径不匹配。' }
    if ($TrustedHashes) {
        # Standalone setup pins the installed payload to a supported build, including after copy.
        $Source = $target.program
        $expected = (Get-FileHash -LiteralPath $Source -Algorithm SHA256).Hash
        if ($expected -notin $TrustedHashes) { throw '此助手与正在运行的服务端版本不匹配，请使用对应版本的助手。' }
    }
    if ($CheckOnly) {
        [pscustomobject]@{ Service=$name; State=$service.State; Program=$target.program; ApiPort=$target.apiPort; Monitor=$monitor.lanHelper }
        return
    }
    if ($RemoveId) {
        if (!$service) { throw '未找到该服务器的网络修复助手。' }
        if ($service.State -ne 'Stopped') { Stop-Service -Name $name -ErrorAction Stop }
        $removed = Invoke-CimMethod -InputObject $service -MethodName Delete
        if ($removed.ReturnValue -ne 0) { throw "无法卸载修复助手，代码 $($removed.ReturnValue)。" }
        Write-Output "已卸载 $name。未修改防火墙或数据。程序副本保留在 $folder，可在确认后手动移除。"
        return
    }
    if ($service) {
        if (!(Test-Path -LiteralPath $cfg -PathType Leaf)) { throw '修复助手配置缺失，请先核对原安装。' }
        $registered = [IO.File]::ReadAllText($cfg) | ConvertFrom-Json
        foreach ($key in $target.Keys) {
            if ($registered.$key -ne $target[$key]) { throw '用户、端口或程序已变化，请核对后重新安装网络修复助手。' }
        }
        if ($service.State -ne 'Running') { Start-Service -Name $name }
        Write-Output "$name 已启用。"
        return
    }
    # Never execute a service payload out of a user-writable installation directory.
    if (Test-Path -LiteralPath $folder) { throw "目标目录已存在，请核对原安装和备份。$folder" }
    $null = New-Item -ItemType Directory -Path $folder -ErrorAction Stop
    if ((Get-Item -LiteralPath $folder).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw '不支持链接目录。' }
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($entry in @('S-1-5-18','S-1-5-32-544')) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($entry), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    Set-Acl -LiteralPath $folder -AclObject $acl
    if (!$TrustedHashes) {
        $manifest = [IO.File]::ReadAllText((Join-Path (Split-Path -Parent $Source) 'update.json')) | ConvertFrom-Json
        $expected = ($manifest.files | Where-Object path -eq 'ResourceManager.Server.exe').sha256
    }
    Copy-Item -LiteralPath $Source -Destination $exe -ErrorAction Stop
    if (!$expected -or (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ne $expected) { throw '受保护副本校验失败。' }
    [IO.File]::WriteAllText($cfg, ($target | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
    $null = New-Service -Name $name -BinaryPathName $command -StartupType Automatic -Description '资源管理器局域网修复助手，仅重新应用已授权的本机服务端现有入站规则。'
    Start-Service -Name $name -ErrorAction Stop
    Write-Output "已启用 $name。仅限 $($target.program)，不创建入站规则。"
}
