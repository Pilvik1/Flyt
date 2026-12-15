Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:FlytCompletionSnapshot = $null
$script:FlytCompletionSnapshotAt = [DateTimeOffset]::MinValue
$script:FlytCompletionRegistered = $false

function Get-FlytLaunchSpec {
    $configuredExecutable = if ($env:FLYT_EXE) { $env:FLYT_EXE } else { $env:FLYTV1_EXE }
    if ($configuredExecutable) {
        $resolved = (Resolve-Path -LiteralPath $configuredExecutable).Path
        if ([IO.Path]::GetExtension($resolved) -eq '.dll') {
            return [pscustomobject]@{ FileName = 'dotnet'; Prefix = @($resolved) }
        }

        return [pscustomobject]@{ FileName = $resolved; Prefix = @() }
    }

    $packaged = Join-Path $PSScriptRoot 'tools/flyt.exe'
    if (Test-Path -LiteralPath $packaged) {
        return [pscustomobject]@{ FileName = $packaged; Prefix = @() }
    }

    $command = Get-Command 'flyt' -ErrorAction SilentlyContinue
    if ($command) {
        return [pscustomobject]@{ FileName = $command.Source; Prefix = @() }
    }

    throw 'Flyt executable not found. Set FLYT_EXE to flyt.exe or flyt.dll.'
}

function Get-FlytCompletionSnapshot {
    $now = [DateTimeOffset]::UtcNow
    if ($script:FlytCompletionSnapshot -and
        ($now - $script:FlytCompletionSnapshotAt).TotalSeconds -lt 5) {
        return $script:FlytCompletionSnapshot
    }

    try {
        $launch = Get-FlytLaunchSpec
        $arguments = @($launch.Prefix) + @('desk', 'list', '--json')
        $json = (& $launch.FileName @arguments 2>$null | Out-String).Trim()
        if ($LASTEXITCODE -eq 0 -and $json) {
            $script:FlytCompletionSnapshot = $json | ConvertFrom-Json
            $script:FlytCompletionSnapshotAt = $now
            return $script:FlytCompletionSnapshot
        }
    }
    catch {
        # Completion must fail quietly; a broken tab key is not a diagnostic surface.
    }

    return $null
}

