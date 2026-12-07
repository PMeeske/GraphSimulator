# The PC console of a sandbox: shows, live, what the tests run on this computer.
#
# Started at every sign-in (HKLM Run, set by sbx.ps1) in a classic console window on the person's desktop, so a
# recorded run shows the work instead of an empty screen. It only reads: the commands themselves run elsewhere (the
# scenario runner and agent.ps1, both as LocalSystem) and leave one entry per command in C:\ProgramData\WinSandbox\feed:
#   { "when": "...", "text": "<the command as the host logs it, secrets masked>", "out": "<output file>", "err": "<second
#     output file, optional>", "exit": "<file that receives the exit code, optional>", "background": true|false,
#     "open": "<folder to show in Explorer, optional>", "note": "<a line to print, optional>" }
# Keep this file plain ASCII: Windows PowerShell reads a script without a byte order mark as ANSI.
$ErrorActionPreference = 'Continue'
$Feed = 'C:\ProgramData\WinSandbox\feed'
# What was in the feed before this console started belongs to an earlier run of this PC.
$done = @{}
Get-ChildItem -LiteralPath $Feed -Filter '*.json' -ErrorAction SilentlyContinue | ForEach-Object { $done[$_.Name] = $true }
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$bar = [string][char]0x2502
$escape = [regex]::Escape([string][char]27) + '\[[0-9;?]*[A-Za-z]'
$rule = [string][char]0x2500

Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class PcViewWindow
{
    [DllImport("kernel32.dll")] public static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hWnd, int x, int y, int width, int height, bool repaint);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int max);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    public static string ForegroundTitle()
    {
        System.Text.StringBuilder text = new System.Text.StringBuilder(256);
        GetWindowText(GetForegroundWindow(), text, 256);
        return text.ToString();
    }
    public static void Escape()
    {
        keybd_event(0x1B, 0, 0, UIntPtr.Zero);
        keybd_event(0x1B, 0, 2, UIntPtr.Zero);
    }
}
'@

