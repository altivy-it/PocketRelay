#!/usr/bin/env pwsh
# Gerenciado pelo Altivy.Groundwork (componente native-aot). Não edite: mudanças vão para o catálogo.

<#
.SYNOPSIS
Publica um projeto .NET Native AOT para um RID e empacota a saída imutável.
.DESCRIPTION
Gera <pacote>-<rid>.zip para Windows ou .tar.gz para Linux/macOS, um SBOM SPDX
por RID e SHA256SUMS. O pacote contém toda a saída de dotnet publish e os arquivos
legais configurados. Linux/macOS e Windows precisam de runners nativos para o RID.
.PARAMETER ProjectPath
Caminho relativo ao repositório para o arquivo .csproj.
.PARAMETER Rid
RID Native AOT: linux-x64, linux-arm64, win-x64, win-arm64, osx-arm64 ou osx-x64.
.PARAMETER Version
Versão SemVer incluída no build e no SBOM.
.PARAMETER PackageName
Nome estável do produto, usado nos nomes dos artefatos.
.PARAMETER Publisher
Organização ou pessoa responsável pelo SBOM.
.PARAMETER NamespaceBaseUri
URI base do namespace SPDX do produto.
.PARAMETER LegalFiles
Arquivos legais relativos ao repositório incluídos na raiz do pacote.
.PARAMETER SmokeScript
Script do projeto chamado com -Rid e -ReleaseDirectory após gerar pacote, SBOM e SHA256SUMS.
.PARAMETER Engine
Engine de container para compilar RIDs Linux: docker ou podman.
.PARAMETER SdkImage
Imagem .NET SDK, fixada por digest, usada pelo toolchain Linux.
.PARAMETER OutputDirectory
Diretório dos artefatos. Padrão: artifacts/native-aot/<rid>.
.PARAMETER ChecksumsOnly
Gera SHA256SUMS para arquivos de pacote e SBOM já existentes.
#>
#Requires -Version 7.0
[CmdletBinding(PositionalBinding = $false)]
param(
    [string] $ProjectPath = '',
    [ValidateSet('linux-x64', 'linux-arm64', 'win-x64', 'win-arm64', 'osx-arm64', 'osx-x64')]
    [string] $Rid = '',
    [ValidatePattern('^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(-[0-9A-Za-z.-]+)?$')]
    [string] $Version = '',
    [ValidatePattern('^[a-z0-9][a-z0-9._-]{0,127}$')]
    [string] $PackageName = '',
    [string] $Publisher = '',
    [string] $NamespaceBaseUri = '',
    [string[]] $LegalFiles = @('LICENSE', 'THIRD-PARTY-NOTICES.md'),
    [string] $SmokeScript = '',
    [ValidateSet('', 'docker', 'podman')]
    [string] $Engine = '',
    [string] $SdkImage = 'lzocateli/dotnet-sdk:10.0.403-noble-v1',
    [string] $OutputDirectory = '',
    [switch] $ChecksumsOnly,
    [Alias('h')][switch] $Help,
    [Parameter(ValueFromRemainingArguments)][string[]] $RemainingArguments
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($Help -or ($RemainingArguments | Where-Object { $_ -in @('--help', '-h', '/?', 'help') })) { Get-Help -Full $PSCommandPath; exit 0 }
if ($RemainingArguments) { [Console]::Error.WriteLine('Argumento desconhecido. Use --help.'); exit 2 }

function Resolve-RepositoryPath {
    param([string] $Path, [string] $Label)

    if ([string]::IsNullOrWhiteSpace($Path) -or [IO.Path]::IsPathRooted($Path)) { throw "$Label deve ser relativo à raiz do repositório." }
    $root = [IO.Path]::GetFullPath((Get-Location).Path)
    $full = [IO.Path]::GetFullPath((Join-Path $root $Path))
    if (-not $full.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal)) { throw "$Label escapa da raiz do repositório." }
    return $full
}