function Get-FlytCompletionCandidates {
    param(
        [Parameter(Mandatory)][string[]] $Tokens,
        [string] $WordToComplete
    )

    $topLevel = @('doctor', 'desk', 'mission', 'help', 'version')
    $deskCommands = @(
        'manage', 'list', 'new', 'configure', 'open', 'switch', 'delete', 'start', 'status', 'watch', 'send', 'queue',
        'recover', 'reopen', 'failures', 'history', 'handoff', 'attach',
        'focus', 'restart-pane', 'logs', 'stop', 'notify', 'template'
    )
    $missionCommands = @(
        'configure', 'create', 'plan', 'list', 'show', 'approve', 'run', 'retry',
        'recover', 'integrate', 'pilot', 'pause', 'resume', 'cancel'
    )
    $helpTopics = @('quickstart', 'desk', 'mission', 'guide')
    $arguments = @($Tokens | Select-Object -Skip 1)
    $prior = @($arguments)
    if ($WordToComplete -and $prior.Count -gt 0) {
        $prior = @($prior | Select-Object -First ($prior.Count - 1))
    }

    $last = if ($prior.Count -gt 0) { [string]$prior[-1] } else { '' }
    $snapshot = $null
    $candidates = switch ($last) {
        '--name' {
            $snapshot = Get-FlytCompletionSnapshot
            @($snapshot.registered | ForEach-Object sessionName)
            break
        }
        '--pane' {
            $snapshot = Get-FlytCompletionSnapshot
            $nameIndex = [Array]::IndexOf($arguments, '--name')
            $deskName = if ($nameIndex -ge 0 -and $nameIndex + 1 -lt $arguments.Count) {
                $arguments[$nameIndex + 1]
            }
            $desk = $snapshot.registered | Where-Object sessionName -eq $deskName | Select-Object -First 1
            if ($desk) { @($desk.panes | ForEach-Object name) } else { @() }
            break
        }
        '--from' {
            $snapshot = Get-FlytCompletionSnapshot
            $nameIndex = [Array]::IndexOf($arguments, '--name')
            $deskName = if ($nameIndex -ge 0 -and $nameIndex + 1 -lt $arguments.Count) {
                $arguments[$nameIndex + 1]
            }
            $desk = $snapshot.registered | Where-Object sessionName -eq $deskName | Select-Object -First 1
            if ($desk) { @($desk.panes | ForEach-Object name) } else { @() }
            break
        }
        '--to' {
            $snapshot = Get-FlytCompletionSnapshot
            $nameIndex = [Array]::IndexOf($arguments, '--name')
            $deskName = if ($nameIndex -ge 0 -and $nameIndex + 1 -lt $arguments.Count) {
                $arguments[$nameIndex + 1]
            }
            $desk = $snapshot.registered | Where-Object sessionName -eq $deskName | Select-Object -First 1
            if ($desk) { @($desk.panes | ForEach-Object name) } else { @() }
            break
        }
        '--template' {
            $templates = @('default')
            $templateDirectories = @((Join-Path (Get-Location) '.flyt'))
            $localData = [Environment]::GetFolderPath('LocalApplicationData')
            if ($localData) {
                $templateDirectories += Join-Path $localData 'Flyt/templates'
                $templateDirectories += Join-Path $localData 'FlytV1/templates'
            }
            foreach ($directory in $templateDirectories) {
                if (Test-Path -LiteralPath $directory) {
                    $templates += Get-ChildItem -LiteralPath $directory -Filter '*.json' -File |
                        ForEach-Object BaseName
                }
            }
            @($templates | Sort-Object -Unique)
            break
        }
        '--providers' {
            $providerChoices = @('claude', 'codex', 'opencode', 'shell')
            $providerWord = [string]$WordToComplete
            $separator = $providerWord.LastIndexOf(',')
            $prefix = if ($separator -ge 0) { $providerWord.Substring(0, $separator + 1) } else { '' }
            $selected = if ($separator -ge 0) {
                @($providerWord.Substring(0, $separator).Split(',', [System.StringSplitOptions]::RemoveEmptyEntries))
            } else { @() }
            @($providerChoices | Where-Object { $_ -notin $selected } | ForEach-Object { "$prefix$_" })
            break
        }
        '--panes' { @(1..10 | ForEach-Object { $_.ToString() }); break }
        '--state' { @('Starting', 'Running', 'Working', 'NeedsInput', 'Idle', 'Done', 'Failed', 'Paused', 'Exited', 'Missing', 'Stopped'); break }
        '--role' { @('planner', 'builder', 'researcher', 'reviewer', 'verifier', 'ops'); break }
        default {
            if ($prior.Count -eq 0) { $topLevel; break }
            if ($prior.Count -eq 1 -and $prior[0] -eq 'desk') { $deskCommands; break }
            if ($prior.Count -eq 1 -and $prior[0] -eq 'mission') { $missionCommands; break }
            if ($prior.Count -eq 1 -and $prior[0] -eq 'help') { $helpTopics; break }
            if ($prior.Count -eq 2 -and $prior[0] -eq 'desk' -and $prior[1] -eq 'queue') {
                @('add', 'list', 'dispatch', 'cancel'); break
            }
            if ($prior.Count -eq 2 -and $prior[0] -eq 'desk' -and $prior[1] -eq 'template') {
                @('init'); break
            }
            if ($prior.Count -ge 2 -and $prior[0] -eq 'desk') {
                switch ($prior[1]) {
                    'configure' { @('--path', '--name', '--panes', '--providers', '--working-directories', '--force', '--open', '--replace', '--yes') }
                    'list' { @('--json') }
                    'new' { @('--name', '--path', '--template', '--sessions', '--dry-run') }
                    'open' { @('--name', '--path', '--no-attach', '--window', '--allow-small-terminal') }
                    'switch' { @('--name') }
                    'delete' { @('--name', '--all', '--stop', '--yes', '--confirm-delete-all') }
                    'start' { @('--name', '--path', '--template', '--sessions', '--dry-run') }
                    'status' { @('--json') }
                    'watch' { @('--name', '--role', '--tag', '--notify', '--interval') }
                    'send' { @('--name', '--text', '--pane', '--role', '--tag', '--state', '--all', '--include-shell', '--no-submit', '--yes') }
                    'recover' { @('--name', '--apply') }
                    'reopen' { @('--name') }
                    'attach' { @('--name', '--allow-small-terminal') }
                    'focus' { @('--name', '--pane', '--next') }
                    'restart-pane' { @('--name', '--pane') }
                    'logs' { @('--name', '--pane', '--lines') }
                    'stop' { @('--name', '--all', '--yes') }
                    default { @('--name', '--json') }
                }
                break
            }
            @()
        }
    }

    @($candidates | Where-Object { $_ -and $_ -like "$WordToComplete*" } | Sort-Object -Unique)
}

