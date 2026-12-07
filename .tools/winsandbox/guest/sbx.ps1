param(
  [Parameter(Mandatory=$true)][string]$SecretFile,
  [Parameter(Mandatory=$true)][string]$ProxyUrl,
  [Parameter(Mandatory=$true)][string]$RootCertFile,
  [ValidateSet('user','admin')][string]$Role = 'user',
  [string]$Persona = 'persona'
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$Root = 'C:\ProgramData\WinSandbox'
$Bin = Join-Path $Root 'bin'
$State = Join-Path $Root 'state'
$Secrets = Join-Path $Root 'secrets'
New-Item -ItemType Directory -Force -Path $Root, $Bin, $State, $Secrets | Out-Null

function Native([string]$exe, [string[]]$args) {
  $ErrorActionPreference = 'Continue'
  $out = & $exe @args 2>&1 | Out-String
  [pscustomobject]@{ exit = $LASTEXITCODE; output = $out }
}

function Set-Reg([string]$path, [string]$name, $value, [string]$type='String') {
  if (-not (Test-Path $path)) { New-Item -Path $path -Force | Out-Null }
  New-ItemProperty -Path $path -Name $name -Value $value -PropertyType $type -Force | Out-Null
}

if (-not (Test-Path -LiteralPath $RootCertFile)) { throw "root cert missing: $RootCertFile" }

# The account (name and password) arrives as a file over the guest agent's file channel and is removed at once: the
# password is in no command line, neither in the guest nor on the host.
$secret = Get-Content -LiteralPath $SecretFile -Raw -Encoding UTF8 | ConvertFrom-Json
Remove-Item -LiteralPath $SecretFile -Force
$User = [string]$secret.user
$Password = [string]$secret.password
$secret = $null

# Local account for the sandbox persona.
$userObj = Get-LocalUser -Name $User -ErrorAction SilentlyContinue
if (-not $userObj) {
  $secure = ConvertTo-SecureString $Password -AsPlainText -Force
  New-LocalUser -Name $User -Password $secure -PasswordNeverExpires -UserMayNotChangePassword | Out-Null
} else {
  $secure = ConvertTo-SecureString $Password -AsPlainText -Force
  Set-LocalUser -Name $User -Password $secure
}

# A standard user is a member of Users (New-LocalUser puts the account in no group); the admin role adds Administrators.
# Groups go by SID, so the display language of the image does not matter.
$sid = (Get-LocalUser -Name $User).SID
$groups = @('S-1-5-32-545')
if ($Role -eq 'admin') { $groups += 'S-1-5-32-544' }
foreach ($group in $groups) {
  try { Add-LocalGroupMember -SID $group -Member $sid.Value } catch [Microsoft.PowerShell.Commands.MemberExistsException] { }
}

# Jobs run as this user through a scheduled task (agent.ps1). That is a batch logon, a right only Administrators and two
# operator groups hold by default, and registering a task does not grant it: without it the task never starts (logon
# failure 0xC000015B). It is given to this account alone.
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class WsbxAccountRights
{
    [StructLayout(LayoutKind.Sequential)]
    struct LSA_UNICODE_STRING { public ushort Length; public ushort MaximumLength; public IntPtr Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    struct LSA_OBJECT_ATTRIBUTES
    {
        public int Length; public IntPtr RootDirectory; public IntPtr ObjectName; public uint Attributes;
        public IntPtr SecurityDescriptor; public IntPtr SecurityQualityOfService;
    }

    [DllImport("advapi32.dll")]
    static extern uint LsaOpenPolicy(IntPtr systemName, ref LSA_OBJECT_ATTRIBUTES attributes, uint access, out IntPtr policy);

    [DllImport("advapi32.dll")]
    static extern uint LsaAddAccountRights(IntPtr policy, byte[] sid, LSA_UNICODE_STRING[] rights, uint count);

    [DllImport("advapi32.dll")]
    static extern uint LsaStorePrivateData(IntPtr policy, ref LSA_UNICODE_STRING keyName, ref LSA_UNICODE_STRING privateData);

    [DllImport("advapi32.dll")]
    static extern uint LsaClose(IntPtr handle);

    [DllImport("advapi32.dll")]
    static extern int LsaNtStatusToWinError(uint status);

    public static void Grant(byte[] sid, string right)
    {
        LSA_OBJECT_ATTRIBUTES attributes = new LSA_OBJECT_ATTRIBUTES();
        attributes.Length = Marshal.SizeOf(typeof(LSA_OBJECT_ATTRIBUTES));
        IntPtr policy;
        // POLICY_CREATE_ACCOUNT | POLICY_LOOKUP_NAMES
        uint status = LsaOpenPolicy(IntPtr.Zero, ref attributes, 0x00000810, out policy);
        if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
        LSA_UNICODE_STRING[] rights = new LSA_UNICODE_STRING[1];
        rights[0].Buffer = Marshal.StringToHGlobalUni(right);
        rights[0].Length = (ushort)(right.Length * 2);
        rights[0].MaximumLength = (ushort)((right.Length + 1) * 2);
        try
        {
            status = LsaAddAccountRights(policy, sid, rights, 1);
            if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
        }
        finally
        {
            Marshal.FreeHGlobal(rights[0].Buffer);
            LsaClose(policy);
        }
    }

    static LSA_UNICODE_STRING Text(string value)
    {
        LSA_UNICODE_STRING text = new LSA_UNICODE_STRING();
        text.Buffer = Marshal.StringToHGlobalUni(value);
        text.Length = (ushort)(value.Length * 2);
        text.MaximumLength = (ushort)((value.Length + 1) * 2);
        return text;
    }

    /// <summary>An LSA secret (LsaStorePrivateData), e.g. DefaultPassword, which Winlogon reads for the automatic sign-in.</summary>
    public static void StoreSecret(string key, string value)
    {
        LSA_OBJECT_ATTRIBUTES attributes = new LSA_OBJECT_ATTRIBUTES();
        attributes.Length = Marshal.SizeOf(typeof(LSA_OBJECT_ATTRIBUTES));
        IntPtr policy;
        // POLICY_CREATE_SECRET
        uint status = LsaOpenPolicy(IntPtr.Zero, ref attributes, 0x00000020, out policy);
        if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
        LSA_UNICODE_STRING name = Text(key);
        LSA_UNICODE_STRING data = Text(value);
        try
        {
            status = LsaStorePrivateData(policy, ref name, ref data);
            if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(data.Buffer);
            Marshal.FreeHGlobal(name.Buffer);
            LsaClose(policy);
        }
    }
}
'@
$sidBytes = New-Object byte[] $sid.BinaryLength
$sid.GetBinaryForm($sidBytes, 0)
[WsbxAccountRights]::Grant($sidBytes, 'SeBatchLogonRight')

# The persona signs in by itself when Windows starts, so the screen of the VM (what a recorded run shows) is that
# person's desktop with the PC console (pcview.ps1) instead of the sign-in screen. The golden image boots without an
# automatic sign-in like a managed PC; a sandbox is a PC its person is working at. Winlogon reads the password from the
# LSA secret DefaultPassword, so it is in no registry value and no file.
[WsbxAccountRights]::StoreSecret('DefaultPassword', $Password)
$Password = $null
$winlogon = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
Remove-ItemProperty -LiteralPath $winlogon -Name 'DefaultPassword', 'AutoLogonCount' -ErrorAction SilentlyContinue
Set-Reg $winlogon 'AutoAdminLogon' '1'
Set-Reg $winlogon 'DefaultUserName' $User
Set-Reg $winlogon 'DefaultDomainName' $env:COMPUTERNAME
# A desktop that stays in view: no first sign-in animation or privacy questions, no lock screen, the display never turns
# off and needs no sign-in to come back, no OneDrive client asking for an account (the stories bring their own sync).
Set-Reg 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' 'EnableFirstLogonAnimation' 0 'DWord'
Set-Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\OOBE' 'DisablePrivacyExperience' 1 'DWord'
Set-Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Personalization' 'NoLockScreen' 1 'DWord'
Set-Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\OneDrive' 'DisableFileSyncNGSC' 1 'DWord'
Set-Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\CloudContent' 'DisableWindowsConsumerFeatures' 1 'DWord'
foreach ($setting in 'monitor-timeout-ac', 'standby-timeout-ac', 'hibernate-timeout-ac') { Native powercfg.exe @('/change', $setting, '0') | Out-Null }
Native powercfg.exe @('/setacvalueindex', 'SCHEME_CURRENT', 'SUB_NONE', 'CONSOLELOCK', '0') | Out-Null
Native powercfg.exe @('/setactive', 'SCHEME_CURRENT') | Out-Null
# The PC console opens with the sign-in and shows, live, what the tests run on this computer (feed: see pcview.ps1).
$Feed = Join-Path $Root 'feed'
New-Item -ItemType Directory -Force -Path $Feed | Out-Null
# conhost.exe gives it a classic console window whatever the default terminal app is, so it can place itself.
Set-Reg 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' 'WinSandboxConsole' ('"' + (Join-Path $env:SystemRoot 'System32\conhost.exe') + '" "' + (Join-Path $PSHOME 'powershell.exe') + '" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "' + (Join-Path $Bin 'pcview.ps1') + '"')
$signedIn = [bool](Get-Process explorer -IncludeUserName -ErrorAction SilentlyContinue | Where-Object { $_.UserName -like ('*\' + $User) })

# Proxy and env defaults for the whole machine. The Dev Proxy root is public material: it lies where every user can read
# it, because the Azure CLI (REQUESTS_CA_BUNDLE) and Node (NODE_EXTRA_CA_CERTS) take it as a file, not from the store.
$escaped = $ProxyUrl
Native netsh.exe @('winhttp', 'set', 'proxy', $escaped) | Out-Null
Set-Reg 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings' 'ProxyEnable' 1 'DWord'
Set-Reg 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings' 'ProxyServer' $ProxyUrl 'String'
Set-Reg 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings' 'ProxyOverride' 'localhost;127.0.0.1;*.local' 'String'

$machineEnv = @{
  HTTP_PROXY = $ProxyUrl
  HTTPS_PROXY = $ProxyUrl
  NO_PROXY = '127.0.0.1,localhost,::1'
  NODE_USE_ENV_PROXY = '1'
  REQUESTS_CA_BUNDLE = $RootCertFile
  NODE_EXTRA_CA_CERTS = $RootCertFile
}
foreach ($kv in $machineEnv.GetEnumerator()) {
  [Environment]::SetEnvironmentVariable($kv.Key, $kv.Value, 'Machine')
}

# Trust the Dev Proxy root for all machine contexts; the cert is host-exported per sandbox and never shipped in the image.
$cert = $RootCertFile
$import = Native certutil.exe @('-addstore', '-f', 'root', $cert)
if ($import.exit -ne 0) { throw "cert import failed: $($import.output)" }

# Store the sandbox persona and connection details for the host.
$result = [ordered]@{
  user = $User
  role = $Role
  persona = $Persona
  proxy = $ProxyUrl
  machine_env = $machineEnv
  certificate = $cert
}
$result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $State 'persona.json') -Encoding UTF8
$result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Secrets 'persona.json') -Encoding UTF8
# For the host: is the person signed in already? If not, Windows has to start once more (sandbox.py restarts it).
[pscustomobject]@{ signedIn = $signedIn } | ConvertTo-Json -Compress
exit 0
