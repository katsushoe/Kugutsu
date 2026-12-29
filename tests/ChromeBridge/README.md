# Chrome integration check

Run from the repository root on Windows with PowerShell 7, Node.js, the .NET SDK and the x86 runtime. This test opens two local pages in a dedicated Chrome for Testing profile. It creates a unique temporary HKCU native host registration and removes it on exit. It requires permission to perform these operations. Close any active development bridge first.

~~~powershell
npm install --prefix .local/chrome-check --ignore-scripts --no-audit --no-fund puppeteer-core@26.3.0 @puppeteer/browsers@3.3.3
& ./.local/chrome-check/node_modules/.bin/browsers.cmd install chrome@159.0.8154.112 --path .local/chrome-check/runtime
dotnet build Kugutsu.slnx -c Release
dotnet build tests/ChromeBridge -c Release
& ./tests/ChromeBridge/Run.ps1
~~~

The test uses an isolated console fixture with the product dispatcher, named pipe bridge and native executable. It checks malformed frames, permission checks, two tabs on one origin, inactive operations, individual revocation and reload. It leaves the screenshot and test profile in the ignored test directory. It does not exercise the installed MSI or the MCP transport.
