# Run after the Release build of Kugutsu and the MSI build, with a local MCP server and credential.
[CmdletBinding()]
param(
    [string]$MsiPath,
    [string]$HelperPath
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..").Path
# Windows PowerShell 5.1 can leave $PSScriptRoot empty in parameter defaults, so set them here.
if (!$MsiPath) { $MsiPath = "$root\artifacts\installers\Kugutsu.msi" }
# The MSI build command in installer/README.md uses the default Debug configuration of the WiX project.
if (!$HelperPath) { $HelperPath = "$root\installer\obj\Debug\ShutdownBeforeUpdate.exe" }
$helper = (Resolve-Path $HelperPath).Path
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase((Resolve-Path $MsiPath).Path, 0)
$view = $database.OpenView('SELECT * FROM InstallExecuteSequence')
$view.Execute()
$sequence = @{}
while ($row = $view.Fetch()) { $sequence[$row.StringData(1)] = $row.IntegerData(3) }
if ($sequence.CostFinalize -ge $sequence.RequestKugutsuShutdown -or
    $sequence.RequestKugutsuShutdown -ge $sequence.InstallValidate) { throw 'Invalid shutdown order' }
$view = $database.OpenView("SELECT * FROM CustomAction WHERE Action='RequestKugutsuShutdown'")
$view.Execute()
$row = $view.Fetch()
if ($row.IntegerData(2) -ne 2 -or $row.StringData(3) -ne 'ShutdownHelper') {
    throw 'Expected synchronous, checked embedded EXE action'
}
if ($row.StringData(4) -ne '"[BINDIR]Kugutsu.exe" "[KUGUTSU_PREVIOUS_BIN]Kugutsu.exe" [UILevel] "[KUGUTSU_SHUTDOWN_PROMPT]"') {
    throw 'MSI must append the filename to both directory properties before closing quotes'
}

function Invoke-ShutdownCheck([string]$Target, [string]$Previous, [int]$Expected) {
    $arguments = '"{0}\Kugutsu.exe" "{1}" 2 ""' -f $Target, $Previous
    $child = Start-Process $helper -WindowStyle Hidden -ArgumentList $arguments -PassThru
    if (!$child.WaitForExit(65000) -or $child.ExitCode -ne $Expected) {
        throw "Expected helper exit code $Expected, got $($child.ExitCode)"
    }
}

$work = New-Item -ItemType Directory "$root\artifacts\shutdown-$([guid]::NewGuid().ToString('N'))"
$children = @()
try {
    $bin = (New-Item -ItemType Directory "$work\bin").FullName
    New-Item -ItemType Directory "$work\config", "$work\logs", "$work\dat", "$work\legacy" | Out-Null
    Copy-Item "$root\artifacts\Release\bin\*" $bin -Recurse
    Copy-Item "$root\config\appsettings.json" "$work\config"
    Invoke-ShutdownCheck $bin '' 0
    foreach ($i in 1..2) {
        $info = [Diagnostics.ProcessStartInfo]::new("$bin\Kugutsu.McpProxy.exe")
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardInput = $true
        $info.RedirectStandardOutput = $true
        $process = [Diagnostics.Process]::Start($info)
        $children += $process
        $process.StandardInput.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"ShutdownTest","version":"1"}}}')
        $reply = $process.StandardOutput.ReadLineAsync()
        if (!$reply.Wait(15000) -or !($reply.Result | ConvertFrom-Json).result.serverInfo) {
            throw 'Proxy initialization failed'
        }
    }
    Invoke-ShutdownCheck "$work\other" '' 0
    if ($children.HasExited -contains $true) { throw 'Unrelated proxy exited' }
    Invoke-ShutdownCheck "$work\other" "$bin\Kugutsu.exe" 0
    foreach ($child in $children) {
        if (!$child.HasExited -or $child.ExitCode -ne 0) { throw 'Proxy failed to exit normally' }
    }

    # Simulate a legacy relay without a shutdown listener. It exits only on stdin EOF.
    'class Legacy { static void Main() { System.Console.ReadLine(); } }' |
        Set-Content "$work\legacy\Legacy.cs" -Encoding ASCII
    & "$env:SystemRoot\Microsoft.NET\Framework\v4.0.30319\csc.exe" /nologo /platform:x86 "/out:$work\legacy\Kugutsu.McpProxy.exe" "$work\legacy\Legacy.cs"
    if ($LASTEXITCODE) { throw 'Failed to compile legacy fixture' }
    $info.FileName = "$work\legacy\Kugutsu.McpProxy.exe"
    $legacy = [Diagnostics.Process]::Start($info)
    $children += $legacy
    Invoke-ShutdownCheck "$work\other" '' 0
    if ($legacy.HasExited) { throw 'Unrelated legacy relay was terminated' }
    Invoke-ShutdownCheck "$work\legacy" '' 0
    if (!$legacy.WaitForExit(1000)) { throw 'Legacy relay was not closed' }
    # Use an isolated app event so this test cannot stop the user's running tray app.
    $source = Get-Content "$root\src\Shared\ShutdownSignals.cs" -Raw
    $source.Replace('Kugutsu-Shutdown-', "Kugutsu-$($work.Name)-") |
        Set-Content "$work\Signals.cs" -Encoding UTF8
    $compiler = "$env:SystemRoot\Microsoft.NET\Framework\v4.0.30319\csc.exe"
    $helper = "$work\TestShutdown.exe"
    & $compiler /nologo /target:winexe /platform:x86 "/out:$helper" "$root\installer\ShutdownBeforeUpdate.cs" "$work\Signals.cs"
    if ($LASTEXITCODE) { throw 'Failed to compile isolated helper' }
    @'
