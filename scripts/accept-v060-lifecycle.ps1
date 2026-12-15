[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Workspace,

    [string] $DeskA = 'flyt-v060-a',

    [string] $DeskB = 'flyt-v060-b',

    [switch] $Cleanup
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $IsWindows) {
    throw 'Flyt v0.6 lifecycle acceptance must run on the target Windows host.'
}

$Workspace = (Resolve-Path -LiteralPath $Workspace).Path

function Invoke-Flyt {
    param([Parameter(ValueFromRemainingArguments)][string[]] $Arguments)

    & flyt @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "flyt $($Arguments -join ' ') exited with $LASTEXITCODE."
    }
}

function Get-RegisteredDeskNames {
    $json = (& flyt desk list --json | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) {
        throw 'flyt desk list --json failed.'
    }

    return @(($json | ConvertFrom-Json).registered | ForEach-Object sessionName)
}

Write-Host 'Flyt v0.6 Desk lifecycle acceptance' -ForegroundColor Cyan
Invoke-Flyt version

$existing = Get-RegisteredDeskNames
foreach ($name in @($DeskA, $DeskB)) {
    if ($name -in $existing) {
        throw "Acceptance Desk '$name' already exists. Delete it explicitly or choose another name."
    }
}

Invoke-Flyt desk new --name $DeskA --path $Workspace --sessions 'shell:ops'
Invoke-Flyt desk new --name $DeskB --path $Workspace --sessions 'shell:ops'

$before = @(Get-RegisteredDeskNames)
Invoke-Flyt desk status --json | Out-Null
$afterStatus = @(Get-RegisteredDeskNames)
if (($before -join "`n") -ne ($afterStatus -join "`n")) {
    throw 'desk status changed Desk ordering. Recency must be read-only.'
}

Invoke-Flyt desk open --name $DeskA --window --allow-small-terminal
Invoke-Flyt desk open --name $DeskB --window --allow-small-terminal

$confirmation = Read-Host "Confirm both Windows Terminal windows are interactive, then type PASS"
if ($confirmation -ne 'PASS') {
    throw 'Separate-window acceptance was not confirmed.'
}

Write-Host "Inside Desk '$DeskB', run: flyt desk switch --name $DeskA" -ForegroundColor Yellow
$confirmation = Read-Host "Confirm the client switched to '$DeskA' without nesting, then type PASS"
if ($confirmation -ne 'PASS') {
    throw 'switch-client acceptance was not confirmed.'
}

Invoke-Flyt desk stop --name $DeskB
Invoke-Flyt desk stop --name $DeskB
Invoke-Flyt desk reopen --name $DeskB
Invoke-Flyt desk delete --name $DeskB --stop --yes

if ($DeskB -in (Get-RegisteredDeskNames)) {
    throw "Desk '$DeskB' remained registered after deletion."
}

Invoke-Flyt desk new --name $DeskB --path $Workspace --sessions 'shell:ops'
Invoke-Flyt desk open --name $DeskB --no-attach --allow-small-terminal

if ($Cleanup) {
    Invoke-Flyt desk delete --name $DeskA --stop --yes
    Invoke-Flyt desk delete --name $DeskB --stop --yes
}

Write-Host 'PASS: Flyt v0.6 Desk lifecycle acceptance completed.' -ForegroundColor Green