function Enable-FlytCompletion {
    [CmdletBinding()]
    param()

    if ($script:FlytCompletionRegistered) { return }
    Register-ArgumentCompleter -Native -CommandName flyt -ScriptBlock {
        param($wordToComplete, $commandAst, $cursorPosition)

        $tokens = @($commandAst.CommandElements | ForEach-Object {
            $_.Extent.Text.Trim([char[]]@("'", '"'))
        })
        Get-FlytCompletionCandidates -Tokens $tokens -WordToComplete $wordToComplete |
            ForEach-Object {
                [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
            }
    }
    $script:FlytCompletionRegistered = $true
}

function Invoke-Flyt {
    [CmdletBinding()]
    param(
        [Parameter(ValueFromRemainingArguments)]
        [string[]] $Arguments
    )

    $launch = Get-FlytLaunchSpec
    $allArguments = @($launch.Prefix) + @($Arguments)
    & $launch.FileName @allArguments
    if ($LASTEXITCODE -notin @(0, 2)) {
        throw "Flyt exited with code $LASTEXITCODE."
    }
}

function Test-FlytEnvironment {
    [CmdletBinding()]
    param(
        [switch] $Interactive,
        [string] $Template,
        [string] $Receipt,
        [switch] $AllowSmallTerminal,
        [switch] $KeepDesk
    )

    $arguments = @('doctor')
    if ($Interactive) { $arguments += '--interactive' }
    if ($Template) { $arguments += @('--template', $Template) }
    if ($Receipt) { $arguments += @('--receipt', $Receipt) }
    if ($AllowSmallTerminal) { $arguments += '--allow-small-terminal' }
    if ($KeepDesk) { $arguments += '--keep-desk' }
    Invoke-Flyt @arguments
}

function Start-FlytDesk {
    [CmdletBinding()]
    param(
        [string] $Name = "flyt-$(Get-Date -Format 'yyyyMMdd-HHmmss')",
        [string] $Path = (Get-Location).Path,
        [string[]] $Session = @('claude:planner', 'claude:builder', 'codex:reviewer'),
        [string] $Template,
        [switch] $DryRun
    )

    $arguments = @(
        'desk', 'start',
        '--name', $Name,
        '--path', (Resolve-Path -LiteralPath $Path).Path
    )
    if ($Template) {
        $arguments += @('--template', $Template)
    } else {
        $arguments += @('--sessions', ($Session -join ','))
    }
    if ($DryRun) {
        $arguments += '--dry-run'
    }

    Invoke-Flyt @arguments
}

function Enter-FlytDesk {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string] $Name
    )

    Invoke-Flyt desk attach --name $Name
}

