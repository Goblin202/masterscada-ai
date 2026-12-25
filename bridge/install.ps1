# Installs MasterScadaMcp.dll into the MasterSCADA editor's Addins folder (needs admin rights for Program Files).
# The previously installed DLL is kept as MasterScadaMcp.dll.bak-<date> next to it.
param(
    [string]$MasterScadaBin = 'C:\Program Files\MPSSoft\MasterSCADA 4D 1.3\bin'
)
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'bin\Release\net6.0-windows\MasterScadaMcp.dll'
if (!(Test-Path -LiteralPath $source)) { throw 'Сначала соберите расширение: npm run build:bridge' }
if (!(Test-Path -LiteralPath (Join-Path $MasterScadaBin 'ms4d.exe'))) { throw "Не найден ms4d.exe в $MasterScadaBin" }
if (Get-Process ms4d -ErrorAction SilentlyContinue) { throw 'Закройте редактор MasterSCADA перед установкой.' }
$destination = Join-Path $MasterScadaBin 'Addins'
New-Item -ItemType Directory -Path $destination -Force | Out-Null
$target = Join-Path $destination 'MasterScadaMcp.dll'
if (Test-Path -LiteralPath $target) {
    Copy-Item -LiteralPath $target -Destination ($target + '.bak-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
Copy-Item -LiteralPath $source -Destination $target -Force
Write-Output "Установлено: $target"
