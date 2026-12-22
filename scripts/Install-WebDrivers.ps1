[CmdletBinding()]
param([Parameter(Mandatory)][string]$InstallationRoot)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
# 出力はKugutsu.exeが取り込んでlogs/webdriver-setup.logへ残すため、文字化けしないUTF-8で書く。
try { [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false) } catch { }
# 起動からここまでの時間は、Kugutsu.exeの記録する開始時刻との差で分かる。
Write-Host 'script started'
$root = [IO.Path]::GetFullPath($InstallationRoot)
$config = Join-Path $root 'config\detected-launch-targets.json'
$driversRoot = Join-Path $root 'bin\drivers'
$workRoot = Join-Path $root 'dat\driver-setup'
$manifestPath = Join-Path $driversRoot 'drivers-manifest.json'
$utf8 = [Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName System.Net.Http
Add-Type -AssemblyName System.IO.Compression
$handler = [Net.Http.HttpClientHandler]::new()
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromMinutes(3)
Write-Host 'http client ready'
# HttpClient.Timeoutはヘッダー受信までしか効かないため、本文の読み込みにも同じ期限を設ける。
$downloadTimeout = [TimeSpan]::FromMinutes(3)
$allowedHosts = @('googlechromelabs.github.io','storage.googleapis.com','github.com','release-assets.githubusercontent.com','msedgedriver.azureedge.net','msedgedriver.microsoft.com')

function Write-Step([string]$message) {
    Write-Host $message
}

function Wait-Download($task, [datetime]$deadline) {
    $remaining = $deadline - [DateTime]::UtcNow
    if ($remaining -le [TimeSpan]::Zero -or -not $task.Wait($remaining)) { throw 'Official WebDriver download timed out.' }
    return $task.Result
}

function Get-OfficialResponse([string]$uri, [int64]$limit) {
    Write-Step ('GET ' + $uri)
    $response = $client.GetAsync($uri, [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
    if (-not $response.IsSuccessStatusCode -or $response.RequestMessage.RequestUri.Scheme -ne 'https' -or
        $response.RequestMessage.RequestUri.Host -notin $allowedHosts) { $response.Dispose(); throw ('Official WebDriver response URI or status is invalid: status=' + $response.StatusCode + '; scheme=' + $response.RequestMessage.RequestUri.Scheme + '; host=' + $response.RequestMessage.RequestUri.Host) }
    if ($response.Content.Headers.ContentLength -gt $limit) { $response.Dispose(); throw 'Official WebDriver response exceeds its size limit.' }
    return $response
}

function Get-Sha256([string]$path) {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($path)
    try { return [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-', '') }
    finally { $stream.Dispose(); $algorithm.Dispose() }
}

function Get-Json([string]$uri) {
    $deadline = [DateTime]::UtcNow + $downloadTimeout
    $response = Get-OfficialResponse $uri 20000000
    try { return (ConvertFrom-Json (Wait-Download $response.Content.ReadAsStringAsync() $deadline)) }
    finally { $response.Dispose() }
}

function Save-OfficialDriver([string]$browser, [string]$version, [string]$driverVersion, [string]$uri, [string]$entryName, [string]$destination) {
    $archive = Join-Path $workRoot ($browser + '.zip')
    $deadline = [DateTime]::UtcNow + $downloadTimeout
    $response = Get-OfficialResponse $uri 150000000
    try {
        $sourceStream = Wait-Download $response.Content.ReadAsStreamAsync() $deadline
        $output = [IO.File]::Open($archive, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            # PowerShellで小さな読み込みを繰り返すと遅いため、コピーは.NETに任せて期限とサイズ上限を監視する。
            $copy = $sourceStream.CopyToAsync($output, 81920)
            while (-not $copy.Wait(500)) {
                if ($output.Length -gt 150000000) { throw 'WebDriver archive exceeds its size limit.' }
                if ([DateTime]::UtcNow -ge $deadline) { throw 'Official WebDriver download timed out.' }
            }
            $null = $copy.GetAwaiter().GetResult()
            if ($output.Length -gt 150000000) { throw 'WebDriver archive exceeds its size limit.' }
        }
        finally { $sourceStream.Dispose(); $output.Dispose() }
    }
    finally { $response.Dispose() }
    Write-Step ($browser + ' driver downloaded')
    $archiveInfo = Get-Item -LiteralPath $archive
    if ($archiveInfo.Length -lt 1 -or $archiveInfo.Length -gt 150000000) { throw 'WebDriver archive size is invalid.' }
    $archiveStream = [IO.File]::OpenRead($archive)
    $zip = [IO.Compression.ZipArchive]::new($archiveStream, [IO.Compression.ZipArchiveMode]::Read)
    try {
        $entry = @($zip.Entries | Where-Object { $_.FullName -eq $entryName })
        if ($entry.Count -ne 1 -or $entry[0].Length -gt 100000000) { throw 'Expected executable is missing from WebDriver archive.' }
        $input = $entry[0].Open()
        $output = [IO.File]::Open($destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $input.CopyTo($output) }
        finally { $input.Dispose(); $output.Dispose() }
    }
    finally { $zip.Dispose(); $archiveStream.Dispose(); Remove-Item -LiteralPath $archive -Force -ErrorAction SilentlyContinue }
    # 展開と署名確認のどちらに時間がかかったかを、記録の時刻差で分けるため。
    Write-Step ($browser + ' driver extracted')
    $signature = Get-AuthenticodeSignature -LiteralPath $destination
    Write-Step ($browser + ' driver signature ' + $signature.Status)
    $publisher = @{chrome='Google LLC';edge='Microsoft Corporation';firefox='Mozilla Corporation'}[$browser]
    $signatureValidation = 'authenticode'
    $signerThumbprint = $null
    $publisherValid = $signature.Status -eq [Management.Automation.SignatureStatus]::Valid -and
        $null -ne $signature.SignerCertificate -and $signature.SignerCertificate.Subject -like "*CN=$publisher*"
    if ($browser -eq 'chrome' -and $signature.Status -eq [Management.Automation.SignatureStatus]::NotSigned) {
        $fileVersionText = [Diagnostics.FileVersionInfo]::GetVersionInfo($destination).FileVersion
        $fileVersionNormalized = $fileVersionText -replace '[^0-9.].*$', ''
        if ($driverVersion -notmatch '^\d+\.\d+\.\d+\.\d+$' -or
            [version]$fileVersionNormalized -ne [version]$driverVersion) {
            Remove-Item -LiteralPath $destination -Force
            throw 'ChromeDriver metadata and executable file version do not match.'
        }
        $signatureValidation = 'official_https_and_metadata_version'
    } elseif ($publisherValid) {
        $signerThumbprint = $signature.SignerCertificate.Thumbprint
    } else {
        Remove-Item -LiteralPath $destination -Force
        throw 'WebDriver Authenticode publisher is invalid.'
    }
    return [pscustomobject]@{ browser=$browser; browserVersion=$version; driverVersion=$driverVersion; source=$uri; path=$destination; size=(Get-Item $destination).Length; sha256=(Get-Sha256 $destination); signatureValidation=$signatureValidation; signer=$signerThumbprint }
}

# 全体の打ち切りで途中終了しても取得済みの分を使えるよう、1つ導入するたびに保存する。
function Save-Results {
    $detected | Add-Member -NotePropertyName BrowserDriverPaths -NotePropertyValue $browserPaths -Force
    $temporary = $config + '.tmp'
    [IO.File]::WriteAllText($temporary, ($detected | ConvertTo-Json -Depth 8), $utf8)
    Move-Item -LiteralPath $temporary -Destination $config -Force
    [IO.File]::WriteAllText($manifestPath, (@{schemaVersion=1;architecture=$platform;drivers=$records.ToArray()} | ConvertTo-Json -Depth 8), $utf8)
}

if (-not (Test-Path -LiteralPath $config -PathType Leaf)) { throw 'Detected launch target settings are missing.' }
$detected = Get-Content -LiteralPath $config -Raw | ConvertFrom-Json
$appSettings = Get-Content -LiteralPath (Join-Path $root 'config\appsettings.json') -Raw | ConvertFrom-Json
$launchTargets = @($appSettings.Kugutsu.AllowedLaunchTargets) + @($detected.AllowedLaunchTargets)
$browserMappings = @{}
foreach ($name in $detected.BrowserLaunchTargets.PSObject.Properties.Name) { $browserMappings[$name] = $detected.BrowserLaunchTargets.$name }
foreach ($name in $appSettings.Kugutsu.BrowserLaunchTargets.PSObject.Properties.Name) { $browserMappings[$name] = $appSettings.Kugutsu.BrowserLaunchTargets.$name }
$browserPaths = @{}
$records = [Collections.Generic.List[object]]::new()
$failed = [Collections.Generic.List[string]]::new()
$platform = if ([Environment]::Is64BitOperatingSystem) { 'win64' } else { 'win32' }
Write-Step 'settings loaded'
# 前回の打ち切りで残ったZIPがあると、新規作成に失敗するため先に消す。
if (Test-Path -LiteralPath $workRoot) { Remove-Item -LiteralPath $workRoot -Recurse -Force }
New-Item -ItemType Directory -Path $driversRoot,$workRoot -Force | Out-Null
try {
    foreach ($browser in @('chrome','edge','firefox')) {
        $id = $browserMappings[$browser]
        if (-not $id) { continue }
        $target = $launchTargets | Where-Object { $_.Id -eq $id } | Select-Object -First 1
        if (-not $target -or -not (Test-Path -LiteralPath $target.ExecutablePath -PathType Leaf)) { continue }
        Write-Step ($browser + ' browser found')
        $destination = $null
        $record = $null
        try {
            $browserVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($target.ExecutablePath).FileVersion
            $version = [version]($browserVersion -replace '[^0-9.].*$','')
            $destinationDirectory = Join-Path $driversRoot $browser
            New-Item -ItemType Directory -Path $destinationDirectory -Force | Out-Null
            $destination = Join-Path $destinationDirectory (@{chrome='chromedriver.exe';edge='msedgedriver.exe';firefox='geckodriver.exe'}[$browser])
            if (Test-Path -LiteralPath $destination) { Remove-Item -LiteralPath $destination -Force }
            switch ($browser) {
                'chrome' {
                    # ダウンロード先を含む版一覧は4MBを超え、Windows PowerShell 5.1では解析に数十秒かかる環境がある。
                    # 版だけの一覧（約130KB）から版を選び、ダウンロード先は公式の固定形式で組み立てる。
                    $metadata = Get-Json 'https://googlechromelabs.github.io/chrome-for-testing/latest-patch-versions-per-build.json'
                    $build = "$($version.Major).$($version.Minor).$($version.Build)"
                    $release = $metadata.builds.$build
                    if (-not $release -or $release.version -notmatch '^\d+\.\d+\.\d+\.\d+$' -or $release.version -notlike "$build.*") { throw "No official ChromeDriver matches Chrome build $build for $platform." }
                    $uri = "https://storage.googleapis.com/chrome-for-testing-public/$($release.version)/$platform/chromedriver-$platform.zip"
                    $record = Save-OfficialDriver $browser $version.ToString() $release.version $uri "chromedriver-$platform/chromedriver.exe" $destination
                    $record.driverVersion = $release.version
                }
                'edge' {
                    if ($version.Major -lt 79) { throw 'Installed Edge is older than the supported Chromium release.' }
                    $edgeArch = if ($platform -eq 'win64') { 'win64' } else { 'win32' }
                    $build = "$($version.Major).$($version.Minor).$($version.Build)"
                    $latest = Get-OfficialResponse "https://msedgedriver.microsoft.com/LATEST_RELEASE_$($version.Major)_WINDOWS" 100
                    try { $driverVersion = (Wait-Download $latest.Content.ReadAsStringAsync() ([DateTime]::UtcNow + $downloadTimeout)).Trim() }
                    finally { $latest.Dispose() }
                    if ($driverVersion -notmatch '^\d+\.\d+\.\d+\.\d+$' -or $driverVersion -notlike "$build.*") { throw 'Official Edge WebDriver does not match the installed browser build.' }
                    $uri = "https://msedgedriver.microsoft.com/$driverVersion/edgedriver_$edgeArch.zip"
                    $record = Save-OfficialDriver $browser $version.ToString() $driverVersion $uri 'msedgedriver.exe' $destination
                    $record.driverVersion = $driverVersion
                }
                'firefox' {
                    if ($version.Major -lt 115) { throw 'Installed Firefox is older than the supported release.' }
                    $driverVersion = '0.36.0'
                    $zipName = "geckodriver-v$driverVersion-$platform.zip"
                    $uri = "https://github.com/mozilla/geckodriver/releases/download/v$driverVersion/$zipName"
                    $record = Save-OfficialDriver $browser $version.ToString() $driverVersion $uri 'geckodriver.exe' $destination
                    $record.driverVersion = $driverVersion
                }
            }
            Write-Step ($browser + ' driver installed')
            $browserPaths[$browser] = $destination
            $records.Add($record)
            Save-Results
        }
        catch {
            # 1つのブラウザの失敗で残りを取りやめない。検証を終えていないドライバーは残さない。
            $failed.Add($browser)
            [Console]::Error.WriteLine($browser + ' driver failed: ' + $_.Exception.Message + ' (line ' + $_.InvocationInfo.ScriptLineNumber + ')')
            $browserPaths.Remove($browser)
            $null = $records.Remove($record)
            # 使用中で消せない場合も、記録だけ残して次のブラウザへ進む。
            if ($destination -and (Test-Path -LiteralPath $destination)) { Remove-Item -LiteralPath $destination -Force -ErrorAction Continue }
        }
    }
}
finally {
    Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
}
if ($failed.Count -gt 0) { exit 1 }
