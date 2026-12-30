#requires -Version 7.2
param([Parameter(Mandatory)][string[]]$Archives, [Parameter(Mandatory)][string]$OutputFile)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
$key = [Security.Cryptography.ECDsa]::Create()
$setup = [IO.Path]::GetTempFileName()
try {
    $public = [IO.File]::ReadAllText("$repo/ResourceManager.Server/ReleaseKey.pub")
    $read = 0
    $key.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($public), [ref]$read)
    $hashes = foreach ($archive in $Archives) {
        $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $archive).Path)
        try {
            $data = [IO.MemoryStream]::new()
            $zip.GetEntry('update.json').Open().CopyTo($data)
            $sig = [IO.MemoryStream]::new()
            $zip.GetEntry('update.sig').Open().CopyTo($sig)
            if (!$key.VerifyData($data.ToArray(), $sig.ToArray(), [Security.Cryptography.HashAlgorithmName]::SHA256)) {
                throw "Invalid signature: $archive"
            }
            $manifest = [Text.Encoding]::UTF8.GetString($data.ToArray()) | ConvertFrom-Json
            $hash = ($manifest.files | Where-Object path -eq 'ResourceManager.Server.exe').sha256
            if ($manifest.product -ne 'ResourceManager.Server' -or $manifest.runtime -ne 'win-x64' -or
                [version]$manifest.version -lt [version]'0.14.0' -or $hash -isnot [string] -or $hash -notmatch '^[a-f0-9]{64}$') {
                throw "Unsupported server: $archive"
            }
            "'$hash'"
        } finally { $zip.Dispose() }
    }
    $source = Join-Path $repo deploy server
    $script = @(
        'param([int]$AdminPort, [bool]$CheckOnly)'
        '$ErrorActionPreference = "Stop"'
        'Import-Module Microsoft.PowerShell.Utility'
        '$null = Get-Command Get-FileHash,Set-Acl,New-Service,Start-Service'
        [IO.File]::ReadAllText("$source/WebsiteAccess.ps1")
        [IO.File]::ReadAllText("$source/LanRepair.ps1")
        ('Invoke-LanRepairSetup -AdminPort $AdminPort -CheckOnly:$CheckOnly -TrustedHashes @(' + ($hashes -join ',') + ')')
    ) -join [Environment]::NewLine
    [IO.File]::WriteAllText($setup, $script)
    $ps = "$env:windir\Microsoft.NET\assembly\GAC_MSIL\System.Management.Automation\v4.0_3.0.0.0__31bf3856ad364e35\System.Management.Automation.dll"
    $OutputFile = [IO.Path]::GetFullPath($OutputFile)
    & "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /platform:x64 /target:winexe /codepage:65001 /optimize+ "/reference:$ps" "/resource:$setup,Setup" "/out:$OutputFile" (Join-Path $source LanRepairSetup.cs)
    if ($LASTEXITCODE) { throw 'Failed to build standalone installer.' }
    Get-FileHash -LiteralPath $OutputFile
} finally {
    $key.Dispose()
    Remove-Item -LiteralPath $setup
}
