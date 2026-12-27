# Builds dist\MasterSCADA-MCP-<version>.zip for handing over: sources, prebuilt add-in DLL, no node_modules.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$version = (Get-Content (Join-Path $root 'package.json') -Raw | ConvertFrom-Json).version
$dll = Join-Path $PSScriptRoot 'bin\Release\net6.0-windows\MasterScadaMcp.dll'
if (!(Test-Path -LiteralPath $dll)) { throw 'Сначала соберите расширение: npm run build:bridge' }

$staging = Join-Path ([IO.Path]::GetTempPath()) ('ms4mcp-pkg-' + [guid]::NewGuid().ToString('N'))
$pkg = Join-Path $staging 'MasterSCADA-MCP'
New-Item -ItemType Directory -Force $pkg, "$pkg\bridge\bin\Release\net6.0-windows", "$pkg\exchange", "$pkg\test" | Out-Null
Copy-Item -Recurse (Join-Path $root 'src') $pkg
Copy-Item -Recurse (Join-Path $root 'docs') $pkg
foreach ($f in 'package.json', 'package-lock.json', 'README.md', 'CHANGELOG.md', 'LICENSE', '.mcp.json', '.gitignore') { Copy-Item (Join-Path $root $f) $pkg }
Get-ChildItem (Join-Path $root 'test') -File -Filter '*.mjs' | Copy-Item -Destination "$pkg\test"
Get-ChildItem $PSScriptRoot -File | Where-Object { $_.Extension -in '.cs', '.csproj', '.ps1' } | Copy-Item -Destination "$pkg\bridge"
Copy-Item $dll "$pkg\bridge\bin\Release\net6.0-windows"
New-Item -ItemType File "$pkg\exchange\.gitkeep" | Out-Null

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
$zip = Join-Path $dist "MasterSCADA-MCP-$version.zip"
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path $pkg -DestinationPath $zip
Remove-Item -Recurse -Force $staging
Get-Item $zip | Select-Object FullName, Length
