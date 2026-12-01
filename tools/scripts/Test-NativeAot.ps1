<#
.SYNOPSIS
Smoke do pacote Native AOT do Altivy Pocket Relay.

.DESCRIPTION
Chamado por tools/scripts/ci/Publish-NativeAot.ps1 depois de gerar o pacote. Extrai
pocket-relay-<rid>.tar.gz e confere o conteúdo (Relay, cliente de hooks, unidade systemd,
exemplo de configuração, definições de container e arquivos legais). Quando o RID é o da máquina, também:
- inicia o Relay em DryRun com chave, banco e socket temporários e espera "Relay iniciado";
- roda pocket-relay-hook com stdin vazio e sem Relay, que deve sair com 0 sem escrever nada.

.PARAMETER Rid
RID do pacote (linux-x64 ou linux-arm64).

.PARAMETER ReleaseDirectory
Pasta com o pacote gerado.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Rid,
    [Parameter(Mandatory)] [string] $ReleaseDirectory,
    [string] $PackageName = 'pocket-relay',
    [int] $StartTimeoutSeconds = 30
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-Executable {
    param([string] $Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Arquivo ausente no pacote: $([IO.Path]::GetFileName($Path))." }
    $mode = [IO.File]::GetUnixFileMode($Path)
    if (($mode -band [IO.UnixFileMode]::UserExecute) -eq 0) { throw "Sem permissão de execução: $([IO.Path]::GetFileName($Path))." }
}

$package = Join-Path $ReleaseDirectory "$PackageName-$Rid.tar.gz"
if (-not (Test-Path -LiteralPath $package -PathType Leaf)) { throw "Pacote ausente: $package." }

$root = Join-Path ([IO.Path]::GetTempPath()) "pocket-relay-smoke/$([Guid]::NewGuid().ToString('N'))"
$extracted = Join-Path $root 'package'
$work = Join-Path $root 'work'
$null = New-Item -ItemType Directory -Force -Path $extracted, $work
[IO.File]::SetUnixFileMode($work, [IO.UnixFileMode]'UserRead, UserWrite, UserExecute')

$relay = $null
try {
    & tar -xzf $package -C $extracted
    if ($LASTEXITCODE -ne 0) { throw "Não foi possível extrair $package." }

    $host_ = Join-Path $extracted 'Altivy.PocketRelay.Host'
    $hook = Join-Path $extracted 'pocket-relay-hook'
    Assert-Executable $host_
    Assert-Executable $hook
    foreach ($file in 'systemd/pocket-relay.service', 'relay.env.example', 'container/Containerfile', 'container/compose.yaml', 'container/compose.podman.yaml', 'container/compose.hooks.yaml', 'container/container.env.example', 'LICENSE', 'THIRD-PARTY-NOTICES.md') {
        if (-not (Test-Path -LiteralPath (Join-Path $extracted $file) -PathType Leaf)) { throw "Arquivo ausente no pacote: $file." }
    }
    $unexpected = @(Get-ChildItem -LiteralPath $extracted -Recurse -File | Where-Object { $_.Extension -in '.pdb', '.dbg', '.xml' })
    if ($unexpected.Count -gt 0) { throw "Arquivos de depuração/documentação no pacote: $($unexpected.Name -join ', ')." }
    Write-Output "Conteúdo do pacote $Rid conferido."

    $machine = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    if ($Rid -ne "linux-$machine") {
        Write-Output "Execução ignorada: pacote $Rid em máquina linux-$machine."
        exit 0
    }

    # Hook sem Relay: nunca atrapalha o terminal.
    $hookSocket = Join-Path $work 'ausente.sock'
    $env:POCKETRELAY_HOOK_SOCKET = $hookSocket
    $hookOutput = '' | & $hook
    $hookExit = $LASTEXITCODE
    Remove-Item Env:POCKETRELAY_HOOK_SOCKET
    if ($hookExit -ne 0) { throw "pocket-relay-hook saiu com $hookExit sem Relay." }
    if ("$hookOutput".Length -gt 0) { throw "pocket-relay-hook escreveu na saída sem Relay: $hookOutput" }
    Write-Output 'pocket-relay-hook sem Relay: saída 0, sem texto.'

    # Relay em DryRun: não fala com Teams nem com agentes.
    $key = Join-Path $work 'correlation.key'
    [IO.File]::WriteAllText($key, [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)))
    [IO.File]::SetUnixFileMode($key, [IO.UnixFileMode]'UserRead, UserWrite')
    $database = Join-Path $work 'data/relay.db'
    $log = Join-Path $work 'relay.log'
    $relay = Start-Process -FilePath $host_ -WorkingDirectory $work -PassThru -RedirectStandardOutput $log -RedirectStandardError (Join-Path $work 'relay.err') -ArgumentList @(
        '--Relay:DryRun=true',
        "--Relay:CorrelationKeyFile=$key",
        '--Relay:Agents:0:Name=claude',
        '--Relay:Agents:0:Type=claude-code',
        "--Relay:Persistence:DatabaseFile=$database",
        "--Relay:Hooks:SocketPath=$(Join-Path $work 'hooks.sock')"
    )

    $deadline = [DateTime]::UtcNow.AddSeconds($StartTimeoutSeconds)
    $started = $false
    while ([DateTime]::UtcNow -lt $deadline -and -not $relay.HasExited) {
        if ((Test-Path -LiteralPath $log) -and (Select-String -LiteralPath $log -Pattern 'Relay iniciado' -Quiet)) { $started = $true; break }
        Start-Sleep -Milliseconds 250
    }
    if (-not $started) {
        $tail = if (Test-Path -LiteralPath $log) { (Get-Content -LiteralPath $log -Tail 20) -join "`n" } else { '' }
        $errors = (Get-Content -LiteralPath (Join-Path $work 'relay.err') -Tail 20 -ErrorAction SilentlyContinue) -join "`n"
        throw "O Relay não iniciou em ${StartTimeoutSeconds}s (saiu: $($relay.HasExited)).`n$tail`n$errors"
    }
    if (-not (Test-Path -LiteralPath $database -PathType Leaf)) { throw 'O Relay iniciou sem criar o banco SQLite.' }
    $databaseMode = [IO.File]::GetUnixFileMode($database)
    if (($databaseMode -band [IO.UnixFileMode]'GroupRead, GroupWrite, OtherRead, OtherWrite') -ne 0) { throw "Banco SQLite com permissão aberta: $databaseMode." }
    Write-Output "Relay $Rid iniciou em DryRun e criou o banco com permissão restrita."
}
finally {
    if ($null -ne $relay -and -not $relay.HasExited) {
        & kill -TERM $relay.Id
        if (-not $relay.WaitForExit(10000)) { $relay.Kill($true) }
    }
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
