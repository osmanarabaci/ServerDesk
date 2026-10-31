# Builds FreeRDP (vcpkg, pinned in vcpkg.json) and the ServerDesk RDP shim with MSVC, then collects
# the DLLs and their licenses into one folder for the Windows package. Runs in CI (windows-latest).
#   pwsh build/windows/build-freerdp.ps1 -Out freerdp-win-x64
param([Parameter(Mandatory)] [string] $Out)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot/../.."
$install = Join-Path $root 'artifacts/vcpkg_installed'

# vcpkg itself at the baseline commit: the runner image's copy can be older than the pin.
$baseline = (Get-Content "$PSScriptRoot/vcpkg.json" -Raw | ConvertFrom-Json).'builtin-baseline'
$vcpkg = Join-Path $root 'artifacts/vcpkg'
if (-not (Test-Path "$vcpkg/.git")) {
  git clone --filter=blob:none --no-checkout https://github.com/microsoft/vcpkg.git $vcpkg
  if ($LASTEXITCODE) { throw "vcpkg clone failed ($LASTEXITCODE)" }
}
git -C $vcpkg -c advice.detachedHead=false checkout --force $baseline
if ($LASTEXITCODE) { throw "vcpkg checkout of $baseline failed ($LASTEXITCODE)" }
& "$vcpkg/bootstrap-vcpkg.bat" -disableMetrics
if ($LASTEXITCODE) { throw "vcpkg bootstrap failed ($LASTEXITCODE)" }

& "$vcpkg/vcpkg.exe" install --triplet x64-windows --x-manifest-root="$PSScriptRoot" --x-install-root="$install"
if ($LASTEXITCODE) { throw "vcpkg install failed ($LASTEXITCODE)" }
$prefix = Join-Path $install 'x64-windows'

function Find-One($dir, $pattern) {
  $hit = Get-ChildItem -Path $dir -Recurse -Filter $pattern | Select-Object -First 1
  if (-not $hit) { Get-ChildItem -Path $dir -Recurse | Select-Object -First 80 FullName | Out-Host; throw "$pattern not found under $dir" }
  return $hit
}
$freerdpInclude = (Find-One "$prefix/include" 'freerdp.h').Directory.Parent.FullName   # …/include/freerdp3
$winprInclude = (Find-One "$prefix/include" 'winpr.h').Directory.Parent.FullName        # …/include/winpr3
$libs = @('freerdp3.lib', 'freerdp-client3.lib', 'winpr3.lib') | ForEach-Object { (Find-One "$prefix/lib" $_).FullName }

$vs = & "${env:ProgramFiles(x86)}/Microsoft Visual Studio/Installer/vswhere.exe" -latest -products * `
  -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
$vcvars = Join-Path $vs 'VC/Auxiliary/Build/vcvars64.bat'
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = Resolve-Path $Out
$source = Join-Path $root 'src/ServerDesk.Infrastructure/Rdp/native/sdfreerdp.c'
# /MD: the shared C runtime of FreeRDP and OpenSSL, so the OPENSSL_MODULES the shim sets is the one
# OpenSSL reads (a static CRT keeps its own copy of the environment).
$compile = "cl /nologo /O2 /W3 /utf-8 /MD /LD /DWIN32_LEAN_AND_MEAN /I`"$freerdpInclude`" /I`"$winprInclude`" `"$source`" " +
  "/Fe:`"$Out/sdfreerdp.dll`" /Fo:`"$Out/`" /link " + (($libs | ForEach-Object { "`"$_`"" }) -join ' ')
cmd /c "call `"$vcvars`" >nul && $compile"
if ($LASTEXITCODE) { throw "shim compile failed ($LASTEXITCODE)" }
Remove-Item "$Out/*.obj", "$Out/*.exp", "$Out/*.lib" -ErrorAction SilentlyContinue

Copy-Item "$prefix/bin/*.dll" $Out
# FreeRDP, OpenSSL and the shim need the Visual C++ runtime; a clean Windows may not have it, so it
# ships next to them (app-local deployment of the redistributable files).
$crt = Get-ChildItem "$vs/VC/Redist/MSVC/*/x64/Microsoft.VC*.CRT" -Directory | Sort-Object FullName -Descending | Select-Object -First 1
if (-not $crt) { throw "Visual C++ redistributable folder not found under $vs" }
Copy-Item "$($crt.FullName)/vcruntime140*.dll" $Out
New-Item -ItemType Directory -Force "$Out/licenses" | Out-Null
Get-ChildItem "$prefix/share" -Directory | ForEach-Object {
  $copyright = Join-Path $_.FullName 'copyright'
  if (Test-Path $copyright) { Copy-Item $copyright "$Out/licenses/$($_.Name).txt" }
}
Set-Content "$Out/licenses/vc-runtime.txt" ("Microsoft Visual C++ Runtime ($($crt.Name)): vcruntime140*.dll, " +
  'redistributable under the Microsoft Visual Studio license terms (Distributable Code).')

# Smoke test: the shim and every DLL it needs load from this folder alone, and its MD4/RC4 self-test
# (NTLM) passes with OpenSSL's legacy provider from here. The runner has its own OpenSSL in
# C:\Program Files\OpenSSL, the very folder this OpenSSL was built to look in, so the test also
# checks where legacy.dll came from.
foreach ($required in 'legacy.dll', 'vcruntime140.dll') {
  if (-not (Test-Path "$Out/$required")) { throw "$required missing in $Out" }
}
$env:PATH = "$Out;$env:SystemRoot\System32"
Add-Type -TypeDefinition @"
using System.Runtime.InteropServices;
public static class SdShim {
  [DllImport(@"$Out\sdfreerdp.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int sd_selftest();
}
"@
if ([SdShim]::sd_selftest() -ne 1) { throw 'shim self-test failed: MD4/RC4 unavailable (OpenSSL legacy provider not found)' }
$loaded = (Get-Process -Id $PID).Modules | Where-Object { $_.ModuleName -in @('legacy.dll', 'libcrypto-3-x64.dll', 'libssl-3-x64.dll', 'freerdp3.dll', 'winpr3.dll') }
$outside = $loaded | Where-Object { -not $_.FileName.StartsWith("$Out", [System.StringComparison]::OrdinalIgnoreCase) }
if ($outside) { throw "loaded from outside ${Out}: $($outside.FileName -join ', ')" }
if (-not ($loaded | Where-Object ModuleName -eq 'legacy.dll')) { throw 'self-test passed without loading legacy.dll' }
Write-Host "FreeRDP shim loads and its self-test passes; $((Get-ChildItem $Out -Filter *.dll).Count) DLLs in $Out"
