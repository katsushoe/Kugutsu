# Kugutsu MSI

## Build

For a Chrome-enabled MSI, pass `-p:ChromeExtensionId=$id` with the 32-letter ID of the actual Chrome Web Store item. The MSI registers the native host for this origin only. Omitting the property skips registration. The extension is installed separately. See [Kugutsu Tab Link](../docs/chrome-extension.md).

Build the application payload in Release configuration, then build the x86 MSI from that standard layout:

~~~powershell
dotnet build ..\Kugutsu.slnx -c Release
dotnet build .\Kugutsu.wixproj -p:PayloadRoot=..\artifacts\Release -p:ProductVersion=1.0.5.1
~~~

The build generates bin/installation.json and checks the app, proxy, ConsoleProbe, AloeHost, fixed Aloe dependencies, OCR model files, x86 native libraries, and model license against their versions and SHA-256 values. The MSI project harvests bin, config, and dat into the matching installation folders and creates logs. It leaves out `bin/drivers` and `config/detected-launch-targets.json`, which are generated during installation, so copies left in the build folder are not shipped. A missing or modified fixed OCR asset stops the MSI build.

During installation, Kugutsu detects Windows Terminal, Windows PowerShell, conhost, Firefox, Chrome, and Edge from existing executable paths and writes only found targets to `config/detected-launch-targets.json`. Existing entries in `appsettings.json` take precedence. App Execution Aliases are not treated as installed executables; an undetected target remains unavailable until configured manually.

The setup action downloads drivers only for configured and present browsers: ChromeDriver from the official Chrome for Testing build metadata matching Chrome's major/minor/build, Edge WebDriver from Microsoft's matching three-part build, and geckodriver 0.36.0 for Firefox 115 or later. Downloads require HTTPS through the allowlisted official hosts and are extracted as a single expected executable. EdgeDriver and geckodriver require a valid Authenticode signature from the expected publisher. ChromeDriver may be unsigned only when the official Chrome for Testing metadata and the executable full four-part FileVersion match exactly; its manifest records `signatureValidation=official_https_and_metadata_version`, local SHA-256, and a null signer. Google currently publishes neither a ChromeDriver signature nor an official checksum, so the local hash is audit evidence, not independent origin authentication. `bin/drivers/drivers-manifest.json` records browser/driver versions, source URL, architecture, size, SHA-256, validation method, and signer thumbprint. `BrowserDriverPaths` is generated in the detected settings file while explicit `appsettings.json` entries take precedence. Each download is limited to 3 minutes including the response body, and the whole script to 8 minutes. The script runs at above-normal priority so that a fully loaded PC does not stall the downloads. A failure for one browser does not stop the others: each installed driver is registered immediately, a failed browser's driver is not kept, and the exit code is 1 if any browser failed. Driver setup depends on the network, so its failure (including no supported official driver for a detected browser) does not fail the installation: the custom action result is ignored, and the progress, output, and exit code are written to `logs/webdriver-setup.log`, replacing the previous one. A browser without a driver reports an error when launched; repair or reinstall downloads the drivers again. No detected browser means no driver download.

## .NET runtime prerequisite check

`scripts/Test-DotNetRuntimes.ps1` reads the 32-bit .NET installation registry view and verifies that the corresponding x86 runtime directories exist for `Microsoft.NETCore.App`, `Microsoft.WindowsDesktop.App`, and `Microsoft.AspNetCore.App` 10.0. It returns structured JSON; exit code 0 means all are present, 1 means one or more are missing, and 2 means detection failed. A separately installed x64 runtime cannot satisfy the x86 check. It runs in Windows PowerShell 5.1 and PowerShell 7. The Burn bundle does not call it; Burn detects the runtimes with WiX `DotNetCoreSearch`. The MSI also has a launch condition that rejects missing runtimes when launched directly.

## Bundled setup executable

Build the MSI first, then create the Burn setup executable:

~~~powershell
dotnet build .\installer\KugutsuSetup.wixproj -p:PayloadRoot=..\artifacts\Release -p:RuntimePayloadRoot=..\artifacts\runtime -p:ProductVersion=1.0.5.1
~~~

The build reads Microsoft's .NET 10 LTS release metadata and downloads the latest stable x86 Desktop Runtime and ASP.NET Core Runtime installers. It requires HTTPS metadata and download URLs, verifies each file's SHA-512 against Microsoft's release metadata and its valid Microsoft Authenticode signature, and writes `artifacts/runtime/dotnet-runtimes.json`. Both installers are embedded in `artifacts/installers/Kugutsu.Setup.exe`.