function Get-FlytDesk {
    [CmdletBinding()]
    param(
        [switch] $Json
    )

    $arguments = @('desk', 'status')
    if ($Json) {
        $arguments += '--json'
    }

    Invoke-Flyt @arguments
}

function Set-FlytDeskPaneFocus {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string] $Name,
        [string] $Pane,
        [switch] $Next
    )

    if ($Next) {
        Invoke-Flyt desk focus --name $Name --next
    } elseif ($Pane) {
        Invoke-Flyt desk focus --name $Name --pane $Pane
    } else {
        throw 'Provide -Pane or -Next.'
    }
}

function Watch-FlytDesk {
    [CmdletBinding()]
    param(
        [string] $Name,
        [string] $Role,
        [string] $Tag,
        [ValidateRange(250, 60000)]
        [int] $IntervalMilliseconds = 1000,
        [switch] $Notify
    )

    $arguments = @('desk', 'watch', '--interval', $IntervalMilliseconds)
    if ($Name) { $arguments += @('--name', $Name) }
    if ($Role) { $arguments += @('--role', $Role) }
    if ($Tag) { $arguments += @('--tag', $Tag) }
    if ($Notify) { $arguments += '--notify' }
    Invoke-Flyt @arguments
}

function Send-FlytDeskText {
    [CmdletBinding(SupportsShouldProcess)]
    param(
        [Parameter(Mandatory)][string] $Name,
        [Parameter(Mandatory)][string] $Text,
        [string] $Pane,
        [string] $Role,
        [string] $Tag,
        [string] $State,
        [switch] $All,
        [switch] $IncludeShell,
        [switch] $NoSubmit
    )

    $arguments = @('desk', 'send', '--name', $Name, '--text', $Text)
    if ($Pane) { $arguments += @('--pane', $Pane) }
    if ($Role) { $arguments += @('--role', $Role) }
    if ($Tag) { $arguments += @('--tag', $Tag) }
    if ($State) { $arguments += @('--state', $State) }
    if ($All) { $arguments += '--all' }
    if ($IncludeShell) { $arguments += '--include-shell' }
    if ($NoSubmit) { $arguments += '--no-submit' }
    if ($PSCmdlet.ShouldProcess($Name, 'Send text to selected Flyt panes')) {
        $arguments += '--yes'
        Invoke-Flyt @arguments
    }
}

function Repair-FlytDesk {
    [CmdletBinding(SupportsShouldProcess)]
    param([Parameter(Mandatory)][string] $Name)

    if ($PSCmdlet.ShouldProcess($Name, 'Recover failed or missing Flyt panes')) {
        Invoke-Flyt desk recover --name $Name --apply
    }
}

function Open-FlytDesk {
    [CmdletBinding()]
    param(
        [string] $Name,
        [string] $Path = (Get-Location).Path,
        [string] $Template,
        [switch] $Window
    )

    $verb = if ($Template) { 'new' } else { 'open' }
    $arguments = @('desk', $verb, '--path', (Resolve-Path -LiteralPath $Path).Path)
    if ($Name) { $arguments += @('--name', $Name) }
    if ($Template) { $arguments += @('--template', $Template) }
    if ($Window -and -not $Template) { $arguments += '--window' }
    Invoke-Flyt @arguments
}

function Add-FlytDeskWork {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Name,
        [Parameter(Mandatory)][string] $Pane,
        [Parameter(Mandatory)][string] $Text,
        [switch] $Expensive
    )

    $arguments = @('desk', 'queue', 'add', '--name', $Name, '--pane', $Pane, '--text', $Text)
    if ($Expensive) { $arguments += '--expensive' }
    Invoke-Flyt @arguments
}

function Get-FlytDeskWork {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Name,
        [ValidateSet('Queued', 'Dispatched', 'Completed', 'Failed', 'Cancelled')]
        [string] $Status,
        [ValidateRange(1, 1000)][int] $Limit = 100,
        [switch] $Json
    )

    $arguments = @('desk', 'queue', 'list', '--name', $Name, '--limit', $Limit)
    if ($Status) { $arguments += @('--status', $Status) }
    if ($Json) { $arguments += '--json' }
    Invoke-Flyt @arguments
}

