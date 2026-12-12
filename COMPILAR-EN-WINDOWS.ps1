$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
Write-Host 'ITA Dino Manager: compilacion de Beta.exe 2.6.1 (Windows x64 / .NET 10)' -ForegroundColor Cyan
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Error 'No se encontro .NET SDK. Instala el SDK 10 desde https://dotnet.microsoft.com/download/dotnet/10.0'
    exit 1
}
$sdkList = & dotnet --list-sdks
if (-not ($sdkList | Where-Object { $_ -match '^10\.' })) {
    Write-Error 'Falta el SDK .NET 10. Instala .NET SDK 10 y vuelve a ejecutar este script.'
    exit 1
}
Write-Host 'Publicando...'
& dotnet publish (Join-Path $PSScriptRoot 'ArkManager.csproj') -c Release -r win-x64 --self-contained true -o (Join-Path $PSScriptRoot '..\publicacion-beta261-catalogo-20261116')
if ($LASTEXITCODE -ne 0) { Write-Error 'La compilacion fallo. Copia el error y envialo.'; exit $LASTEXITCODE }
$exe = Join-Path $PSScriptRoot '..\publicacion-beta261-catalogo-20261116\Beta.exe'
if (-not (Test-Path -LiteralPath $exe)) { Write-Error 'No se creo Beta.exe.'; exit 1 }
Write-Host "EXITO: $exe" -ForegroundColor Green
Write-Host 'Prueba primero ListPlayers. No uses comandos destructivos en la primera prueba.'




