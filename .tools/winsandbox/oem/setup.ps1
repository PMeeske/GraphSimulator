# Golden image provisioning (runs once, as the setup administrator, from C:\OEM\install.bat at the end of the
# unattended installation). Offline: every installer comes from C:\OEM and is checked against manifest.json (sha256
# from the host's verified download) plus its Authenticode signature before it runs.
#
# Result: C:\ProgramData\WinSandbox\golden.json (versions, signatures) and golden.done. The host waits for golden.done
# over the QEMU guest agent, verifies, and powers the VM off. Nothing here contains a Dev Proxy root, a proxy address or
# a persona: those are applied per sandbox at start (sbx.ps1).
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$Oem = 'C:\OEM'
$Root = 'C:\ProgramData\WinSandbox'
$Dist = Join-Path $Root 'dist'
$LogDir = Join-Path $Root 'log'
New-Item -ItemType Directory -Force -Path $Root, $Dist, $LogDir | Out-Null
Start-Transcript -Path (Join-Path $LogDir 'golden-setup.log') -Append | Out-Null
$result = [ordered]@{ started = (Get-Date).ToString('o'); steps = @(); installers = @() }
trap {
  # Any terminating error: leave a machine-readable failure marker for the host instead of hanging it.
  $result.error = "$_"
  $result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Root 'golden.failed') -Encoding UTF8
  try { Stop-Transcript | Out-Null } catch { }
  exit 1
}

function Step([string]$name, [scriptblock]$block) {
  Write-Host "== $name"
  $t = Get-Date
  try { & $block; $result.steps += [ordered]@{ step = $name; ok = $true; seconds = [int]((Get-Date) - $t).TotalSeconds } }
  catch { $result.steps += [ordered]@{ step = $name; ok = $false; error = "$_" }; Write-Host "!! $name failed: $_"; throw }
}
function Reg([string]$path, [string]$name, $value, [string]$type = 'DWord') {
  if (-not (Test-Path $path)) { New-Item -Path $path -Force | Out-Null }
  New-ItemProperty -Path $path -Name $name -Value $value -PropertyType $type -Force | Out-Null
}
function Run-Native([string]$exe, [string[]]$argList) {
  # Windows PowerShell 5.1 turns native stderr into terminating errors under EAP=Stop: run natives with Continue.
  $ErrorActionPreference = 'Continue'
  $out = & $exe @argList 2>&1 | Out-String
  return "exit=$LASTEXITCODE $out".Trim()
}
function Install-Msi([string]$file, [string]$extra = '') {
  $log = Join-Path $LogDir ("{0}.msi.log" -f [IO.Path]::GetFileNameWithoutExtension($file))
  $argList = "/i `"$file`" /qn /norestart /l*v `"$log`" $extra"
  $p = Start-Process -FilePath msiexec.exe -ArgumentList $argList -Wait -PassThru
  if ($p.ExitCode -ne 0 -and $p.ExitCode -ne 3010) { throw "msiexec $file exit $($p.ExitCode) (log $log)" }
  return $p.ExitCode
}

$manifest = Get-Content -LiteralPath (Join-Path $Oem 'manifest.json') -Raw | ConvertFrom-Json

Step 'verify and stage installers' {
  foreach ($f in $manifest.files) {
    $src = Join-Path $Oem $f.file
    $dst = Join-Path $Dist $f.file
    Copy-Item -LiteralPath $src -Destination $dst -Force
    $hash = (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $f.sha256) { throw "$($f.file): sha256 $hash differs from the host-verified $($f.sha256)" }
    $sig = Get-AuthenticodeSignature -LiteralPath $dst
    $subject = if ($sig.SignerCertificate) { $sig.SignerCertificate.Subject } else { '' }
    $entry = [ordered]@{ file = $f.file; sha256 = $hash; signature = [string]$sig.Status; signer = $subject }
    if ($f.signer) {
      if (-not $subject -or $subject -notmatch [regex]::Escape($f.signer)) { throw "$($f.file): Authenticode signer '$subject' is not '$($f.signer)' (status $($sig.Status))" }
      if ([string]$sig.Status -notin @('Valid', 'UnknownError')) { throw "$($f.file): Authenticode status $($sig.Status) ($($sig.StatusMessage))" }
      # UnknownError = chain/revocation could not be completed offline; the signer and the host-side sha256 still hold.
    }
    $result.installers += $entry
  }
}

