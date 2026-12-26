# Instalador do roblox-studio-presence (Discord Rich Presence do Roblox Studio no Windows).
#
#   irm https://raw.githubusercontent.com/victorcarmo2003/roblox-studio-presence/main/install.ps1 | iex
#
# Com opcoes (sem perguntar):
#   & ([scriptblock]::Create((irm https://raw.githubusercontent.com/victorcarmo2003/roblox-studio-presence/main/install.ps1))) -Autostart
#   ... -NoAutostart      instala sem abrir junto com o Windows
#   ... -Uninstall        remove (mantem a configuracao)
#
# Nao baixa binarios: compila o codigo com o compilador C# que ja vem no Windows (.NET Framework 4).
# SPDX-License-Identifier: LGPL-2.1-or-later
param([switch]$Autostart, [switch]$NoAutostart, [switch]$Uninstall)

$ErrorActionPreference = 'Stop'
$Raw = 'https://raw.githubusercontent.com/victorcarmo2003/roblox-studio-presence/main'
$Dir = Join-Path $HOME '.config\roblox-studio'
$RunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$RunValue = 'RobloxStudioPresence'

function Write-Step($m) { Write-Host "==> $m" -ForegroundColor Cyan }

function Get-UserPath { [Environment]::GetEnvironmentVariable('Path', 'User') }
function Set-UserPath($p) { [Environment]::SetEnvironmentVariable('Path', $p, 'User') }

# O vigia precisa parar antes de trocar o .exe dele
Get-Process roblox-studio-presence -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300

if ($Uninstall) {
    Write-Step 'Removendo'
    Remove-ItemProperty -Path $RunKey -Name $RunValue -ErrorAction SilentlyContinue
    $parts = (Get-UserPath) -split ';' | Where-Object { $_ -and $_.TrimEnd('\') -ne $Dir }
    Set-UserPath ($parts -join ';')
    foreach ($f in 'roblox-studio.exe', 'roblox-studio-presence.exe', 'roblox-studio.cs', 'presence-now.txt',
            'roblox-studio.exe.old', 'roblox-studio-presence.exe.old', 'roblox-studio.cs.old',
            'update-failed.txt', 'update-notified.txt', 'update') {
        Remove-Item (Join-Path $Dir $f) -Recurse -Force -ErrorAction SilentlyContinue
    }
    Write-Host "Removido. A configuracao ficou em $Dir\studio-presence.conf (apague se quiser)."
    return
}

$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { $csc = "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe" }
if (-not (Test-Path $csc)) { throw 'Nao achei o compilador C# do .NET Framework 4 (csc.exe).' }

New-Item -ItemType Directory -Force $Dir | Out-Null
$src = Join-Path $Dir 'roblox-studio.cs'

# Rodando de um clone usa o arquivo local; pelo irm | iex baixa do GitHub
$local = if ($PSScriptRoot) { Join-Path $PSScriptRoot 'src\roblox-studio.cs' }
if ($local -and (Test-Path $local)) {
    Write-Step 'Copiando o codigo'
    Copy-Item $local $src -Force
} else {
    Write-Step 'Baixando o codigo'
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest "$Raw/src/roblox-studio.cs" -OutFile $src -UseBasicParsing
}

Write-Step 'Compilando'
& $csc /nologo /target:exe /r:System.Web.Extensions.dll "/out:$Dir\roblox-studio.exe" $src
if ($LASTEXITCODE) { throw 'Falhou ao compilar roblox-studio.exe' }
& $csc /nologo /target:winexe /define:DAEMON /r:System.Web.Extensions.dll "/out:$Dir\roblox-studio-presence.exe" $src
if ($LASTEXITCODE) { throw 'Falhou ao compilar roblox-studio-presence.exe' }

$parts = (Get-UserPath) -split ';' | Where-Object { $_ }
if (-not ($parts | Where-Object { $_.TrimEnd('\') -eq $Dir })) {
    Write-Step 'Pondo no PATH'
    Set-UserPath ((@($parts) + $Dir) -join ';')
}
if (-not (($env:Path -split ';') -contains $Dir)) { $env:Path += ";$Dir" }

if (-not $Autostart -and -not $NoAutostart) {
    $a = Read-Host 'Abrir junto com o Windows (sem janela)? [S/n]'
    $Autostart = $a -notmatch '^[nN]'
}
& "$Dir\roblox-studio.exe" autostart $(if ($Autostart) { 'on' } else { 'off' })

Write-Step 'Ligando o vigia'
& "$Dir\roblox-studio.exe" start
Write-Host ''
Write-Host 'Pronto. Abra o Roblox Studio ou entre em um jogo e veja seu perfil no Discord.'
Write-Host 'Comandos: roblox-studio --help   (num terminal novo, por causa do PATH)'
