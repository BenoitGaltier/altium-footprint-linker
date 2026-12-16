param([string]$Runtime = 'win-x64', [switch]$Australian)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    $env:DOTNET_CLI_HOME = Join-Path $repo '.artifacts/dotnet-home'
    $env:DOTNET_NOLOGO = '1'
    node scripts/vendor.mjs
    if ($LASTEXITCODE -ne 0) { throw 'Run npm ci before publishing' }
    $program = if ($Australian) { 'AustralianComponentImport' } else { 'FootprintLinker' }
    $output = if ($Australian) { Join-Path $repo "dist/australian-$Runtime" } else { Join-Path $repo "dist/$Runtime" }
    $publishOptions = @(if ($Australian) { '-p:AustralianApp=true' })
    $version = ([xml](Get-Content -LiteralPath 'src/FootprintLinker/FootprintLinker.csproj' -Raw)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
    dotnet publish src/FootprintLinker/FootprintLinker.csproj -c Release -r $Runtime --self-contained true -o $output -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false @publishOptions
    if ($LASTEXITCODE -ne 0) { throw 'Portable build failed' }
    $files = @((Join-Path $output "$program.exe"),(Join-Path $output 'THIRD_PARTY_NOTICES.md'))
    if ($Australian) {
        Copy-Item -LiteralPath (Join-Path $repo 'docs/AUSTRALIAN-IMPORT.fr.md') -Destination $output
        $files += (Join-Path $output 'AUSTRALIAN-IMPORT.fr.md')
    } else {
        Copy-Item -LiteralPath (Join-Path $repo 'docs/QUICKSTART.txt') -Destination $output
        Copy-Item -LiteralPath (Join-Path $repo 'examples/footprints.csv') -Destination $output
        $files += (Join-Path $output 'QUICKSTART.txt'),(Join-Path $output 'footprints.csv')
    }
    Copy-Item -LiteralPath (Join-Path $repo 'THIRD_PARTY_NOTICES.md') -Destination $output
    $licenses = Join-Path $output 'licenses'
    New-Item -ItemType Directory -Path $licenses -Force | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $repo 'docs/licenses') -File | Copy-Item -Destination $licenses -Force
    $archive = Join-Path $repo "dist/$program-$version-$Runtime.zip"
    Compress-Archive -LiteralPath ($files + $licenses) -DestinationPath $archive -Force
    $checksum = Get-FileHash -Algorithm SHA256 -LiteralPath $archive
    "$($checksum.Hash.ToLowerInvariant())  $(Split-Path -Leaf $archive)" | Set-Content -Encoding utf8 -LiteralPath "$archive.sha256"
    Write-Output $archive
} finally { Pop-Location }