Step 'QEMU guest agent (host control channel)' {
  $f = ($manifest.files | Where-Object { $_.role -eq 'qemu_ga' }).file
  Install-Msi (Join-Path $Dist $f) | Out-Null
  $svc = Get-Service | Where-Object { $_.Name -match '^QEMU-GA$' -or $_.DisplayName -match 'QEMU Guest Agent$' } | Select-Object -First 1
  if (-not $svc) { throw 'QEMU guest agent service not found after install' }
  Set-Service -Name $svc.Name -StartupType Automatic
  Start-Service -Name $svc.Name
  # Restart the agent automatically if it ever dies: it is the only way in.
  Run-Native sc.exe @('failure', $svc.Name, 'reset=', '60', 'actions=', 'restart/2000/restart/5000/restart/10000') | Out-Null
}

Step 'Node.js (per machine)' {
  $f = ($manifest.files | Where-Object { $_.role -eq 'node' }).file
  Install-Msi (Join-Path $Dist $f) | Out-Null
}
Step 'Azure CLI (per machine)' {
  $f = ($manifest.files | Where-Object { $_.role -eq 'az' }).file
  Install-Msi (Join-Path $Dist $f) | Out-Null
}
Step 'Inno Setup 6 (per machine, for building Setup.exe)' {
  $f = ($manifest.files | Where-Object { $_.role -eq 'innosetup' }).file
  $log = Join-Path $LogDir 'innosetup.log'
  $p = Start-Process -FilePath (Join-Path $Dist $f) -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /ALLUSERS /LOG=`"$log`"" -Wait -PassThru
  if ($p.ExitCode -ne 0) { throw "Inno Setup installer exit $($p.ExitCode)" }
}

