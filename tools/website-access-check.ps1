#requires -Version 5.1
# Runs without elevation. All firewall, host and network calls below are private test functions.
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
. (Join-Path $repo 'deploy/server/WebsiteAccess.ps1')

function Confirm-Check($Condition, [string]$Case) {
    if (!$Condition) { throw "Failed: $Case" }
    Write-Host "PASS $Case"
}

$source = [IO.File]::ReadAllText((Join-Path $repo 'ResourceManager.Core/Websites.cs'))
if ($source -notmatch 'FirstPort = (\d+), LastPort = (\d+)') { throw 'Missing Website port bounds' }
Confirm-Check ((Get-WebsitePorts 37644 37646) -eq ($Matches[1] + '-' + $Matches[2])) 'ports match website service'
Confirm-Check (((Get-WebsitePorts 37800 37899) -join ',') -eq '37801-37898') 'exclude first and last reserved ports'
Confirm-Check (((Get-WebsitePorts 37802 37804) -join ',') -eq '37800-37801,37803,37805-37899') 'exclude custom management and API'
Confirm-Check ((Get-WebsiteSubnet '192.168.3.120' 24) -eq '192.168.3.0/24' -and
    (Get-WebsiteSubnet '172.22.182.1' 20) -eq '172.22.176.0/20' -and
    (Get-WebsiteSubnet '10.32.44.55' 23) -eq '10.32.44.0/23') 'private subnet math'
foreach ($ip in '127.0.0.1','169.254.0.1','172.32.1.2','198.18.0.1','2001:db8::1') {
    if (Get-WebsiteSubnet $ip 24) { throw "Ineligible address $ip" }
}
Confirm-Check (!(Get-WebsiteSubnet '192.168.10.1' 15) -and !(Get-WebsiteSubnet '10.1.2.3' 32)) 'no external or host-only ranges'

$fixture = @{
    Id = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'; Root = 'D:\Managed'
    Saved = $null; WriteCount = 0; Replies = [Collections.Queue]::new()
    ShowActive = $true; WrongHost = $false; WrongExe = $false; Bind = '0.0.0.0'; ChangeOnApproval=$false
}
function Read-WebsiteServer([string]$Uri) {
    switch ($Uri) {
        'http://127.0.0.1:37646/admin/api/state' {
            return @{ server=@{ adminPort=37646; apiPort=37644; version='0.12.0'; serverId=$fixture.Id } }
        }
        'http://127.0.0.1:37646/admin/api/updates' { return @{ enabled=$true; version='0.12.0' } }
        'http://127.0.0.1:37646/admin/api/updates/storage' { return @{ installRoot=$fixture.Root } }
        'http://192.168.3.120:37644/api/v1/workspace/capabilities' {
            return @{ serverId=$(if ($fixture.WrongHost) { 'other' } else { $fixture.Id })
                version='0.12.0'; features=@('websites-v1') }
        }
        default { throw "Unexpected HTTP request $Uri" }
    }
}
function Get-NetTCPConnection($State,$LocalPort,$OwningProcess) {
    if ($LocalPort -eq 37646) { return [pscustomobject]@{ LocalAddress='::'; OwningProcess=4545 } }
    if ($OwningProcess -ne 4545) { throw 'unexpected owner' }
    [pscustomobject]@{ LocalAddress=$fixture.Bind; LocalPort=37644 }
}
function Get-Process($Id) {
    if ($Id -ne 4545) { throw 'wrong process' }
    $path = if ($fixture.WrongExe) { 'D:\other.exe' } else { $fixture.Root + '\current\ResourceManager.Server.exe' }
    return [pscustomobject]@{ Id=4545; Path=$path }
}
function Get-NetIPAddress($AddressFamily,$AddressState,$Type) {
    [pscustomobject]@{ IPAddress='172.20.0.1';PrefixLength=22;InterfaceAlias='virtual' }
    [pscustomobject]@{ IPAddress='192.168.3.120';PrefixLength=24;InterfaceAlias='office' }
    [pscustomobject]@{ IPAddress='198.18.0.1';PrefixLength=24;InterfaceAlias='test' }
}
function Read-Host($Prompt) {
    $answer=$fixture.Replies.Dequeue()
    if ($answer -eq 'Y' -and $fixture.ChangeOnApproval) { $fixture.Root = 'C:\Moved' }
    return $answer
}
function Get-NetFirewallRule($Name,$PolicyStore,$ErrorAction) {
    if ($Name -ne ('ResourceManager.Websites.'+$fixture.Id)) { throw 'unexpected rule name' }
    if ($PolicyStore -eq 'ActiveStore' -and !$fixture.ShowActive) { return }
    if ($fixture.Saved) { return [pscustomobject]$fixture.Saved }
    # Simulate the cmdlet error emitted when no matching rule exists.
    Write-Error -Message 'missing rule' -Category ObjectNotFound -ErrorAction Stop
}
function Get-NetFirewallApplicationFilter($AssociatedNetFirewallRule) { $AssociatedNetFirewallRule }
function Get-NetFirewallPortFilter($AssociatedNetFirewallRule) { $AssociatedNetFirewallRule }
function Get-NetFirewallAddressFilter($AssociatedNetFirewallRule) { $AssociatedNetFirewallRule }
function New-NetFirewallRule($Name,$PolicyStore,$Enabled,$Direction,$Action,$Profile,$Protocol,$LocalPort,
    $LocalAddress,$RemoteAddress,$Program,$EdgeTraversalPolicy,$ErrorAction,$DisplayName,$Group) {
    if ($fixture.Saved) { throw 'duplicate' }
    $fixture.Saved=@{} + $PSBoundParameters
    $fixture.WriteCount++
}
function Set-NetFirewallRule($Name,$PolicyStore,$Enabled,$Direction,$Action,$Profile,$Protocol,$LocalPort,
    $LocalAddress,$RemoteAddress,$Program,$EdgeTraversalPolicy,$ErrorAction) {
    if (!$fixture.Saved -or $Name -ne $fixture.Saved.Name) { throw 'unrelated rule' }
    foreach ($key in $PSBoundParameters.Keys) { $fixture.Saved[$key]=$PSBoundParameters[$key] }
    $fixture.WriteCount++
}
function Remove-NetFirewallRule($Name,$PolicyStore,$ErrorAction) {
    if (!$fixture.Saved -or $Name -ne $fixture.Saved.Name) { throw 'unrelated deletion' }
    $fixture.Saved=$null
    $fixture.WriteCount++
}
function Invoke-Check([string[]]$Replies, [string]$ExpectError) {
    foreach ($answer in $Replies) { $fixture.Replies.Enqueue($answer) }
    $failed = $false
    try { Invoke-WebsiteAccess 37646 6>$null }
    catch { if (!$ExpectError -or $_.Exception.Message -notlike "*$ExpectError*") { throw }; $failed=$true }
    if ($failed -ne [bool]$ExpectError -or $fixture.Replies.Count) { throw "Unexpected dialogue $ExpectError" }
}

