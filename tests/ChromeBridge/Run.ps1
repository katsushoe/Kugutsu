# Run from the repository root, using only the dedicated Chrome for Testing installation.
$ErrorActionPreference = 'Stop'
$browser = Get-ChildItem .local/chrome-check/runtime -File -Recurse -Filter chrome.exe | Select-Object -First 1
if (!$browser -or $browser.VersionInfo.ProductName -notmatch 'Chrome for Testing') { throw 'Expected Chrome for Testing' }
$test = (New-Item -ItemType Directory -Path ".local/chrome-check/run-$([guid]::NewGuid().ToString('N'))").FullName
$bin = New-Item -ItemType Directory -Path "$test/bin"
Copy-Item tests/ChromeBridge/bin/Release/net10.0-windows/win-x86/* $bin -Recurse
Copy-Item artifacts/Release/bin/Kugutsu.ChromeHost.* $bin
Copy-Item extension/chrome "$test/extension" -Recurse
$name = 'com.akatsukisoft.kugutsu.test' + [guid]::NewGuid().ToString('N')
$worker = "$test/extension/worker.js"
[IO.File]::WriteAllText($worker, [IO.File]::ReadAllText($worker).Replace('com.akatsukisoft.kugutsu',$name))
$key = [Security.Cryptography.RSA]::Create(2048)
try { $public = $key.ExportSubjectPublicKeyInfo() } finally { $key.Dispose() }
$id = -join ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($public)).Substring(0,32).ToCharArray() |
    ForEach-Object { [char](97 + [Convert]::ToInt32([string]$_,16)) })
$manifest = Get-Content "$test/extension/manifest.json" -Raw | ConvertFrom-Json -AsHashtable
$manifest.key = [Convert]::ToBase64String($public)
$manifest | ConvertTo-Json -Depth 10 | Set-Content "$test/extension/manifest.json" -Encoding utf8NoBOM
$hostFile = "$test\bin\kugutsu.chrome.json"
@{name=$name;description='Kugutsu private test';path='Kugutsu.ChromeHost.exe';type='stdio';
    allowed_origins=@("chrome-extension://$id/")} | ConvertTo-Json | Set-Content $hostFile -Encoding utf8NoBOM
$path = "Software\Google\Chrome\NativeMessagingHosts\$name"
$hkcu = [Microsoft.Win32.Registry]::CurrentUser
if ($hkcu.OpenSubKey($path)) { throw 'Test key already exists' }
try {
    $registration = $hkcu.CreateSubKey($path)
    try { $registration.SetValue('', $hostFile) } finally { $registration.Dispose() }
    node tests/ChromeBridge/check.mjs $test $browser.FullName $id
    if ($LASTEXITCODE) { throw 'Browser check failed' }
} finally {
    if (Test-Path "$bin/test.log") {Get-Content "$bin/test.log" -Tail 8}
    $testKey = $hkcu.OpenSubKey($path)
    if ($testKey) {
        try { $owned = $testKey.GetValue('') -eq $hostFile -and $testKey.ValueCount -eq 1 }
        finally { $testKey.Dispose() }
        if ($owned) { $hkcu.DeleteSubKey($path) }
    }
    if ($hkcu.OpenSubKey($path)) { throw 'Test key cleanup failed' }
    Write-Output 'PASS test registry cleanup'
}
