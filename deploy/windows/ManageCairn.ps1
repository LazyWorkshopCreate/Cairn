param(
    [Parameter(Mandatory)]
    [ValidateSet('CheckService', 'InstallService', 'RemoveService', 'ServiceFirewall', 'TrayFirewall', 'RemoveTrayFirewall')]
    [string]$Mode,
    [string]$InstallDir,
    [string]$DataDir,
    [switch]$Elevate
)

$ErrorActionPreference = 'Stop'

function Format-WinArg {
    param([string]$Value)
    if ($Value -eq '') { return '""' }
    if ($Value -notmatch '[\s"]') { return $Value }
    $escaped = $Value -replace '(\\*)"', '$1$1\"'
    $escaped = $escaped -replace '(\\+)$', '$1$1'
    return '"' + $escaped + '"'
}

if ($Elevate) {
    $childArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-Mode', $Mode)
    if ($InstallDir) { $childArgs += @('-InstallDir', $InstallDir) }
    if ($DataDir) { $childArgs += @('-DataDir', $DataDir) }
    $quoted = ($childArgs | ForEach-Object { Format-WinArg $_ }) -join ' '
    $shellExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $proc = Start-Process -FilePath $shellExe -ArgumentList $quoted -Verb RunAs -WindowStyle Hidden -Wait -PassThru
    if ($null -eq $proc) { exit 1 }
    exit $proc.ExitCode
}
$service = 'CairnServer'
$account = 'NT SERVICE\CairnServer'
$serviceDir = Join-Path $env:ProgramFiles 'Cairn\Server'
$serviceData = Join-Path $env:ProgramData 'Cairn'
$serviceRule = 'CairnServer-Service-LAN'
$task = 'CairnServer-ServiceFirewall'
$taskPath = '\'

function Invoke-Native {
    param([string]$Executable, [string[]]$Arguments)
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Executable failed ($LASTEXITCODE)." }
}

function Set-LanFirewall {
    param([string]$Name, [string]$Program, [string]$Settings, [bool]$Running = $true)
    $existing = Get-NetFirewallRule -Name $Name -ErrorAction SilentlyContinue
    Remove-LegacyLanFirewall $Name $Program
    $configuration = if (Test-Path -LiteralPath $Settings -PathType Leaf) {
        Get-Content -LiteralPath $Settings -Raw | ConvertFrom-Json
    }
    if ($Running -and $configuration.EffectiveLanEnabled -eq $true -and $configuration.Port -ge 1 -and $configuration.Port -le 65535) {
        if ($existing) {
            $port = $existing | Get-NetFirewallPortFilter
            if ($existing.DisplayName -eq $Name -and
                $port.LocalPort -eq [string]$configuration.Port -and $port.Protocol -eq 'TCP' -and
                $existing.Enabled -eq 'True' -and $existing.Direction -eq 'Inbound' -and
                $existing.Profile -eq 'Private' -and $existing.Action -eq 'Allow' -and
                ($existing | Get-NetFirewallApplicationFilter).Program -eq $Program -and
                ($existing | Get-NetFirewallAddressFilter).RemoteAddress -eq 'LocalSubnet') {
                return
            }
        }
        if ($existing) { $existing | Remove-NetFirewallRule }
        $rule = @{
            Name = $Name; DisplayName = $Name; Direction = 'Inbound'
            Program = $Program; Protocol = 'TCP'; LocalPort = $configuration.Port
            RemoteAddress = 'LocalSubnet'; Profile = 'Private'; Action = 'Allow'; Enabled = 'True'
        }
        New-NetFirewallRule @rule | Out-Null
    } elseif ($existing) {
        $existing | Remove-NetFirewallRule
    }
}

function Remove-LegacyLanFirewall([string]$Name, [string]$Program) {
    Get-NetFirewallRule -DisplayName 'Cairn Server LAN' -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ne $Name -and ($_ | Get-NetFirewallApplicationFilter).Program -eq $Program } |
        ForEach-Object { $_ | Remove-NetFirewallRule }
}

function Remove-LanFirewall([string]$Name, [string]$Program) {
    $rule = Get-NetFirewallRule -Name $Name -ErrorAction SilentlyContinue
    if ($rule) { $rule | Remove-NetFirewallRule }
    Remove-LegacyLanFirewall $Name $Program
}

function Get-TrayRule {
    $canonical = [IO.Path]::GetFullPath($InstallDir).ToUpperInvariant()
    $hash = [Security.Cryptography.SHA256]::Create()
    try { 'CairnServer-Tray-' + ([BitConverter]::ToString($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($canonical))) -replace '-', '') }
    finally { $hash.Dispose() }
}

function Get-ServiceFirewallTask {
    try {
        Get-ScheduledTask -TaskName $task -TaskPath $taskPath -ErrorAction Stop
    } catch {
        if ($_.CategoryInfo.Category -ne 'ObjectNotFound') { throw }
    }
}

function Remove-ServiceFirewallTask {
    if (Get-ServiceFirewallTask) {
        Disable-ScheduledTask -TaskName $task -TaskPath $taskPath | Out-Null
        if ((Get-ServiceFirewallTask).State -eq 'Running') {
            Stop-ScheduledTask -TaskName $task -TaskPath $taskPath
        }
        Unregister-ScheduledTask -TaskName $task -TaskPath $taskPath -Confirm:$false
    }
}

function Remove-CairnService {
    if (Get-Service $service -ErrorAction SilentlyContinue) {
        Stop-Service $service
        Invoke-Native sc.exe @('delete', $service)
    }
}

function Invoke-Rollback([scriptblock]$Action) {
    try { & $Action }
    catch { Write-Warning "Cairn service rollback failed: $_" }
}

