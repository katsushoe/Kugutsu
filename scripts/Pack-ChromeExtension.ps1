[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = Join-Path $root 'extension/chrome'
$manifest = Get-Content "$source/manifest.json" -Raw | ConvertFrom-Json
if ($manifest.manifest_version -ne 3 -or $manifest.version -notmatch '^\d+\.\d+\.\d+$' -or
    $manifest.key -or $manifest.host_permissions -or $manifest.content_scripts -or
    ($manifest.permissions -join ',') -ne 'activeTab,scripting,nativeMessaging') { throw 'Unexpected extension manifest' }
$files = 'manifest.json','worker.js','popup.html','popup.css','popup.js','icon16.png','icon128.png'
foreach ($file in 'popup.js','worker.js') {
    node --check "$source/$file"
    if ($LASTEXITCODE) { throw "Invalid JavaScript in $file" }
}
Add-Type -AssemblyName System.Drawing
foreach ($size in 16,128) {
    $image = [System.Drawing.Image]::FromFile("$source/icon$size.png")
    try { if ($image.Width -ne $size -or $image.Height -ne $size) { throw 'Invalid icon size' } }
    finally { $image.Dispose() }
}
$dir = New-Item -ItemType Directory -Path "$root/artifacts/chrome" -Force
$zip = Join-Path $dir.FullName "Kugutsu-Tab-Link-$($manifest.version).zip"
$temp = "$zip.$([guid]::NewGuid().ToString('N')).tmp"
$archive = [IO.Compression.ZipFile]::Open($temp,'Create')
try {
    foreach ($file in $files) {
        $entry = $archive.CreateEntry($file)
        $entry.LastWriteTime = [DateTimeOffset]::new(2026,1,1,0,0,0,[TimeSpan]::Zero)
        $output = $entry.Open()
        try { $output.Write([IO.File]::ReadAllBytes("$source/$file")) }
        finally { $output.Dispose() }
    }
} finally { $archive.Dispose() }
$check = [IO.Compression.ZipFile]::OpenRead($temp)
try {
    if ($check.Entries.Count -ne $files.Count) { throw 'Unexpected file count' }
    foreach ($file in $files) {
        $stream = $check.GetEntry($file).Open()
        try {
            if ((Get-FileHash -InputStream $stream).Hash -ne (Get-FileHash "$source/$file").Hash) {
                throw "Mismatched $file"
            }
        } finally { $stream.Dispose() }
    }
} finally { $check.Dispose() }
Move-Item -LiteralPath $temp -Destination $zip -Force
Get-FileHash $zip
