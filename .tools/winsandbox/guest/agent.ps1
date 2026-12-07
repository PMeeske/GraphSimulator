param(
  [Parameter(Mandatory=$true)][string]$JobFile
)

# Runs one job as a Windows user of this sandbox, through a one-shot scheduled task.
#
# The job (account, password, command line) arrives as a JSON file over the guest agent's file channel and is removed
# before anything runs, and the task is registered in-process: the password is in no command line, neither in the
# guest nor on the host.
#
# Answer: one line of JSON on stdout (job, exit_code, stdout, stderr, user, shell); the exit code is the job's.
# A job that cannot run at all is an error on stderr and exit 1 without that line.

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)

$job = Get-Content -LiteralPath $JobFile -Raw -Encoding UTF8 | ConvertFrom-Json
Remove-Item -LiteralPath $JobFile -Force

$Id = [string]$job.id
if ($Id -notmatch '^[A-Za-z0-9-]{1,64}$') { throw "the job id is not a plain name: $Id" }
$User = [string]$job.user
$Command = [string]$job.command
$Shell = if ($job.shell) { [string]$job.shell } else { 'cmd' }
if (@('cmd', 'powershell') -notcontains $Shell) { throw "unknown shell: $Shell" }
$TimeoutSeconds = if ($job.timeout) { [int]$job.timeout } else { 600 }
$WorkingDirectory = if ($job.cwd) { [string]$job.cwd } else { 'C:\Users\Public' }

function Write-Utf8NoBom([string]$path, [string]$text) {
  [IO.File]::WriteAllText($path, $text, (New-Object System.Text.UTF8Encoding($false)))
}

function Read-JobText([string]$path) {
  if (-not (Test-Path -LiteralPath $path)) { return '' }
  $bytes = [IO.File]::ReadAllBytes($path)
  if ($bytes.Length -ge 2 -and $bytes[0] -eq 0xFF -and $bytes[1] -eq 0xFE) { return [Text.Encoding]::Unicode.GetString($bytes, 2, $bytes.Length - 2) }
  if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) { return [Text.Encoding]::UTF8.GetString($bytes, 3, $bytes.Length - 3) }
  return [Text.Encoding]::UTF8.GetString($bytes)
}

