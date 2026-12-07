# Zeno.Service - publica o sidecar e copia os binarios para o app Tauri.
#
#   powershell -ExecutionPolicy Bypass -File service\publish.ps1 [-SkipTests]
#
# 1. Garante service\tools\PresentMon.exe (baixa a release oficial mais recente de GameTechDev/PresentMon se faltar).
# 2. Roda os testes (xUnit) e o publish self-contained single-file win-x64.
# 3. Copia para app\src-tauri\binaries\zeno-service-x86_64-pc-windows-msvc.exe e app\src-tauri\resources\PresentMon.exe.

param(
    [switch]$SkipTests,
    [switch]$UpdatePresentMon
)

$ErrorActionPreference = 'Stop'
$serviceDir = $PSScriptRoot
$rootDir = Split-Path $serviceDir -Parent
$toolsDir = Join-Path $serviceDir 'tools'
$presentMon = Join-Path $toolsDir 'PresentMon.exe'
$publishDir = Join-Path $serviceDir 'publish'
$binDir = Join-Path $rootDir 'app\src-tauri\binaries'
$resDir = Join-Path $rootDir 'app\src-tauri\resources'

function Find-Dotnet {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $default = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    if (Test-Path $default) { return $default }
    throw 'dotnet SDK nao encontrado. Instale o .NET 8 SDK (winget install Microsoft.DotNet.SDK.8).'
}

function Get-PresentMon {
    New-Item -ItemType Directory -Force -Path $toolsDir | Out-Null
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $headers = @{ 'User-Agent' = 'zeno-build'; 'Accept' = 'application/vnd.github+json' }
    $release = Invoke-RestMethod -Uri 'https://api.github.com/repos/GameTechDev/PresentMon/releases/latest' -Headers $headers
    # Binario console x64 (ex.: PresentMon-2.6.1-x64.exe); ignora o .msi e os simbolos.
    $asset = $release.assets | Where-Object { $_.name -match '^PresentMon-[\d\.]+-x64\.exe$' } | Select-Object -First 1
    if (-not $asset) { throw "Release $($release.tag_name) do PresentMon sem binario console x64." }
    Write-Host "Baixando $($asset.name) ($($release.tag_name))..."
    $tmp = "$presentMon.download"
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $tmp -Headers $headers -UseBasicParsing
    $sig = Get-AuthenticodeSignature $tmp
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'Intel') {
        Remove-Item $tmp -Force
        throw "Assinatura do PresentMon invalida ($($sig.Status)): $($sig.SignerCertificate.Subject)"
    }
    Move-Item -Force $tmp $presentMon
}

if ($UpdatePresentMon -or -not (Test-Path $presentMon)) {
    Get-PresentMon
}
Write-Host "PresentMon: $presentMon"

$dotnet = Find-Dotnet
Push-Location $serviceDir
try {
    if (-not $SkipTests) {
        & $dotnet test (Join-Path $serviceDir 'Zeno.sln') -c Release -nologo
        if ($LASTEXITCODE -ne 0) { throw 'Testes falharam.' }
    }
    & $dotnet publish (Join-Path $serviceDir 'Zeno.Service\Zeno.Service.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $publishDir -nologo
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish falhou.' }
}
finally {
    Pop-Location
}

New-Item -ItemType Directory -Force -Path $binDir, $resDir | Out-Null
Copy-Item -Force (Join-Path $publishDir 'zeno-service.exe') (Join-Path $binDir 'zeno-service-x86_64-pc-windows-msvc.exe')
Copy-Item -Force $presentMon (Join-Path $resDir 'PresentMon.exe')

Write-Host 'Copiado:'
Get-Item (Join-Path $binDir 'zeno-service-x86_64-pc-windows-msvc.exe'), (Join-Path $resDir 'PresentMon.exe') |
    Format-Table Name, Length, LastWriteTime -AutoSize
