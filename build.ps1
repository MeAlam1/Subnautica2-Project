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

if (-not (Select-String -Quiet 'CURSEFORGE_API_KEY = "[^"]+"' windows\config.js)) { Write-Warning 'windows\config.js has no CurseForge API key: Browse and installing will not work.' }
Remove-Item "$dist\*.opk", "$dist\*.zip" -ErrorAction SilentlyContinue
Compress-Archive -Path manifest.json, windows, icons, bin -DestinationPath "$dist\SN2ModManager.zip"
Rename-Item "$dist\SN2ModManager.zip" SN2ModManager.opk
Write-Host "Packed $dist\SN2ModManager.opk"