function Invoke-FlytDeskQueue {
    [CmdletBinding()]
    param([string] $Name)

    $arguments = @('desk', 'queue', 'dispatch')
    if ($Name) { $arguments += @('--name', $Name) }
    Invoke-Flyt @arguments
}

function Stop-FlytDeskWork {
    [CmdletBinding(SupportsShouldProcess)]
    param([Parameter(Mandatory)][guid] $Id)

    if ($PSCmdlet.ShouldProcess($Id, 'Cancel queued Flyt work')) {
        Invoke-Flyt desk queue cancel --id ($Id.ToString('D'))
    }
}

function Get-FlytDeskHistory {
    [CmdletBinding()]
    param(
        [string] $Name,
        [string] $Search,
        [ValidateRange(1, 1000)][int] $Limit = 100,
        [switch] $Json
    )

    $arguments = @('desk', 'history', '--limit', $Limit)
    if ($Name) { $arguments += @('--name', $Name) }
    if ($Search) { $arguments += @('--search', $Search) }
    if ($Json) { $arguments += '--json' }
    Invoke-Flyt @arguments
}

function Test-FlytDeskNotification {
    [CmdletBinding()]
    param(
        [string] $Title = 'Flyt Desk',
        [string] $Text = 'Confirm that this Windows notification is visible.'
    )

    Invoke-Flyt desk notify --title $Title --text $Text
}

function Get-FlytDeskFailure {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $Name, [switch] $Json)

    $arguments = @('desk', 'failures', '--name', $Name)
    if ($Json) { $arguments += '--json' }
    Invoke-Flyt @arguments
}

function New-FlytDeskTemplate {
    [CmdletBinding()]
    param([string] $Path = (Get-Location).Path)

    Invoke-Flyt desk template init --path (Resolve-Path -LiteralPath $Path).Path
}

function New-FlytDeskHandoff {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Name,
        [Parameter(Mandatory)][string] $From,
        [Parameter(Mandatory)][string] $To,
        [Parameter(Mandatory)][string] $Goal,
        [Parameter(Mandatory)][string] $Action,
        [string[]] $Decision,
        [string[]] $Verification,
        [string[]] $Blocker,
        [switch] $Send
    )

    $arguments = @(
        'desk', 'handoff', '--name', $Name, '--from', $From, '--to', $To,
        '--goal', $Goal, '--action', $Action
    )
    if ($Decision) { $arguments += @('--decisions', ($Decision -join '|')) }
    if ($Verification) { $arguments += @('--verification', ($Verification -join '|')) }
    if ($Blocker) { $arguments += @('--blockers', ($Blocker -join '|')) }
    if ($Send) { $arguments += '--send' }
    Invoke-Flyt @arguments
}

function Restart-FlytDeskPane {
    [CmdletBinding(SupportsShouldProcess)]
    param(
        [Parameter(Mandatory)]
        [string] $Name,
        [Parameter(Mandatory)]
        [string] $Pane
    )

    if ($PSCmdlet.ShouldProcess("$Name/$Pane", 'Restart Flyt desk pane')) {
        Invoke-Flyt desk restart-pane --name $Name --pane $Pane
    }
}

function Get-FlytDeskPaneLog {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string] $Name,
        [Parameter(Mandatory)]
        [string] $Pane,
        [ValidateRange(1, 10000)]
        [int] $Lines = 200
    )

    Invoke-Flyt desk logs --name $Name --pane $Pane --lines $Lines
}

function Stop-FlytDesk {
    [CmdletBinding(SupportsShouldProcess)]
    param(
        [Parameter(Mandatory, ParameterSetName = 'ByName')]
        [string] $Name,
        [Parameter(Mandatory, ParameterSetName = 'All')]
        [switch] $All
    )

    if ($All -and $PSCmdlet.ShouldProcess('all registered Flyt desks', 'Stop')) {
        Invoke-Flyt desk stop --all
    }
    elseif (-not $All -and $PSCmdlet.ShouldProcess($Name, 'Stop Flyt desk')) {
        Invoke-Flyt desk stop --name $Name
    }
}

