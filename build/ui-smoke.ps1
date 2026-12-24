<#
.SYNOPSIS
  Runs the BrowseDesk smoke test in one fixed, self-cleaning test environment, on a hidden desktop.

.DESCRIPTION
  Everything lives under one folder (default %TEMP%\browsedesk-ui-smoke):

    build\   the app, built here (never the bin folder of a copy you have open)
    run\     the last run: a throw-away browser profile (data\), the test page, result.json and screenshots

  BrowseDesk runs on a desktop of its own: its windows never show on your screen, never take the focus and get no
  taskbar button. The run plays a test tone in a page and captures it while the tab is muted (as MiniStream's
  "only on the speakers" does), loads a test extension and uBlock Origin Lite (from GitHub), and takes screenshots.
  The audio engine runs on this PC only; nothing reaches the speakers. The profile is removed afterwards; -Clean removes everything.

.EXAMPLE
  .\build\ui-smoke.ps1
  .\build\ui-smoke.ps1 -SkipBuild -Keep
  .\build\ui-smoke.ps1 -Clean
#>
param(
    [ValidateSet('Dark', 'Light', 'System')][string]$Theme = 'Dark',
    [switch]$SkipBuild,
    # Keep the browser profile of the run (to look at it).
    [switch]$Keep,
    [switch]$Clean,
    [string]$Root = (Join-Path $env:TEMP 'browsedesk-ui-smoke'),
    [int]$TimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent

if ($Clean) {
    if (Test-Path $Root) { Remove-Item $Root -Recurse -Force }
    Write-Output "Removed $Root"
    return
}

$build = Join-Path $Root 'build'
$run = Join-Path $Root 'run'

# ---- build -------------------------------------------------------------------------------
if (-not $SkipBuild) {
    $output = dotnet build (Join-Path $repoRoot 'src\BrowseDesk.App\BrowseDesk.App.csproj') -c Debug -o $build --nologo -v q 2>&1
    if ($LASTEXITCODE -ne 0) {
        $output | Select-String -Pattern ' error ' | Select-Object -First 20 | ForEach-Object { Write-Output $_.Line }
        Write-Output 'FAILED: build'
        exit 1
    }
}
$exe = Join-Path $build 'BrowseDesk.exe'

if (Test-Path $run) { Remove-Item $run -Recurse -Force }
New-Item -ItemType Directory $run | Out-Null
# The run starts with the chosen theme and a few favorites (settings.json in its own data folder).
$themeNumber = @{ System = 0; Light = 1; Dark = 2 }[$Theme]
New-Item -ItemType Directory (Join-Path $run 'data') | Out-Null
@"
{ "Theme": $themeNumber, "MiniStreamPanelOpen": true, "Favorites": [
  { "Title": "YouTube", "Url": "https://www.youtube.com/" },
  { "Title": "MiniDesk", "Url": "http://minidesk.test/" },
  { "Title": "A favorite with a very long name that is cut off", "Url": "https://example.org/" }
] }
"@ | Set-Content -Encoding UTF8 (Join-Path $run 'data\settings.json')
$started = Get-Date

# ---- run on a hidden desktop --------------------------------------------------------------
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class SmokeDesktop
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr devMode, int flags, uint access, IntPtr attributes);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, string commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, int flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation info);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static IntPtr _desktop;

    /// <summary>Starts the command line on the desktop <paramref name="name"/> (made when missing); returns its process id. The desktop stays open until <see cref="Close"/>.</summary>
    public static int Start(string name, string application, string commandLine, string directory)
    {
        _desktop = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000u /* GENERIC_ALL */, IntPtr.Zero);
        if (_desktop == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        var startup = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)), lpDesktop = name };
        ProcessInformation info;
        if (!CreateProcess(application, commandLine, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, directory, ref startup, out info))
            throw new System.ComponentModel.Win32Exception();
        CloseHandle(info.hThread);
        CloseHandle(info.hProcess);
        return info.dwProcessId;
    }

    /// <summary>Closes the desktop once the run is over (closing it earlier can stop the process from starting).</summary>
    public static void Close()
    {
        if (_desktop != IntPtr.Zero) CloseDesktop(_desktop);
        _desktop = IntPtr.Zero;
    }
}
'@
$smokeId = [SmokeDesktop]::Start('BrowseDeskSmoke', $exe, "`"$exe`" --ui-smoke `"$run`"", $build)
$process = Get-Process -Id $smokeId
Add-Type -Namespace SmokeFocus -Name Native -MemberDefinition @'
[DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
'@
# The focus must never move to the test run: checked while it runs.
$tookFocus = $false
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while (-not $process.WaitForExit(250)) {
    $focusPid = [uint32]0
    [void][SmokeFocus.Native]::GetWindowThreadProcessId([SmokeFocus.Native]::GetForegroundWindow(), [ref]$focusPid)
    if ($focusPid -eq $smokeId) { $tookFocus = $true }
    if ((Get-Date) -gt $deadline) {
        $process.Kill()
        Write-Output "TIMEOUT after $TimeoutSeconds s (BrowseDesk was stopped)."
        break
    }
}
# WebView2's browser processes end shortly after BrowseDesk; wait so the profile can be removed.
Start-Sleep -Seconds 2
[SmokeDesktop]::Close()

# ---- report ------------------------------------------------------------------------------
$resultFile = Join-Path $run 'result.json'
$failed = $true
if (Test-Path $resultFile) {
    $result = Get-Content $resultFile -Raw -Encoding UTF8 | ConvertFrom-Json
    $failed = -not $result.ok -or $tookFocus
    Get-Content $resultFile -Encoding UTF8 | ForEach-Object { Write-Output "  $_" }
}
else {
    Write-Output "FAILED: no result.json in $run"
}
if ($tookFocus) { Write-Output 'FAILED: the test run took the focus from your work.' }
$seconds = [int]((Get-Date) - $started).TotalSeconds
Write-Output ("{0} in {1} s. Screenshots and result: {2}" -f $(if ($failed) { 'FAILED' } else { 'OK' }), $seconds, $run)

if (-not $Keep) {
    Remove-Item (Join-Path $run 'data') -Recurse -Force -ErrorAction SilentlyContinue
}
if ($failed) { exit 1 }