Step 'quiet the OS: no Windows Update, Store, telemetry or other background internet traffic' {
  # Windows Update / delivery optimisation / Store
  $wu = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
  Reg $wu 'DoNotConnectToWindowsUpdateInternetLocations' 1
  Reg $wu 'DisableWindowsUpdateAccess' 1
  Reg $wu 'SetDisableUXWUAccess' 1
  Reg "$wu\AU" 'NoAutoUpdate' 1
  Reg "$wu\AU" 'AUOptions' 1
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\WindowsStore' 'AutoDownload' 2
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\WindowsStore' 'RemoveWindowsStore' 1
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization' 'DODownloadMode' 99
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\CloudContent' 'DisableWindowsConsumerFeatures' 1
  # Telemetry, error reporting, feedback, activity, location, maps
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection' 'AllowTelemetry' 0
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection' 'DoNotShowFeedbackNotifications' 1
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Windows Error Reporting' 'Disabled' 1
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System' 'EnableActivityFeed' 0
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System' 'PublishUserActivities' 0
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System' 'UploadUserActivities' 0
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo' 'DisabledByGroupPolicy' 1
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Windows Search' 'AllowCortana' 0
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Windows Search' 'DisableWebSearch' 1
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Windows Search' 'ConnectedSearchUseWeb' 0
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Maps' 'AutoDownloadAndUpdateMapData' 0
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors' 'DisableLocation' 1
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\OneDrive' 'DisableFileSyncNGSC' 1
  # No connectivity probes, no root certificate auto-update, no NTP to time.windows.com (QEMU's RTC is the clock)
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\NetworkConnectivityStatusIndicator' 'NoActiveProbe' 1
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\SystemCertificates\AuthRoot' 'DisableRootAutoUpdate' 1
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\CurrentVersion\Software Protection Platform' 'NoGenTicket' 1
  # Edge: no updates, no background mode, no first run
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate' 'UpdateDefault' 0
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate' 'AutoUpdateCheckPeriodMinutes' 0
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' 'BackgroundModeEnabled' 0
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' 'StartupBoostEnabled' 0
  Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' 'HideFirstRunExperience' 1
  # Defender stays ON (a real PC has it) but sends nothing to the cloud and does not try to fetch signatures.
  try {
    Set-MpPreference -MAPSReporting Disabled -SubmitSamplesConsent NeverSend -SignatureDisableUpdateOnStartupWithoutEngine $true `
      -SignatureFallbackOrder 'FileShares'
  } catch { Write-Host "Set-MpPreference: $_" }
  # Services that only talk to the internet
  foreach ($name in 'wuauserv', 'UsoSvc', 'WaaSMedicSvc', 'DoSvc', 'DiagTrack', 'dmwappushservice', 'MapsBroker', 'edgeupdate',
                    'edgeupdatem', 'W32Time', 'InstallService', 'lfsvc', 'RetailDemo', 'WerSvc', 'wercplsupport', 'PcaSvc') {
    $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"
    if (Test-Path $key) {
      try { Stop-Service -Name $name -Force -ErrorAction SilentlyContinue } catch { }
      try { Set-ItemProperty -Path $key -Name Start -Value 4 -ErrorAction Stop } catch { Write-Host "service ${name}: $_" }
    }
  }
  foreach ($path in '\Microsoft\Windows\WindowsUpdate\', '\Microsoft\Windows\UpdateOrchestrator\', '\Microsoft\Windows\Application Experience\',
                    '\Microsoft\Windows\Customer Experience Improvement Program\', '\Microsoft\Windows\Feedback\Siuf\', '\Microsoft\Windows\Maps\',
                    '\Microsoft\Windows\Windows Error Reporting\', '\Microsoft\Windows\CloudExperienceHost\', '\Microsoft\Windows\InstallService\') {
    Get-ScheduledTask -TaskPath $path -ErrorAction SilentlyContinue | ForEach-Object {
      try { Disable-ScheduledTask -InputObject $_ -ErrorAction Stop | Out-Null } catch { }
    }
  }
  Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -like 'MicrosoftEdgeUpdate*' -or $_.TaskName -like 'OneDrive*' } |
    ForEach-Object { try { Disable-ScheduledTask -InputObject $_ -ErrorAction Stop | Out-Null } catch { } }
  # No OneDrive auto-setup for new users (the app's pre-check reports OneDrive as missing, which is the truth here)
  Run-Native reg.exe @('load', 'HKU\WsbxDefault', 'C:\Users\Default\NTUSER.DAT') | Out-Null
  Run-Native reg.exe @('delete', 'HKU\WsbxDefault\Software\Microsoft\Windows\CurrentVersion\Run', '/v', 'OneDriveSetup', '/f') | Out-Null
  Run-Native reg.exe @('add', 'HKU\WsbxDefault\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager', '/v', 'SilentInstalledAppsEnabled', '/t', 'REG_DWORD', '/d', '0', '/f') | Out-Null
  [GC]::Collect()
  Run-Native reg.exe @('unload', 'HKU\WsbxDefault') | Out-Null
}

Step 'control channel layout' {
  foreach ($d in 'queue', 'jobs', 'secrets', 'bin') { New-Item -ItemType Directory -Force -Path (Join-Path $Root $d) | Out-Null }
  # Root: SYSTEM + Administrators full, Users read (they run bin\agent.ps1). secrets: SYSTEM + Administrators only.
  Run-Native icacls.exe @($Root, '/inheritance:r', '/grant:r', '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F', '*S-1-5-32-545:(OI)(CI)RX') | Out-Null
  Run-Native icacls.exe @((Join-Path $Root 'secrets'), '/inheritance:r', '/grant:r', '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F') | Out-Null
  Run-Native icacls.exe @((Join-Path $Root 'queue'), '/inheritance:r', '/grant:r', '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F') | Out-Null
  Copy-Item -LiteralPath (Join-Path $Oem 'agent.ps1') -Destination (Join-Path $Root 'bin\agent.ps1') -Force
  Copy-Item -LiteralPath (Join-Path $Oem 'sbx.ps1') -Destination (Join-Path $Root 'bin\sbx.ps1') -Force
  # Long paths on (node_modules), and the portproxy helper service the ingress path uses.
  Reg 'HKLM:\SYSTEM\CurrentControlSet\Control\FileSystem' 'LongPathsEnabled' 1
  Set-Service -Name iphlpsvc -StartupType Automatic -ErrorAction SilentlyContinue
}

Step 'record versions' {
  $ErrorActionPreference = 'Continue'
  $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
  $os = Get-CimInstance Win32_OperatingSystem
  $cv = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
  $node = (Get-Command node.exe -ErrorAction SilentlyContinue).Source
  $npmCmd = Join-Path (Split-Path $node) 'npm.cmd'
  $azCmd = (Get-Command az.cmd -ErrorAction SilentlyContinue).Source
  $iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
  $ga = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -match 'QEMU guest agent' } | Select-Object -First 1
  $result.windows = [ordered]@{ caption = $os.Caption; edition = $cv.EditionID; displayVersion = $cv.DisplayVersion; build = "$($cv.CurrentBuildNumber).$($cv.UBR)";
                                 version = $os.Version; locale = (Get-Culture).Name; uiLanguage = (Get-UICulture).Name; timezone = (Get-TimeZone).Id;
                                 keyboard = ((Get-WinUserLanguageList) | ForEach-Object { $_.InputMethodTips }) -join ',' }
  $result.node = if ($node) { (& $node --version).Trim() } else { $null }
  $result.npm = if (Test-Path $npmCmd) { (& $npmCmd --version 2>$null | Out-String).Trim() } else { $null }
  $result.az = if ($azCmd) { ((& $azCmd version --output json 2>$null | Out-String) | ConvertFrom-Json).'azure-cli' } else { $null }
  $result.az_path = $azCmd
  $result.node_path = $node
  $result.iscc = if ($iscc) { (Get-Item $iscc).VersionInfo.ProductVersion } else { $null }
  $result.iscc_path = $iscc
  $result.qemu_ga = if ($ga) { $ga.DisplayVersion } else { $null }
  $result.powershell = $PSVersionTable.PSVersion.ToString()
  $result.defender = try { (Get-MpComputerStatus).AMProductVersion } catch { $null }
}

Step 'UAC on, no autologon: clones boot like a managed PC' {
  # dockur turns UAC off for the unattended install; a real PC has it on. Takes effect at the next boot.
  Reg 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' 'EnableLUA' 1
  Reg 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' 'ConsentPromptBehaviorAdmin' 5
  $wl = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
  Set-ItemProperty -Path $wl -Name AutoAdminLogon -Value '0'
  Remove-ItemProperty -Path $wl -Name DefaultPassword -ErrorAction SilentlyContinue
  Remove-ItemProperty -Path $wl -Name AutoLogonCount -ErrorAction SilentlyContinue
}

Step 'trim the disk so the golden raw image stays sparse' {
  Remove-Item -Path "$env:TEMP\*", 'C:\Windows\Temp\*' -Recurse -Force -ErrorAction SilentlyContinue
  try { Optimize-Volume -DriveLetter C -ReTrim | Out-Null } catch { Write-Host "retrim: $_" }
}

$result.finished = (Get-Date).ToString('o')
$result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Root 'golden.json') -Encoding UTF8
Set-Content -LiteralPath (Join-Path $Root 'golden.done') -Value $result.finished -Encoding ASCII
Stop-Transcript | Out-Null