$target=Get-WebsiteHost 37646
Confirm-Check ($target.Networks.Count -eq 2 -and $target.Networks[1].Address -eq '192.168.3.120') 'adapter choices exclude proxy'
$fixture.Bind='127.0.0.1'
Invoke-Check @() 'IPv4'
$fixture.Bind='192.168.3.120'
Invoke-WebsiteAccess 37646 -CheckOnly 6>$null
$fixture.WrongExe=$true
Invoke-Check @() '服务进程路径'
$fixture.WrongExe=$false
$fixture.WrongHost=$true
Invoke-Check @() '功能不匹配'
$fixture.WrongHost=$false
$fixture.Bind='0.0.0.0'
Invoke-Check @('')
Invoke-Check @('2','')
$fixture.ChangeOnApproval=$true
Invoke-Check @('2','Y') '确认期间'
$fixture.ChangeOnApproval=$false
$fixture.Root='D:\Managed'
Confirm-Check ($fixture.WriteCount -eq 0) 'check-only, cancellation, wrong process/identity and changed host make no writes'
Invoke-Check @('2','Y')
$r=$fixture.Saved
Confirm-Check ($fixture.WriteCount -eq 1 -and $r.Program -eq 'D:\Managed\current\ResourceManager.Server.exe' -and
    $r.RemoteAddress -eq '192.168.3.0/24' -and $r.LocalAddress -eq $r.RemoteAddress -and
    $r.Direction -eq 'Inbound' -and $r.Action -eq 'Allow' -and $r.LocalPort.Count -eq 1 -and
    $r.LocalPort[0] -eq '37800-37899' -and $r.Protocol -eq 'TCP' -and $r.EdgeTraversalPolicy -eq 'Block') 'one scoped rule'
$r.RemoteAddress='192.168.3.0/255.255.255.0'
Invoke-Check @('','2')
Confirm-Check ($fixture.WriteCount -eq 1) 'idempotent readback with dotted mask'
$fixture.Root='F:\Migrated'
Invoke-Check @('','2','Y')
Confirm-Check ($fixture.WriteCount -eq 2 -and $r.Program -eq 'F:\Migrated\current\ResourceManager.Server.exe') 'update moved path in place'
$r.Group='unrelated'
Invoke-Check @() '同名'
$r.Group='ResourceManager.WebsiteAccess.v1'
$fixture.ShowActive=$false
Invoke-Check @('','2','Y') '活动策略'
Confirm-Check ($fixture.WriteCount -eq 2) 'conflicting rule and inactive policy do not cause duplicates'
$fixture.ShowActive=$true
Invoke-Check @('D')
Confirm-Check ($fixture.WriteCount -eq 3 -and !$fixture.Saved) 'explicit undo removes only managed rule'
