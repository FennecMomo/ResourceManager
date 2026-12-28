# Windows PowerShell 5.1. The signed installer and the maintenance package use this same code.
# Run only on the host. Neither publishing a site nor starting the server changes machine policy.

function Get-WebsiteSubnet([string]$Address, [int]$Prefix) {
    $ip = [Net.IPAddress]::Parse($Address)
    if ($ip.AddressFamily -ne 'InterNetwork' -or $Prefix -gt 31) { return }
    $b = $ip.GetAddressBytes()
    $private = ($b[0] -eq 10 -and $Prefix -ge 8) -or
        ($b[0] -eq 172 -and $b[1] -ge 16 -and $b[1] -le 31 -and $Prefix -ge 12) -or
        ($b[0] -eq 192 -and $b[1] -eq 168 -and $Prefix -ge 16)
    if (!$private) { return }
    for ($i = 0; $i -lt 4; $i++) {
        $bits = [Math]::Min(8, [Math]::Max(0, $Prefix - 8 * $i))
        $b[$i] = $b[$i] -band (255 -shl (8 - $bits))
    }
    return ($b -join '.') + '/' + $Prefix
}

function Get-WebsitePorts([int]$ApiPort, [int]$AdminPort) {
    # Matches Website.FirstPort and Website.LastPort. Never grant access to a custom API or admin listener.
    $first = 37800
    $last = 37899
    $start = $first
    foreach ($stop in (@($ApiPort, $AdminPort, ($last + 1)) | Sort-Object -Unique)) {
        if ($stop -lt $first -or $stop -gt ($last + 1)) { continue }
        if ($stop -gt $start + 1) { "$start-$($stop - 1)" }
        elseif ($stop -eq $start + 1) { "$start" }
        $start = $stop + 1
    }
}

