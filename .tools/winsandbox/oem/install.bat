@echo off
rem Golden image provisioning for the Windows sandboxes (GraphSimulator .tools/winsandbox).
rem dockur copies this folder to C:\OEM and starts this file once at the end of the unattended installation, as the
rem setup administrator. Everything it installs is in this folder (no network): see setup.ps1 and manifest.json.
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "C:\OEM\setup.ps1" > "C:\OEM\setup.out.log" 2>&1
echo exit=%errorlevel% >> "C:\OEM\setup.out.log"
