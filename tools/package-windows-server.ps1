#requires -Version 7.2
# Signed release archive. Private signing material stays in the publisher's Windows account or CI secret.
param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$OutputFile,
    [string]$WebsiteAccessFile
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
$source = (Resolve-Path -LiteralPath $PublishDirectory).ProviderPath
$exe = Get-Item -LiteralPath (Join-Path $source 'ResourceManager.Server.exe')
$version = ([version]$exe.VersionInfo.FileVersion).ToString(3)
$output = [IO.Path]::GetFullPath($OutputFile)
if ([IO.Path]::GetExtension($output) -ne '.zip') { throw 'OutputFile must be a ZIP file.' }
[IO.Directory]::CreateDirectory((Split-Path $output)) | Out-Null
$key = [Security.Cryptography.ECDsa]::Create()
$tmp = $output + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
$setup = $tmp + '.ps1'
$small = $null
try {
    if ($env:RM_SERVER_SIGNING_KEY) {
        $bytes = [Convert]::FromBase64String($env:RM_SERVER_SIGNING_KEY)
    } else {
        $location = Join-Path $env:LOCALAPPDATA 'ResourceManager.Publisher\release-key.dpapi'
        $bytes = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($location), $null, 'CurrentUser')
    }
    try { $read = 0; $key.ImportPkcs8PrivateKey($bytes, [ref]$read) }
    finally { [Array]::Clear($bytes,0,$bytes.Length) }
    $pinned = (Get-Content -LiteralPath (Join-Path $repo 'ResourceManager.Server/ReleaseKey.pub') -Raw).Trim()
    if ([Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) -cne $pinned) { throw 'Signing key does not match ReleaseKey.pub.' }

    # The signed archive format is also read by older servers. Keep its installer file list unchanged.
    $installer = [IO.File]::ReadAllText((Join-Path $repo 'deploy/server/Install-Server.ps1'))
    $helper = [IO.File]::ReadAllText((Join-Path $repo 'deploy/server/WebsiteAccess.ps1'))
    $include = ". (Join-Path `$PSScriptRoot 'WebsiteAccess.ps1')"
    if (!$installer.Contains($include)) { throw 'Missing website setup entry point.' }
    $repair = [IO.File]::ReadAllText((Join-Path $repo 'deploy/server/LanRepair.ps1'))
    $repairInclude = ". (Join-Path `$PSScriptRoot 'LanRepair.ps1')"
    if (!$installer.Contains($repairInclude)) { throw 'Missing network repair entry point.' }
    $combined = $installer.Replace($include, $helper).Replace($repairInclude, $repair)
    [IO.File]::WriteAllText($setup, $combined, [Text.UTF8Encoding]::new($true))

    $files = [ordered]@{
        'ResourceManager.Server.exe' = $exe.FullName
        'Install-Server.ps1' = $setup
        'Install.cmd' = Join-Path $repo 'deploy/server/Install.cmd'
        'README.md' = Join-Path $repo 'ResourceManager.Server/README.md'
        'DEPLOYMENT.md' = Join-Path $repo 'docs/server-deployment.md'
    }
    foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $source 'wwwroot/admin') -File | Sort-Object Name)) {
        if ($file.Extension -in '.html','.css','.js','.svg','.png') { $files["wwwroot/admin/$($file.Name)"] = $file.FullName }
    }
    $manifest = [ordered]@{ product = 'ResourceManager.Server'; version = $version; runtime = 'win-x64'; files = @() }
    $zip = [IO.Compression.ZipFile]::Open($tmp, 'Create')
    try {
        foreach ($name in $files.Keys) {
            $file = Get-Item -LiteralPath $files[$name]
            $manifest.files += [ordered]@{ path=$name; size=$file.Length; sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$file.FullName,$name,'Fastest') | Out-Null
        }
        $data = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Depth 6 -Compress))
        $signature = $key.SignData($data,[Security.Cryptography.HashAlgorithmName]::SHA256)
        foreach ($item in @{ 'update.json'=$data; 'update.sig'=$signature }.GetEnumerator()) {
            $stream = $zip.CreateEntry($item.Key).Open()
            try { $stream.Write($item.Value,0,$item.Value.Length) } finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
    [IO.File]::Move($tmp,$output,$true)
    [pscustomobject]@{ Version=$version; Archive=$output; SHA256=(Get-FileHash -LiteralPath $output).Hash }
    if ($WebsiteAccessFile) {
        $portable = [IO.Path]::GetFullPath($WebsiteAccessFile)
        if ([IO.Path]::GetExtension($portable) -ne '.zip' -or $portable -eq $output) { throw 'Use a separate ZIP for Website-LAN.' }
        [IO.Directory]::CreateDirectory((Split-Path $portable)) | Out-Null
        $small = $portable + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
        $zip = [IO.Compression.ZipFile]::Open($small, 'Create')
        try {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $repo 'deploy/server/Website-LAN.cmd'), 'Website-LAN.cmd') | Out-Null
            foreach ($name in @('Install.cmd','Install-Server.ps1')) {
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $files[$name], "setup/$name") | Out-Null
            }
        } finally { $zip.Dispose() }
        [IO.File]::Move($small,$portable,$true)
        [pscustomobject]@{ Version=$version; Archive=$portable; SHA256=(Get-FileHash -LiteralPath $portable).Hash }
    }
} finally {
    $key.Dispose()
    if ([IO.File]::Exists($setup)) { [IO.File]::Delete($setup) }
    if ($small -and [IO.File]::Exists($small)) { [IO.File]::Delete($small) }
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp }
}