using System;
using System.Threading;
using Kugutsu.Hosting;
class TrayFixture {
    static int Main() {
        using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, ShutdownSignals.AppName())) {
            Console.WriteLine("ready");
            if (!signal.WaitOne(10000)) { return 1; }
            Thread.Sleep(500);
            return 0;
        }
    }
}
'@ | Set-Content "$work\Tray.cs" -Encoding ASCII
    & $compiler /nologo /platform:x86 "/out:$work\Kugutsu.exe" "$work\Tray.cs" "$work\Signals.cs"
    if ($LASTEXITCODE) { throw 'Failed to compile tray fixture' }
    $info.FileName = "$work\Kugutsu.exe"
    $tray = [Diagnostics.Process]::Start($info)
    $children += $tray
    $ready = $tray.StandardOutput.ReadLineAsync()
    if (!$ready.Wait(5000) -or $ready.Result -ne 'ready') { throw 'Tray fixture unavailable' }
    Invoke-ShutdownCheck $work.FullName '' 0
    if (!$tray.HasExited -or $tray.ExitCode -ne 0) { throw 'Helper did not wait for app shutdown' }

    # An app without a shutdown listener must be left running, unlike a relay.
    Copy-Item "$work\legacy\Kugutsu.McpProxy.exe" "$work\legacy\Kugutsu.exe"
    $info.FileName = "$work\legacy\Kugutsu.exe"
    $legacyApp = [Diagnostics.Process]::Start($info)
    $children += $legacyApp
    Invoke-ShutdownCheck "$work\legacy" '' 3
    if ($legacyApp.HasExited) { throw 'Legacy app was terminated' }
    'Passed: MSI sequencing and action type, idle, path isolation, two relays, legacy relay closed, app exit wait, legacy app refusal.'
}
finally {
    foreach ($child in $children) {
        if (!$child.HasExited) { $child.StandardInput.Close(); [void]$child.WaitForExit(5000) }
        $child.Dispose()
    }
    if ($work.Parent.FullName -eq "$root\artifacts" -and $work.Name -match '^shutdown-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $work.FullName -Recurse -Force
    }
}