function Write-Checksums {
    param([string] $Directory)

    if (-not (Test-Path -LiteralPath $Directory -PathType Container)) { throw "Diretório de saída ausente: $Directory." }
    $files = @(Get-ChildItem -LiteralPath $Directory -File | Where-Object { $_.Name -match '\.(zip|tar\.gz|spdx\.json)$' -or $_.Name -like 'SHA256SUMS-*' } | Sort-Object Name -CaseSensitive)
    if ($files.Count -eq 0) { throw "Nenhum pacote ou SBOM encontrado em $Directory." }
    $lines = foreach ($file in $files) { '{0}  {1}' -f (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $file.Name }
    [IO.File]::WriteAllText((Join-Path $Directory 'SHA256SUMS'), (($lines -join "`n") + "`n"), [Text.UTF8Encoding]::new($false))
    Write-Output "SHA256SUMS ($($files.Count) arquivos) em $Directory"
}

function ConvertTo-ShellArguments {
    param([string[]] $Arguments)
    return ($Arguments | ForEach-Object { "'" + ($_ -replace "'", "'\''") + "'" }) -join ' '
}

function Invoke-LinuxPublish {
    param([string[]] $Arguments)

    if (-not $Engine) {
        $Engine = @('docker', 'podman') | Where-Object { Get-Command $_ -ErrorAction SilentlyContinue } | Select-Object -First 1
    }
    if (-not $Engine) { throw 'Linux Native AOT exige Docker ou Podman para executar o toolchain containerizado.' }
    if (-not $SdkImage.Contains('@sha256:', [StringComparison]::Ordinal)) { throw 'SdkImage deve ser fixada por digest SHA-256.' }

    $crossImages = @{
        'linux-x64' = @('mcr.microsoft.com/dotnet-buildtools/prereqs:azurelinux-3.0-net10.0-cross-amd64-ecafe28@sha256:a851d98c330f4e5eaa32f694f29bfed82e8047cf90bfb8a5000aa3fbdda47b4a', '/crossrootfs/x64')
        'linux-arm64' = @('mcr.microsoft.com/dotnet-buildtools/prereqs:azurelinux-3.0-net10.0-cross-arm64-ecafe28@sha256:e8ec62a221b9e1a07abb73eb1ddd3b86802fd50a14462142e9b13f2bf9208cd8', '/crossrootfs/arm64')
    }
    $crossImage, $sysRoot = $crossImages[$Rid]
    $toolchainImage = "localhost/groundwork-native-aot:$Rid"
    $toolchainFile = Join-Path $repositoryRoot 'tools/build/linux-cross.Dockerfile'
    $buildContext = Join-Path $repositoryRoot 'tools/build'
    if (-not (Test-Path -LiteralPath $toolchainFile -PathType Leaf)) {
        $toolchainFile = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../build/linux-cross.Dockerfile'))
        $buildContext = Split-Path -Parent $toolchainFile
    }
    if (-not (Test-Path -LiteralPath $toolchainFile -PathType Leaf)) { throw "Dockerfile do toolchain Linux ausente: $toolchainFile." }

    & $Engine build --quiet --file $toolchainFile --build-arg "CROSS_IMAGE=$crossImage" --build-arg "SDK_IMAGE=$SdkImage" --tag $toolchainImage $buildContext | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Falha ao construir toolchain para $Rid (código $LASTEXITCODE)." }

    $volume = "${repositoryRoot}:/workspace"
    if ($Engine -eq 'podman') { $volume += ':Z' }
    $environment = @('--env', 'NUGET_PACKAGES=/workspace/artifacts/.nuget/packages', '--env', 'DOTNET_CLI_TELEMETRY_OPTOUT=1', '--env', 'DOTNET_NOLOGO=1')
    $publishArguments = $Arguments + @("-p:SysRoot=$sysRoot", '-p:LinkerFlavor=lld')
    $script = "status=0; dotnet $(ConvertTo-ShellArguments -Arguments $publishArguments) || status=`$?;"
    if ($Engine -eq 'docker') {
        $hostUid = (& id -u).Trim()
        $hostGid = (& id -g).Trim()
        $script += " chown -R ${hostUid}:${hostGid} /workspace/artifacts;"
    }
    $script += ' exit $status'
    $containerOutput = & $Engine run --rm --user 0:0 --volume $volume --workdir /workspace @environment $toolchainImage sh -c $script 2>&1
    $containerExitCode = $LASTEXITCODE
    $containerOutput | Out-Host
    return $containerExitCode
}

try {
    $repositoryRoot = [IO.Path]::GetFullPath((Get-Location).Path)
    if ([string]::IsNullOrWhiteSpace($OutputDirectory)) { $OutputDirectory = "artifacts/native-aot/$Rid" }
    $OutputDirectory = Resolve-RepositoryPath -Path $OutputDirectory -Label 'OutputDirectory'
    if ($ChecksumsOnly) { Write-Checksums -Directory $OutputDirectory; exit 0 }

    if (-not $Rid) { throw 'Informe -Rid.' }
    if (-not $Version) { throw 'Informe -Version.' }
    if (-not $PackageName) { throw 'Informe -PackageName.' }
    if (-not $Publisher) { throw 'Informe -Publisher.' }
    if (-not [Uri]::TryCreate($NamespaceBaseUri, [UriKind]::Absolute, [ref]([Uri]$null))) { throw 'NamespaceBaseUri deve ser uma URI absoluta.' }
    if ($Rid.StartsWith('win-', [StringComparison]::Ordinal) -and -not $IsWindows) { throw "$Rid exige runner Windows." }
    if ($Rid.StartsWith('osx-', [StringComparison]::Ordinal) -and -not $IsMacOS) { throw "$Rid exige runner macOS." }
    if ($Rid.StartsWith('linux-', [StringComparison]::Ordinal) -and -not $IsLinux) { throw "$Rid exige runner Linux." }

    $projectFile = Resolve-RepositoryPath -Path $ProjectPath -Label 'ProjectPath'
    if (-not (Test-Path -LiteralPath $projectFile -PathType Leaf) -or [IO.Path]::GetExtension($projectFile) -ne '.csproj') { throw "Projeto .csproj ausente ou inválido: $ProjectPath." }
    $smokePath = Resolve-RepositoryPath -Path $SmokeScript -Label 'SmokeScript'
    if (-not (Test-Path -LiteralPath $smokePath -PathType Leaf) -or [IO.Path]::GetExtension($smokePath) -ne '.ps1') { throw "Script de smoke ausente ou inválido: $SmokeScript." }
    $legalPaths = @($LegalFiles | ForEach-Object { Resolve-RepositoryPath -Path $_ -Label 'LegalFiles' })
    foreach ($legalPath in $legalPaths) { if (-not (Test-Path -LiteralPath $legalPath -PathType Leaf)) { throw "Arquivo legal ausente: $legalPath." } }

    $projectXml = [xml](Get-Content -LiteralPath $projectFile -Raw)
    $assemblyNameNode = $projectXml.SelectSingleNode('/Project/PropertyGroup/AssemblyName')
    $assemblyName = if ($null -ne $assemblyNameNode) { [string]$assemblyNameNode.InnerText } else { '' }
    if (-not $assemblyName) { $assemblyName = [IO.Path]::GetFileNameWithoutExtension($projectFile) }
    $binaryName = if ($Rid.StartsWith('win-', [StringComparison]::Ordinal)) { "$assemblyName.exe" } else { $assemblyName }
    $temporaryRoot = Join-Path ([IO.Path]::GetTempPath()) "groundwork-native-aot/$([Guid]::NewGuid().ToString('N'))"
    $publishDirectory = Join-Path $repositoryRoot "artifacts/native-aot/publish/$Rid"
    $stagingDirectory = Join-Path $temporaryRoot "package/$Rid"
    $sbomDirectory = Join-Path $temporaryRoot "sbom/$Rid"
    $sbomTool = Join-Path $temporaryRoot 'tools'
    $null = New-Item -ItemType Directory -Force -Path $OutputDirectory, $publishDirectory, $stagingDirectory, $sbomDirectory, $sbomTool

    try {
        Remove-Item -LiteralPath $publishDirectory -Recurse -Force -ErrorAction SilentlyContinue
        $null = New-Item -ItemType Directory -Force -Path $publishDirectory
        $publishArguments = @('publish', $ProjectPath, '--configuration', 'Release', '--runtime', $Rid, '--output', "artifacts/native-aot/publish/$Rid", '-p:PublishAot=true', "-p:Version=$Version", '-p:ContinuousIntegrationBuild=true')
        $publishExitCode = if ($Rid.StartsWith('linux-', [StringComparison]::Ordinal)) {
            Invoke-LinuxPublish -Arguments $publishArguments
        }
        else {
            & dotnet @publishArguments
            $LASTEXITCODE
        }
        if ($publishExitCode -ne 0) { throw "dotnet publish falhou para $Rid (código $publishExitCode)." }
        $binaryPath = Join-Path $publishDirectory $binaryName
        if (-not (Test-Path -LiteralPath $binaryPath -PathType Leaf)) { throw "Executável Native AOT ausente: $binaryPath." }

        Copy-Item -Path (Join-Path $publishDirectory '*') -Destination $stagingDirectory -Recurse -Force
        foreach ($legalPath in $legalPaths) { Copy-Item -LiteralPath $legalPath -Destination $stagingDirectory -Force }
        if (-not $IsWindows) { & chmod 0755 (Join-Path $stagingDirectory $binaryName); if ($LASTEXITCODE -ne 0) { throw 'Não foi possível marcar o executável como executável.' } }

        $packageExtension = if ($IsWindows) { '.zip' } else { '.tar.gz' }
        $packagePath = Join-Path $OutputDirectory "$PackageName-$Rid$packageExtension"
        if ($IsWindows) {
            Compress-Archive -Path (Join-Path $stagingDirectory '*') -DestinationPath $packagePath -CompressionLevel Optimal -Force
        }
        else {
            $tarVersion = & tar --version 2>&1 | Select-Object -First 1
            $ownership = if ("$tarVersion" -match 'GNU') { @('--owner=0', '--group=0', '--numeric-owner') } else { @('--uid', '0', '--gid', '0') }
            & tar @ownership -czf $packagePath -C $stagingDirectory .
            if ($LASTEXITCODE -ne 0) { throw "tar falhou para $Rid (código $LASTEXITCODE)." }
        }

        & dotnet tool install --tool-path $sbomTool Microsoft.Sbom.DotNetTool --version 4.1.13 --verbosity quiet
        if ($LASTEXITCODE -ne 0) { throw 'Não foi possível instalar Microsoft.Sbom.DotNetTool 4.1.13.' }
        & (Join-Path $sbomTool 'sbom-tool') generate -b $stagingDirectory -bc $publishDirectory -pn $PackageName -pv $Version -ps $Publisher -nsb $NamespaceBaseUri -m $sbomDirectory -D true -V Warning
        if ($LASTEXITCODE -ne 0) { throw "sbom-tool falhou para $Rid (código $LASTEXITCODE)." }
        $sbomManifest = Join-Path $sbomDirectory '_manifest/spdx_2.2/manifest.spdx.json'
        if (-not (Test-Path -LiteralPath $sbomManifest -PathType Leaf)) { throw "SBOM SPDX 2.2 ausente para $Rid." }
        Copy-Item -LiteralPath $sbomManifest -Destination (Join-Path $OutputDirectory "$PackageName-$Rid.spdx.json") -Force
        Write-Checksums -Directory $OutputDirectory
        & $smokePath -Rid $Rid -ReleaseDirectory $OutputDirectory
        if ($LASTEXITCODE -ne 0) { throw "Smoke Native AOT falhou para $Rid (código $LASTEXITCODE)." }
    }
    finally {
        if (Test-Path -LiteralPath $temporaryRoot) { Remove-Item -LiteralPath $temporaryRoot -Recurse -Force }
    }
}
catch {
    Write-Output "::error title=Native AOT::$($_.Exception.Message)"
    exit 1
}
exit 0
