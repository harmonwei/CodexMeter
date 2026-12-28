$ErrorActionPreference = 'Stop'
$dotnet = Join-Path $PSScriptRoot '.dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) {
    $dotnet = (Get-Command dotnet.exe -ErrorAction Stop).Source
}
Push-Location $PSScriptRoot
try {
    & $dotnet build .\CodexMeter.slnx -c Release
    if ($LASTEXITCODE) { throw 'Build failed.' }
    & $dotnet run --project .\Tests\CodexMeter.Tests.csproj -c Release --no-build
    if ($LASTEXITCODE) { throw 'Tests failed.' }
    & $dotnet publish .\App\CodexMeter.csproj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None `
        -o .\artifacts\win-x64
    if ($LASTEXITCODE) { throw 'Publish failed.' }
} finally {
    Pop-Location
}