function New-FlytMission {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string] $Goal,
        [string] $Path = (Get-Location).Path,
        [ValidateSet('manual', 'bounded', 'auto')]
        [string] $Profile = 'bounded'
    )

    Invoke-Flyt mission create --goal $Goal --path (Resolve-Path -LiteralPath $Path).Path --profile $Profile
}

function Set-FlytMissionPlan {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [guid] $Id,
        [Parameter(Mandatory)]
        [string[]] $AcceptanceCriterion,
        [Parameter(Mandatory)]
        [string[]] $Step,
        [Parameter(Mandatory)]
        [string] $VerificationCommand
    )

    Invoke-Flyt mission plan `
        --id ($Id.ToString('D')) `
        --acceptance ($AcceptanceCriterion -join '|') `
        --steps ($Step -join '|') `
        --verify $VerificationCommand
}

function Get-FlytMission {
    [CmdletBinding()]
    param(
        [guid] $Id
    )

    if ($Id -eq [guid]::Empty) {
        Invoke-Flyt mission list
        return
    }

        Invoke-Flyt mission show --id ($Id.ToString('D'))
}

function Approve-FlytMission {
    [CmdletBinding(SupportsShouldProcess)]
    param(
        [Parameter(Mandatory)]
        [guid] $Id
    )

    if ($PSCmdlet.ShouldProcess($Id, 'Approve Flyt mission plan')) {
        Invoke-Flyt mission approve --id ($Id.ToString('D'))
    }
}

function Suspend-FlytMission {
    [CmdletBinding(SupportsShouldProcess)]
    param([Parameter(Mandatory)][guid] $Id)

    if ($PSCmdlet.ShouldProcess($Id, 'Pause Flyt mission')) {
        Invoke-Flyt mission pause --id ($Id.ToString('D'))
    }
}

function Resume-FlytMission {
    [CmdletBinding(SupportsShouldProcess)]
    param([Parameter(Mandatory)][guid] $Id)

    if ($PSCmdlet.ShouldProcess($Id, 'Resume Flyt mission')) {
        Invoke-Flyt mission resume --id ($Id.ToString('D'))
    }
}

function Stop-FlytMission {
    [CmdletBinding(SupportsShouldProcess)]
    param([Parameter(Mandatory)][guid] $Id)

    if ($PSCmdlet.ShouldProcess($Id, 'Cancel Flyt mission')) {
        Invoke-Flyt mission cancel --id ($Id.ToString('D'))
    }
}

Export-ModuleMember -Function @(
    'Invoke-Flyt',
    'Enable-FlytCompletion',
    'Test-FlytEnvironment',
    'Start-FlytDesk',
    'Enter-FlytDesk',
    'Get-FlytDesk',
    'Watch-FlytDesk',
    'Send-FlytDeskText',
    'Repair-FlytDesk',
    'Open-FlytDesk',
    'Add-FlytDeskWork',
    'Get-FlytDeskWork',
    'Invoke-FlytDeskQueue',
    'Stop-FlytDeskWork',
    'Get-FlytDeskHistory',
    'Test-FlytDeskNotification',
    'Get-FlytDeskFailure',
    'New-FlytDeskTemplate',
    'New-FlytDeskHandoff',
    'Set-FlytDeskPaneFocus',
    'Restart-FlytDeskPane',
    'Get-FlytDeskPaneLog',
    'Stop-FlytDesk',
    'New-FlytMission',
    'Set-FlytMissionPlan',
    'Get-FlytMission',
    'Approve-FlytMission',
    'Suspend-FlytMission',
    'Resume-FlytMission',
    'Stop-FlytMission'
)

Enable-FlytCompletion