At install time Burn detects x86 .NET 10 Desktop and ASP.NET Core runtimes, installs only missing packages, and runs the MSI after both installers succeed. A failed runtime package is vital and stops the chain before the MSI. Runtime packages are permanent shared prerequisites and are not removed when Kugutsu is uninstalled. The MSI installs into `E:\Kugutsu` by default when invoked through the Burn bundle.

## Install destination

The package defaults to Program Files (x86)\Kugutsu. Override the public INSTALLFOLDER directory property to install at the selected location, including the planned E:\Kugutsu directory:

~~~powershell
msiexec.exe /i ..\artifacts\installers\Kugutsu.msi INSTALLFOLDER=E:\Kugutsu
~~~

## Update and uninstall

`MajorUpgrade` replaces an older Kugutsu version. The old product is removed right after `InstallInitialize`, in the same transaction as the new installation, so a failed upgrade rolls back to the old product files and registration (setup-generated files already removed are regenerated by the next installation). `AllowSameVersionUpgrades` also replaces a rebuilt package of the same version, because each build has a new product code; ICE61 is suppressed in `Kugutsu.wixproj` for this intended behavior. The MSI retains `config/appsettings.json` as a permanent, never-overwritten per-machine settings component, so edits survive repair, upgrades, and uninstall. Windows Credential Manager credentials are also retained. `config/detected-launch-targets.json`, downloaded `bin/drivers`, and temporary `dat/driver-setup` content are installer-generated; the uninstall action removes them during normal removal and upgrades, then setup regenerates them for the new installation. MSI-managed application files and the current user's Run entry are removed by Windows Installer. Generated logs may remain for user inspection. The x86 .NET runtimes are shared prerequisites and are never uninstalled by Kugutsu.

The uninstall cleanup runs from the installed executable before MSI removes its files, uses only the fixed `bin/drivers`, `dat/driver-setup`, and detected-target paths under the installation root, and refuses to traverse reparse-point parents. If the app is in use, Windows Installer may request that it close or schedule locked files for removal after restart.

These commands build the MSI and setup executable only. They do not install or publish them.

## Toolchain

The MSI project uses WiX Toolset SDK 7.0.0. See the [WiX 7 release](https://github.com/wixtoolset/wix/releases/tag/v7.0.0) and its [Open Source Maintenance Fee EULA](https://github.com/wixtoolset/wix/blob/main/OSMFEULA.txt). The build machine must satisfy the applicable tool EULA.
## MCP資格情報

インストール時に、対話的にMSIを起動したWindowsユーザーのCredential Managerへ32バイト乱数由来のBearer tokenを作ります。既存資格情報が有効なら値を変更しません。修復・更新・再インストールでも同じ保存先を使い、アンインストールでは削除しません。SYSTEMアカウントによる無人配布ではSYSTEM用に保存されるため、その方式で一般ユーザー用資格情報を作ることはできません。秘密値はコマンドライン、MSIログ、画面、ファイルへ出力しません。
## ログオン自動起動

MSIはタスクスケジューラへタスク`Kugutsu`を登録します。登録はMSIを実行したユーザーに対して行われ、そのユーザーのWindowsログオン時に、通常権限でトレイアプリを起動します。アンインストールではタスクを削除します。HKCUのRunキーを使う旧版から更新すると、Run値は除去されます。

自動起動を止めるには、管理者として開いたタスクスケジューラで`Kugutsu`を無効にします。更新・修復では無効の状態を引き継ぎます。旧版をWindowsの「スタートアップ アプリ」で無効にしていた場合、その設定は引き継ぎません。[タスク方式の設計と試験](../docs/adr/0014-logon-task.md)を参照してください。

更新・再インストール・修復・削除時は、Windows Installerが使用中のファイルを調べる前に、対象のMCPプロキシをすべて閉じてから本体を終了させます。MCPクライアントを先に閉じる必要はありません。手動の `Kugutsu.exe --shutdown` は従来どおり本体だけを終了します。

プロキシには通常終了を依頼し、依頼を受け取れない旧プロキシ（公開版1.0.3.11以前）は5秒後、依頼に応じないプロキシは15秒後に強制終了します。実行中のMCP要求は中断されます。本体は強制終了しません。1.0.3.3以前の本体は通知領域から終了してください。本体を終了できない場合、対話モードでは終了してから［再試行］を選びます。無人更新ではエラーで中断します。

更新後はインストール先の `bin\Kugutsu.exe` を起動するか次のログオンを待ち、MCPクライアントを再接続してください。

ビルド時はWindowsの.NET Framework 4.x付属のC#コンパイラで終了処理を作成し、MSIに埋め込みます。[終了処理の設計と試験](../docs/adr/0013-msi-shutdown.md)を参照してください。
