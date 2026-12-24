# Builds the plugin, runs its self-check, checks the JavaScript and packs dist\SN2ModManager.opk.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$refs = '-r:System.IO.Compression.dll', '-r:System.IO.Compression.FileSystem.dll', '-r:System.Web.Extensions.dll'
$dist = New-Item -ItemType Directory -Force dist
New-Item -ItemType Directory -Force bin | Out-Null

function Invoke-Step($what, [scriptblock]$step) { & $step; if ($LASTEXITCODE) { throw "$what failed" } }

Invoke-Step 'Plugin build' { & $csc -nologo -platform:x64 -target:library -out:bin\SN2ModPlugin.dll $refs plugin\ModPlugin.cs }
Invoke-Step 'Test build' { & $csc -nologo -platform:x64 -out:dist\Test.exe $refs plugin\ModPlugin.cs plugin\Test.cs }
Invoke-Step 'Plugin self-check' { & .\dist\Test.exe }
if (-not (Test-Path node_modules)) { Invoke-Step 'npm install' { npm install --no-audit --no-fund } }
Invoke-Step 'JavaScript check' { npx tsc -p . }

$menu = '..\Packaged\Mods\ModMenuSN2' # made by packaging the Unreal plugin
if (Test-Path $menu) { Compress-Archive -Force -Path $menu -DestinationPath bin\ModMenuSN2.zip } else { Write-Warning "$menu not found: the app can't add the in-game menu." }
Remove-Item "$dist\*.opk", "$dist\*.zip" -ErrorAction SilentlyContinue
Compress-Archive -Path manifest.json, windows, icons, bin -DestinationPath "$dist\SN2ModManager.zip"
Rename-Item "$dist\SN2ModManager.zip" SN2ModManager.opk
Write-Host "Packed $dist\SN2ModManager.opk"