switch ($Mode) {
    'CheckService' {
        # A service install always stages its machine-wide files before registering the task.
        # Check that directory as well, since a SYSTEM-owned task can be invisible to a standard user.
        if ((Get-Service $service -ErrorAction SilentlyContinue) -or (Get-ServiceFirewallTask) -or
            (Test-Path -LiteralPath $serviceDir)) {
            exit 10
        }
        exit 0
    }
    'InstallService' {
        $hadService = [bool](Get-Service $service -ErrorAction SilentlyContinue)
        $hadTask = [bool](Get-ServiceFirewallTask)
        $hadRule = [bool](Get-NetFirewallRule -Name $serviceRule -ErrorAction SilentlyContinue)
        $hadServiceDir = Test-Path -LiteralPath $serviceDir
        try {
            if ($hadService) { Stop-Service $service }
            if (!(Test-Path -LiteralPath $serviceDir)) { New-Item -ItemType Directory -Path $serviceDir | Out-Null }
            Copy-Item -Path (Join-Path $InstallDir '*') -Destination $serviceDir -Recurse -Force
            $launcher = Join-Path $serviceDir 'CairnLauncher.exe'
            $verb = if ($hadService) { 'config' } else { 'create' }
            $arguments = '{0} {1} binPath= "\"{2}\" --service" obj= "{3}" password= "" start= auto' -f $verb, $service, $launcher, $account
            $registration = Start-Process "$env:SystemRoot\System32\sc.exe" -ArgumentList $arguments -Wait -PassThru -NoNewWindow
            if ($registration.ExitCode -ne 0) { throw "Service registration failed ($($registration.ExitCode))." }
            $registered = Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\$service"
            if ($registered.ImagePath -ne ('"{0}" --service' -f $launcher) -or $registered.ObjectName -ne $account) {
                throw 'Cairn service registration has an unexpected command or account.'
            }
            if (!(Test-Path -LiteralPath $serviceData)) { New-Item -ItemType Directory -Path $serviceData | Out-Null }
            if ((Get-Item -LiteralPath $serviceData).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'The Cairn service data directory must be a real directory.'
            }
            $acl = New-Object Security.AccessControl.DirectorySecurity
            $acl.SetAccessRuleProtection($true, $false)
            $acl.SetOwner([Security.Principal.SecurityIdentifier]'S-1-5-32-544')
            foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
                $rule = [Security.AccessControl.FileSystemAccessRule]::new(
                    [Security.Principal.SecurityIdentifier]$sid, [Security.AccessControl.FileSystemRights]::FullControl,
                    [Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit',
                    [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow)
                $acl.AddAccessRule($rule)
            }
            Set-Acl -LiteralPath $serviceData -AclObject $acl
            Invoke-Native icacls.exe @($serviceData, '/inheritance:r', '/grant:r', "${account}:(OI)(CI)F",
                '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F')
            Start-Service $service

            # The scheduled action only updates Windows Firewall. The database runs under the service account.
            $script = Join-Path $serviceDir 'ManageCairn.ps1'
            $arguments = '-NoProfile -ExecutionPolicy Bypass -File "{0}" -Mode ServiceFirewall' -f $script
            $action = New-ScheduledTaskAction -Execute "$PSHOME\powershell.exe" -Argument $arguments
            $trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1)
            $principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount
            Register-ScheduledTask -TaskName $task -TaskPath $taskPath -Action $action -Trigger $trigger -Principal $principal -Force | Out-Null
            Start-ScheduledTask -TaskName $task -TaskPath $taskPath
            Remove-LanFirewall (Get-TrayRule) (Join-Path $InstallDir 'cairn-server.exe')
        } catch {
            # Stop the task before removing a rule it may have created. Keep all data under serviceData.
            if (!$hadTask) { Invoke-Rollback { Remove-ServiceFirewallTask } }
            if (!$hadService) { Invoke-Rollback { Remove-CairnService } }
            if (!$hadRule) {
                Invoke-Rollback {
                    $createdRule = Get-NetFirewallRule -Name $serviceRule -ErrorAction SilentlyContinue
                    if ($createdRule) { $createdRule | Remove-NetFirewallRule }
                }
            }
            if (!$hadServiceDir -and !(Get-Service $service -ErrorAction SilentlyContinue) -and
                !(Get-ServiceFirewallTask) -and (Test-Path -LiteralPath $serviceDir)) {
                Invoke-Rollback { Remove-Item -LiteralPath $serviceDir -Recurse -Force }
            }
            throw
        }
    }
    'RemoveService' {
        Remove-ServiceFirewallTask
        Remove-CairnService
        Remove-LanFirewall $serviceRule (Join-Path $serviceDir 'cairn-server.exe')
        Remove-LanFirewall (Get-TrayRule) (Join-Path $InstallDir 'cairn-server.exe')
        if (Test-Path -LiteralPath $serviceDir) { Remove-Item -LiteralPath $serviceDir -Recurse -Force }
    }
    'ServiceFirewall' {
        $running = (Get-Service $service -ErrorAction SilentlyContinue).Status -eq 'Running'
        Set-LanFirewall $serviceRule (Join-Path $serviceDir 'cairn-server.exe') (Join-Path $serviceData 'server.json') $running
    }
    'TrayFirewall' {
        Set-LanFirewall (Get-TrayRule) (Join-Path $InstallDir 'cairn-server.exe') (Join-Path $DataDir 'server.json')
    }
    'RemoveTrayFirewall' {
        Remove-LanFirewall (Get-TrayRule) (Join-Path $InstallDir 'cairn-server.exe')
    }
}
