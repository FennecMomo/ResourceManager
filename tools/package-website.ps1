#requires -Version 7.2
# Only run against the reviewed, fresh publish output of a trusted website.
param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$EntryPoint,
    [Parameter(Mandatory)][string]$OutputFile
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $PublishDirectory).ProviderPath.TrimEnd('\')
$target = [IO.Path]::GetFullPath($OutputFile)
if ($target.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) -or
    [IO.Path]::GetExtension($target) -ne '.zip' -or (Test-Path -LiteralPath $target)) {
    throw 'Choose a new ZIP path outside the publish directory.'
}
if ($EntryPoint -ne [IO.Path]::GetFileName($EntryPoint) -or $EntryPoint -notmatch '^[\w.-]+\.exe$' -or
    !(Test-Path -LiteralPath (Join-Path $root $EntryPoint) -PathType Leaf)) { throw 'Expected a root-level Windows executable.' }
$items = @(Get-ChildItem -LiteralPath $root -Recurse -Force)
if ($items | Where-Object { $_.LinkType -or $_.Name -match '^(website\.json|website\.sig|\.env.*|\.git|appsettings\.Development\.json)$|\.(key|pem|pfx|dpapi|db|sqlite)$' }) {
    throw 'Remove linked files, private configuration, keys and databases before signing.'
}
$files = @($items | Where-Object { !$_.PSIsContainer } | Sort-Object FullName)
if ($files.Count -gt 8190 -or ($files | Measure-Object Length -Sum).Sum -gt 510MB) { throw 'Published site exceeds package limits.' }
$key = [Security.Cryptography.ECDsa]::Create()
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
$tmp = $target + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
try {
    if ($env:RM_SERVER_SIGNING_KEY) {
        $bytes = [Convert]::FromBase64String($env:RM_SERVER_SIGNING_KEY)
    } else {
        $location = Join-Path $env:LOCALAPPDATA 'ResourceManager.Publisher\release-key.dpapi'
        $bytes = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($location), $null, 'CurrentUser')
    }
    try { $read = 0; $key.ImportPkcs8PrivateKey($bytes, [ref]$read) }
    finally { [Array]::Clear($bytes,0,$bytes.Length) }
    $pinned = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '../ResourceManager.Server/ReleaseKey.pub') -Raw).Trim()
    if ([Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) -cne $pinned) { throw 'Signing identity mismatch.' }
    $zip = [IO.Compression.ZipFile]::Open($tmp, 'Create')
    try {
        $entries = @(foreach ($file in $files) {
            $name = [IO.Path]::GetRelativePath($root,$file.FullName).Replace('\','/')
            $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$file.FullName,$name,'Fastest') | Out-Null
            [ordered]@{path=$name;size=$file.Length;sha256=$hash}
        })
        $manifest = [ordered]@{product='ResourceManager.Website';runtime='win-x64';entryPoint=$EntryPoint;files=$entries}
        $json = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Depth 5 -Compress))
        if ($json.Length -gt 2MB) { throw 'Manifest too large.' }
        $sig = $key.SignData($json,[Security.Cryptography.HashAlgorithmName]::SHA256)
        foreach ($pair in @{'website.json'=$json;'website.sig'=$sig}.GetEnumerator()) {
            $out = $zip.CreateEntry($pair.Key).Open()
            try { $out.Write($pair.Value,0,$pair.Value.Length) } finally { $out.Dispose() }
        }
    } finally { $zip.Dispose() }
    if ((Get-Item -LiteralPath $tmp).Length -gt 256MB) { throw 'ZIP exceeds 256 MiB.' }
    [IO.File]::Move($tmp,$target)
    Get-FileHash -LiteralPath $target -Algorithm SHA256
} finally {
    $key.Dispose()
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp }
}