# The console takes the left part of the screen; folders the tests open go to the right.
# A larger font: recordings show this screen scaled down, and the text has to stay readable there.
try {
  Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class PcViewFont {
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  public struct Info { public uint Size; public uint Font; public short Width; public short Height; public int Family; public int Weight;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Face; }
  [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr GetStdHandle(int handle);
  [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern bool SetCurrentConsoleFontEx(IntPtr output, bool maximum, ref Info info);
  public static bool Set(short height, string face) {
    Info info = new Info(); info.Size = (uint)Marshal.SizeOf(typeof(Info)); info.Height = height; info.Family = 54; info.Weight = 400; info.Face = face;
    return SetCurrentConsoleFontEx(GetStdHandle(-11), false, ref info);
  }
}
'@
  [void][PcViewFont]::Set(20, 'Consolas')
} catch { }
$area = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$split = [int]($area.Width * 0.58)
$console = [PcViewWindow]::GetConsoleWindow()
[void][PcViewWindow]::MoveWindow($console, $area.X, $area.Y, $split, $area.Height, $true)
Start-Sleep -Milliseconds 300
try {
  # As wide as the window, so long lines wrap instead of running off to the right.
  $raw = $Host.UI.RawUI
  $raw.BufferSize = New-Object System.Management.Automation.Host.Size($raw.WindowSize.Width, 9999)
  $raw.BackgroundColor = 'Black'
  $raw.ForegroundColor = 'Gray'
} catch { }
# Windows opens the Start menu at a first sign-in; it would cover the folders. Close it and come to the front.
foreach ($attempt in 1..30) {
  if (@('Start', 'Search') -contains [PcViewWindow]::ForegroundTitle()) { [PcViewWindow]::Escape(); Start-Sleep -Milliseconds 500; break }
  Start-Sleep -Milliseconds 500
}
[void][PcViewWindow]::SetForegroundWindow($console)
$Host.UI.RawUI.WindowTitle = "$env:USERNAME's PC - what the tests run here"
Clear-Host
$opened = 0

function Say([string]$text, [string]$color = 'Gray') { Write-Host $text -ForegroundColor $color }

function Read-New([hashtable]$file) {
  # The bytes a file got since the last look (the writer keeps it open; share everything).
  if (-not $file -or -not $file.path -or -not (Test-Path -LiteralPath $file.path)) { return '' }
  try {
    $stream = New-Object System.IO.FileStream($file.path, 'Open', 'Read', 'ReadWrite, Delete')
    try {
      if ($stream.Length -le $file.pos) { return '' }
      [void]$stream.Seek($file.pos, 'Begin')
      $buffer = New-Object byte[] ($stream.Length - $file.pos)
      $read = $stream.Read($buffer, 0, $buffer.Length)
      $file.pos += $read
      $file.grew = Get-Date
      return [System.Text.Encoding]::UTF8.GetString($buffer, 0, $read)
    } finally { $stream.Dispose() }
  } catch { return '' }
}

function Show-Output([string]$text, [string]$color) {
  if (-not $text) { return }
  $text = $text -replace $escape, '' -replace "`r`n", "`n" -replace "`r", "`n"
  foreach ($line in $text.TrimEnd("`n").Split("`n")) { Say ("  $bar " + $line) $color }
}

function Open-Folder([string]$path) {
  if (-not (Test-Path -LiteralPath $path)) { New-Item -ItemType Directory -Force -Path $path -ErrorAction SilentlyContinue | Out-Null }
  [void](Start-Process explorer.exe -ArgumentList ('"' + $path + '"') -PassThru)
  # Stack the folders on the right of the console.
  $slot = $script:opened % 2
  $script:opened++
  $shell = New-Object -ComObject Shell.Application
  $target = (Resolve-Path -LiteralPath $path -ErrorAction SilentlyContinue).Path
  foreach ($attempt in 1..20) {
    Start-Sleep -Milliseconds 400
    $window = @($shell.Windows()) | Where-Object { try { $_.Document.Folder.Self.Path -eq $target } catch { $false } } | Select-Object -First 1
    if ($window) {
      $height = [int]($area.Height / 2)
      $window.Left = $area.X + $split; $window.Top = $area.Y + $slot * $height
      $window.Width = $area.Width - $split; $window.Height = $height
      break
    }
  }
}

Say ("$env:USERNAME's PC" + ' ' + ($rule * 40)) 'Cyan'
Say 'Every command the tests run on this computer appears here with its output.' 'DarkGray'
Say ''

$current = $null
while ($true) {
  try {
    if (-not $current) {
      $next = Get-ChildItem -LiteralPath $Feed -Filter '*.json' -ErrorAction SilentlyContinue | Where-Object { -not $done.ContainsKey($_.Name) } | Sort-Object Name | Select-Object -First 1
      if ($next) {
        $done[$next.Name] = $true
        $entry = $null
        foreach ($attempt in 1..5) {
          try { $entry = Get-Content -LiteralPath $next.FullName -Raw -Encoding UTF8 | ConvertFrom-Json; break } catch { Start-Sleep -Milliseconds 100 }
        }
        if ($entry) {
          $when = (Get-Date).ToString('HH:mm:ss')
          if ($entry.note) { Say ("$when  " + $entry.note) 'Yellow' }
          if ($entry.open) { Say ("$when  opened " + $entry.open) 'DarkCyan'; Open-Folder ([string]$entry.open) }
          if ($entry.text) {
            Say ''
            Say ("$when  > " + $entry.text) $(if ($entry.background) { 'Magenta' } else { 'White' })
            if ($entry.background) { Say "  $bar (keeps running in the background)" 'DarkGray' }
            else {
              $current = @{ name = $next.Name; started = Get-Date; exit = [string]$entry.exit
                            out = @{ path = [string]$entry.out; pos = 0; grew = Get-Date }; err = @{ path = [string]$entry.err; pos = 0; grew = Get-Date } }
            }
          }
        }
      }
    }
    if ($current) {
      Show-Output (Read-New $current.out) 'Gray'
      Show-Output (Read-New $current.err) 'DarkYellow'
      $finished = $current.exit -and (Test-Path -LiteralPath $current.exit)
      $idle = ((Get-Date) - $current.out.grew).TotalSeconds
      $newer = Get-ChildItem -LiteralPath $Feed -Filter '*.json' -ErrorAction SilentlyContinue | Where-Object { -not $done.ContainsKey($_.Name) } | Select-Object -First 1
      if ($finished) {
        Start-Sleep -Milliseconds 150
        Show-Output (Read-New $current.out) 'Gray'
        Show-Output (Read-New $current.err) 'DarkYellow'
        $code = ''
        try { $code = (Get-Content -LiteralPath $current.exit -Raw -ErrorAction Stop).Trim() } catch { }
        $seconds = [int]((Get-Date) - $current.started).TotalSeconds
        Say ("  $bar exit $code, ${seconds}s") $(if ($code -eq '0') { 'Green' } else { 'Red' })
        $current = $null
      } elseif (($newer -and $idle -gt 8) -or $idle -gt 1800) {
        Say "  $bar (no exit code seen; on to the next command)" 'DarkGray'
        $current = $null
      }
    }
  } catch {
    Say ('  (console: ' + $_.Exception.Message + ')') 'DarkGray'
    $current = $null
  }
  Start-Sleep -Milliseconds 250
}