function Read-WebsiteServer([string]$Uri) {
    $request = [Net.HttpWebRequest]::Create($Uri)
    $request.Proxy = $null
    $request.AllowAutoRedirect = $false
    $request.Timeout = $request.ReadWriteTimeout = 5000
    $response = $request.GetResponse()
    try {
        if ([int]$response.StatusCode -ne 200) { throw "服务端返回 HTTP $([int]$response.StatusCode)" }
        $reader = [IO.StreamReader]::new($response.GetResponseStream())
        try { $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    } finally { $response.Dispose() }
}

function Get-WebsiteHost([int]$AdminPort) {
    $admin = "http://127.0.0.1:$AdminPort/admin/api"
    try {
        $server = (Read-WebsiteServer "$admin/state").server
        $update = Read-WebsiteServer "$admin/updates"
    } catch {
        throw "连接本机管理端口 $AdminPort 失败。请在运行 ResourceManager.Server 的电脑上打开此工具，核对启动状态和管理端口。$($_.Exception.Message)"
    }
    if ($server.adminPort -ne $AdminPort -or $server.serverId -cnotmatch '^[a-f0-9]{32}$' -or
        !$update.enabled -or $server.version -ne $update.version -or [version]$server.version -lt [version]'0.12.0') {
        throw '需要在已安装并正在运行的 Windows 服务端 0.12.0 或更高版本上设置。'
    }
    $root = (Read-WebsiteServer "$admin/updates/storage").installRoot
    if ($root -notmatch '^[A-Za-z]:\\' -or $root -match '[%*?]') { throw '无法确认本机安装目录。' }
    $expected = [IO.Path]::GetFullPath([IO.Path]::Combine($root,'current\ResourceManager.Server.exe'))
    $ownerIds = @(Get-NetTCPConnection -LocalPort $AdminPort -State Listen |
        Where-Object { $_.LocalAddress -in @('127.0.0.1', '0.0.0.0', '::') } |
        Select-Object -ExpandProperty OwningProcess -Unique)
    if ($ownerIds.Count -ne 1) { throw '未能核对管理端口的本机监听进程。' }
    $process = Get-Process -Id $ownerIds[0]
    if ($process.Path -ne $expected) { throw '服务进程路径与安装记录不匹配。请在服务器本机用管理员权限检查。' }
    $tcp = @(Get-NetTCPConnection -State Listen -OwningProcess $process.Id)
    $api = @($tcp | Where-Object { $_.LocalPort -eq $server.apiPort })
    if ($api.Count -ne 1) { throw '业务与管理端口的进程不一致。' }
    $bind = $api[0].LocalAddress
    $networks = @(Get-NetIPAddress -AddressFamily IPv4 -AddressState Preferred -Type Unicast |
        Where-Object { $bind -eq '0.0.0.0' -or $_.IPAddress -eq $bind } | ForEach-Object {
            $subnet = Get-WebsiteSubnet $_.IPAddress $_.PrefixLength
            if ($subnet) { [pscustomobject]@{ Address=$_.IPAddress; Network=$subnet; Interface=$_.InterfaceAlias } }
        } | Sort-Object Network,Address)
    [pscustomobject]@{
        Name = 'ResourceManager.Websites.' + $server.serverId
        Version = $server.version
        Program = $expected
        ApiPort = [int]$server.apiPort
        Ports = @(Get-WebsitePorts $server.apiPort $AdminPort)
        Networks = $networks
        Listeners = @($tcp | Where-Object {
            $_.LocalPort -ge 37800 -and $_.LocalPort -le 37899 -and $_.LocalPort -notin @($AdminPort,$server.apiPort)
        } | Sort-Object LocalPort)
    }
}

function Test-WebsiteNetwork($Target, $Network) {
    $origin = "http://$($Network.Address):$($Target.ApiPort)"
    $cap = Read-WebsiteServer "$origin/api/v1/workspace/capabilities"
    if ('ResourceManager.Websites.' + $cap.serverId -cne $Target.Name -or
        $cap.features -notcontains 'websites-v1' -or $cap.version -ne $Target.Version) {
        throw '所选网卡上的服务身份或网站功能不匹配。'
    }
    $listen = @($Target.Listeners | Where-Object { $_.LocalAddress -in @('0.0.0.0',$Network.Address) })
    if (!$listen.Count) {
        Write-Host '此网卡尚无网站监听。规则可供以后发布的网站使用。'
        return
    }
    Write-Host "已监听 $($listen.Count) 个托管端口。"
    foreach ($endpoint in ($listen | Select-Object -First 3)) {
        $uri = "http://$($Network.Address):$($endpoint.LocalPort)/"
        $request = [Net.HttpWebRequest]::Create($uri)
        $request.Method = 'HEAD'
        $request.Proxy = $null
        $request.AllowAutoRedirect = $false
        $request.Timeout = 4000
        try {
            $response = $request.GetResponse()
            try { Write-Host "服务器本机 $uri  HTTP $([int]$response.StatusCode)" } finally { $response.Dispose() }
        } catch [Net.WebException] {
            if (!$_.Exception.Response) { throw "服务器本机无法连接 $uri，请先检查服务端监听和网站进程。" }
            Write-Warning "$uri $($_.Exception.Message)"
            $_.Exception.Response.Dispose()
        }
    }
}

function Get-WebsiteRule([string]$Name, [string]$Store) {
    try { $rule = Get-NetFirewallRule -Name $Name -PolicyStore $Store -ErrorAction Stop }
    catch {
        if ($_.CategoryInfo.Category -eq 'ObjectNotFound') { return }
        throw
    }
    if (!$rule) { return }
    if (@($rule).Count -ne 1 -or $rule.Name -ne $Name -or $rule.Group -ne 'ResourceManager.WebsiteAccess.v1' -or
        $rule.Direction -ne 'Inbound' -or $rule.Action -ne 'Allow') {
        throw '同名防火墙规则不属于本工具或用途不同，已保留原规则。'
    }
    $app = Get-NetFirewallApplicationFilter -AssociatedNetFirewallRule $rule
    $address = Get-NetFirewallAddressFilter -AssociatedNetFirewallRule $rule
    $port = Get-NetFirewallPortFilter -AssociatedNetFirewallRule $rule
    if ($port.Protocol -notin @('TCP','6') -or $app.Program -notlike '*\current\ResourceManager.Server.exe') {
        throw '同名规则的程序或协议与网站托管不符，已保留原规则。'
    }
    return [pscustomobject]@{
        Enabled = $rule.Enabled -eq 'True'
        Program = $app.Program
        Ports = ($port.LocalPort | Sort-Object) -join ','
        Local = $address.LocalAddress -join ','
        Remote = $address.RemoteAddress -join ','
        Profile = [string]$rule.Profile
    }
}

function Test-WebsiteRule($Rule, $Target, $Network) {
    if (!$Rule -or !$Rule.Enabled -or $Rule.Profile -ne 'Any' -or $Rule.Program -ne $Target.Program -or
        $Rule.Ports -ne (($Target.Ports | Sort-Object) -join ',')) { return $false }
    # NetSecurity returns either CIDR or a dotted netmask, depending on Windows version.
    $base,$prefix = $Network.Network.Split('/')
    $mask = 0..3 | ForEach-Object { (255 -shl (8 - [Math]::Min(8, [Math]::Max(0, [int]$prefix - 8 * $_)))) -band 255 }
    $valid = @($Network.Network, "$base/$($mask -join '.')")
    return $Rule.Local -in $valid -and $Rule.Remote -in $valid
}

function Set-WebsiteRule($Target, $Network, [bool]$Remove) {
    $name = $Target.Name
    $prior = Get-WebsiteRule $name PersistentStore
    if ($Remove) {
        if (!$prior) { Write-Host '没有需要撤销的网站规则。'; return }
        Remove-NetFirewallRule -Name $name -PolicyStore PersistentStore -ErrorAction Stop
        if (Get-WebsiteRule $name PersistentStore) { throw '未能确认规则已撤销。' }
        Write-Host '已撤销网站托管规则。网站、数据和其他规则未改动。'
        return
    }
    $settings = @{
        Name = $name; PolicyStore = 'PersistentStore'; Enabled = 'True'; Direction = 'Inbound'
        Action = 'Allow'; Profile = 'Any'; Protocol = 'TCP'; LocalPort = $Target.Ports
        LocalAddress = $Network.Network; RemoteAddress = $Network.Network
        Program = $Target.Program; EdgeTraversalPolicy = 'Block'; ErrorAction = 'Stop'
    }
    if (!$prior) {
        New-NetFirewallRule @settings -DisplayName 'ResourceManager 托管网站（选定局域网）' -Group 'ResourceManager.WebsiteAccess.v1' | Out-Null
    } elseif (!(Test-WebsiteRule $prior $Target $Network)) {
        Set-NetFirewallRule @settings | Out-Null
    }
    $saved = Get-WebsiteRule $name PersistentStore
    $active = Get-WebsiteRule $name ActiveStore
    if (!(Test-WebsiteRule $saved $Target $Network) -or !(Test-WebsiteRule $active $Target $Network)) {
        throw '未在持久和活动策略中同时确认网站规则。请核对是否有组织策略限制本地规则，不要重复添加。'
    }
    Write-Host '持久规则和活动策略已核对。请从同网段的另一台电脑打开网站。' -ForegroundColor Green
}

function Invoke-WebsiteAccess([int]$AdminPort, [switch]$CheckOnly, [string]$ExpectedProgram) {
    $target = Get-WebsiteHost $AdminPort
    if ($ExpectedProgram -and $target.Program -ne $ExpectedProgram) { throw '当前服务路径与刚安装的程序不同。' }
    Write-Host "ResourceManager.Server $($target.Version)    $($target.Program)"
    $saved = Get-WebsiteRule $target.Name PersistentStore
    $active = Get-WebsiteRule $target.Name ActiveStore
    if ($saved) { Write-Host "已保存的规则    $($saved.Program)    来源 $($saved.Remote)    TCP $($saved.Ports)" }
    if ($CheckOnly) {
        foreach ($net in $target.Networks) {
            $ok = (Test-WebsiteRule $saved $target $net) -and (Test-WebsiteRule $active $target $net)
            Write-Host "$($net.Interface)    $($net.Address)    $($net.Network)    规则匹配 $ok"
            Test-WebsiteNetwork $target $net
        }
        if (!$target.Networks.Count) { Write-Host '未找到服务端正在监听的 IPv4 内网。' }
        return
    }
    if ($saved -and !$ExpectedProgram -and (Read-Host '输入 D 撤销这条网站规则，直接回车检查或更新') -eq 'D') {
        Set-WebsiteRule $target $null $true
        return
    }
    if (!$target.Networks.Count) { throw '未找到服务端正在监听的 IPv4 内网，没有添加规则。' }
    $net = $target.Networks[0]
    if ($target.Networks.Count -gt 1) {
        for ($i = 0; $i -lt $target.Networks.Count; $i++) {
            $n = $target.Networks[$i]
            Write-Host "[$($i+1)] $($n.Interface)    $($n.Address)    $($n.Network)"
        }
        $number = 0
        if (![int]::TryParse((Read-Host '选择办公网卡的编号，直接回车取消'),[ref]$number) -or
            $number -lt 1 -or $number -gt $target.Networks.Count) { Write-Host '已取消。'; return }
        $net = $target.Networks[$number - 1]
    }
    Test-WebsiteNetwork $target $net
    Write-Host "仅允许 $($net.Network) 网段内的设备访问本机同网段上的服务端程序。"
    Write-Host "网站端口 TCP $($target.Ports -join ',')    业务和管理端口保持原样。"
    if ((Test-WebsiteRule $saved $target $net) -and (Test-WebsiteRule $active $target $net)) {
        Write-Host '网站规则已经匹配，无需重复设置。' -ForegroundColor Green
        return
    }
    if ((Read-Host '输入 Y 为当前及以后托管的网站设置这一条入站规则，直接回车取消') -ne 'Y') {
        Write-Host '已取消，没有修改入站规则。'
        return
    }
    # The service or network may have changed while the operator was choosing a network.
    $current = Get-WebsiteHost $AdminPort
    if ($current.Name -ne $target.Name -or $current.Program -ne $target.Program -or
        ($current.Ports -join ',') -ne ($target.Ports -join ',') -or
        !($current.Networks | Where-Object { $_.Address -eq $net.Address -and $_.Network -eq $net.Network })) {
        throw '服务端或网络在确认期间发生变化，请重新检查。'
    }
    Set-WebsiteRule $current $net $false
}

# The setup package contains only a local maintenance entry point. Never run the server as an
# administrator to edit a firewall rule. Only the short, interactive maintenance process elevates.
function Start-WebsiteSetup([int]$AdminPort, [string]$ExpectedProgram) {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltinRole]::Administrator)
    if ($admin) { Invoke-WebsiteAccess $AdminPort -ExpectedProgram $ExpectedProgram; return }
    if ($AdminPort -ne 37646) {
        throw "请在服务器的管理员 PowerShell 中运行 .\Install-Server.ps1 -WebsiteAccess -WebsiteAdminPort $AdminPort"
    }
    $target = Get-WebsiteHost $AdminPort
    if ($ExpectedProgram -and $target.Program -ne $ExpectedProgram) { throw '服务端程序与本次安装不符。' }
    if (!$target.Networks.Count) { throw '服务未监听 IPv4 内网，未申请管理员权限。' }
    $entry = Join-Path $PSScriptRoot 'Install.cmd'
    Write-Host '请在 Windows 授权窗口中允许打开网站设置。确认网段后再输入 Y。'
    $child = Start-Process -FilePath $entry -ArgumentList '-WebsiteAccess' -Verb RunAs -WindowStyle Normal -Wait -PassThru
    if ($child.ExitCode) { throw '网站设置未完成。' }
}