# The job directory. The user writes the output there; the rest of the tree is read-only for Users.
$JobDir = Join-Path 'C:\ProgramData\WinSandbox\jobs' $Id
New-Item -ItemType Directory -Force -Path $JobDir | Out-Null
$account = "$env:COMPUTERNAME\$User"
$acl = Get-Acl -LiteralPath $JobDir
$acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($account, 'Modify', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
Set-Acl -LiteralPath $JobDir -AclObject $acl

$stdout = Join-Path $JobDir 'stdout.txt'
$stderr = Join-Path $JobDir 'stderr.txt'
$exitf = Join-Path $JobDir 'exitcode.txt'
$task = 'WSBX-' + $Id

if ($Shell -eq 'cmd') {
  # An inner cmd runs the command line as it stands. Called directly, a batch file such as az.cmd would end this
  # script before the exit code is written.
  $runner = Join-Path $JobDir 'job.cmd'
  $lines = @(
    '@echo off',
    ('cd /d "' + $WorkingDirectory + '"'),
    ('cmd.exe /d /s /c "' + $Command + '" 1>"' + $stdout + '" 2>"' + $stderr + '"'),
    ('echo %ERRORLEVEL% > "' + $exitf + '"')
  )
  Write-Utf8NoBom $runner (($lines -join "`r`n") + "`r`n")
  $execute = 'cmd.exe'
  $argument = '/d /c "' + $runner + '"'
} else {
  # The command is a script of its own, run by a child PowerShell from a batch file, the same way as a cmd job:
  # 'exit 7' or a terminating error in the command then ends only that child, and its exit code is still written.
  $script = Join-Path $JobDir 'command.ps1'
  $prelude = @(
    '[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)',
    ("Set-Location -LiteralPath '" + $WorkingDirectory.Replace("'", "''") + "'")
  )
  # With a byte order mark: Windows PowerShell reads a script without one in the ANSI code page.
  [IO.File]::WriteAllText($script, (($prelude + $Command) -join "`r`n") + "`r`n", (New-Object System.Text.UTF8Encoding($true)))
  $runner = Join-Path $JobDir 'job.cmd'
  $lines = @(
    '@echo off',
    ('powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $script + '" 1>"' + $stdout + '" 2>"' + $stderr + '"'),
    ('echo %ERRORLEVEL% > "' + $exitf + '"')
  )
  Write-Utf8NoBom $runner (($lines -join "`r`n") + "`r`n")
  $execute = 'cmd.exe'
  $argument = '/d /c "' + $runner + '"'
}

$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Seconds ($TimeoutSeconds + 300))
# When the person is signed in (sbx.ps1 sets that up), the job runs in their desktop session like a program they start
# themselves: what it opens (a tray icon, a dialog) is on their screen. Its own console stays hidden (conhost
# --headless); the PC console (pcview.ps1) shows the output. Without a session it is a batch job, as before.
$signedIn = [bool](Get-Process explorer -IncludeUserName -ErrorAction SilentlyContinue | Where-Object { $_.UserName -like ('*\' + $User) })
if ($signedIn) {
  $action = New-ScheduledTaskAction -Execute (Join-Path $env:SystemRoot 'System32\conhost.exe') -Argument ('--headless ' + $execute + ' ' + $argument)
  $principal = New-ScheduledTaskPrincipal -UserId $account -LogonType Interactive -RunLevel Highest
  Register-ScheduledTask -TaskName $task -Action $action -Settings $settings -Principal $principal -Force | Out-Null
} else {
  $action = New-ScheduledTaskAction -Execute $execute -Argument $argument
  Register-ScheduledTask -TaskName $task -Action $action -Settings $settings -User $account -Password ([string]$job.password) -RunLevel Highest -Force | Out-Null
}
$job = $null
# The PC console on the person's desktop (pcview.ps1) shows the command and its output while it runs.
try {
  $entry = [ordered]@{ when = (Get-Date).ToString('o'); text = $Command; out = $stdout; err = $stderr; exit = $exitf; background = $false }
  Write-Utf8NoBom (Join-Path 'C:\ProgramData\WinSandbox\feed' ($Id + '.json')) ($entry | ConvertTo-Json -Compress)
} catch { }
try {
  Start-ScheduledTask -TaskName $task
  $started = Get-Date
  $deadline = $started.AddSeconds($TimeoutSeconds)
  $ended = $false
  while (-not (Test-Path -LiteralPath $exitf)) {
    if ((Get-Date) -ge $deadline) {
      Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
      throw "no exit code after ${TimeoutSeconds}s; the job was stopped"
    }
    # A task that is over without an exit code never ran the job (no right to log on, a missing working directory, ...).
    if (((Get-Date) - $started).TotalSeconds -gt 15 -and (Get-ScheduledTask -TaskName $task).State -ne 'Running') {
      if ($ended) {
        $result = (Get-ScheduledTaskInfo -TaskName $task).LastTaskResult
        throw ('the task ended without an exit code (task result 0x{0:X8}); stderr of the job: {1}' -f $result, (Read-JobText $stderr).Trim())
      }
      $ended = $true
    }
    Start-Sleep -Milliseconds 500
  }
  $text = ''
  foreach ($attempt in 1..20) {
    $text = (Read-JobText $exitf).Trim()
    if ($text -match '^-?\d+$') { break }
    Start-Sleep -Milliseconds 100
  }
  if ($text -notmatch '^-?\d+$') { throw "the job left no readable exit code: '$text'" }
  $code = [int]$text
} finally {
  Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
}

$payload = [ordered]@{
  job = $task
  exit_code = $code
  stdout = Read-JobText $stdout
  stderr = Read-JobText $stderr
  user = $User
  shell = $Shell
}
$payload | ConvertTo-Json -Depth 4 -Compress
# The job directory stays for a look afterwards; it goes with the sandbox.
exit $code
