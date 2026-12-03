# Publishes the folder the user copies and runs:
#
#   publish\WUDriverKit.exe        the app          (start this)
#   publish\WUDriverKit.Cli.exe    the CLI
#   publish\WUDriverKit\           everything else: the runtime, the DLLs, Logs\
#
# The two top-level exes are copies of the published ones whose embedded path to the main DLL is changed from
# "WUDriverKit.dll" to "WUDriverKit\WUDriverKit.dll". A .NET exe finds its DLL, and beside it the runtime, through that
# relative path, so the pair can be copied anywhere together (a shortcut cannot: it stores an absolute path).
# Measured 2026-09-21: both start from there and load hostfxr/coreclr from the subfolder; logs stay in WUDriverKit\Logs.
#
# publish\Library holds the user's libraries and is never touched.
# -Version stamps both exes (the release workflow passes the tag's version); without it the projects' own Version is used.
param(
    [string]$Output = (Join-Path $PSScriptRoot 'publish'),
    [string]$Version = ''
)

$ErrorActionPreference = 'Stop'
$folder = Join-Path $Output 'WUDriverKit'

# Only a copy started from the output folder locks its files; one running from another copy (F:\WUDriverKit) does not.
# A process whose path cannot be read (elevated, seen from a normal shell) is counted as running from here.
$outputFull = [IO.Path]::GetFullPath($Output).TrimEnd('\') + '\'
$running = Get-Process WUDriverKit, WUDriverKit.Cli -ErrorAction SilentlyContinue |
    Where-Object { -not $_.Path -or $_.Path.StartsWith($outputFull, [StringComparison]::OrdinalIgnoreCase) }
if ($running) { throw "WUDriverKit is open (pid $($running.Id -join ', ')). Close it first; publishing over a running exe fails with 'access denied'." }

$versionArgs = @()
if ($Version) { $versionArgs = @("-p:Version=$Version") }

dotnet publish (Join-Path $PSScriptRoot 'src\WUDriverKit.App') -c Release -o $folder --nologo -v q @versionArgs
if ($LASTEXITCODE -ne 0) { throw 'Publishing the app failed.' }
dotnet publish (Join-Path $PSScriptRoot 'src\WUDriverKit') -c Release -o $folder --nologo -v q @versionArgs
if ($LASTEXITCODE -ne 0) { throw 'Publishing the CLI failed.' }

function New-Launcher([string]$name) {
    $bytes = [IO.File]::ReadAllBytes((Join-Path $folder "$name.exe"))
    $old = [Text.Encoding]::UTF8.GetBytes("$name.dll")
    $new = [Text.Encoding]::UTF8.GetBytes("WUDriverKit\$name.dll")
    # The path sits in a 1024-byte slot: the DLL name, then zeros. Exactly one such place is expected.
    $found = @()
    for ($i = 1; $i -le $bytes.Length - $old.Length - 1; $i++) {
        if ($bytes[$i] -ne $old[0] -or $bytes[$i - 1] -ne 0 -or $bytes[$i + $old.Length] -ne 0) { continue }
        $same = $true
        for ($j = 1; $j -lt $old.Length; $j++) { if ($bytes[$i + $j] -ne $old[$j]) { $same = $false; break } }
        if ($same) { $found += $i }
    }
    if ($found.Count -ne 1) { throw "$name.exe: expected one embedded '$name.dll' path, found $($found.Count). The .NET host layout may have changed; the top-level exe was not written." }
    $free = 0
    for ($k = $found[0] + $old.Length; $k -lt $bytes.Length -and $bytes[$k] -eq 0; $k++) { $free++ }
    if ($new.Length - $old.Length -ge $free) { throw "$name.exe: no room for the longer path." }
    [Array]::Copy($new, 0, $bytes, $found[0], $new.Length)
    [IO.File]::WriteAllBytes((Join-Path $Output "$name.exe"), $bytes)
}

New-Launcher 'WUDriverKit'
New-Launcher 'WUDriverKit.Cli'

# Proof that the pair works, not just that it was written.
$help = & (Join-Path $Output 'WUDriverKit.Cli.exe') help 2>&1
if ($LASTEXITCODE -ne 0 -or -not ($help -join "`n").Contains('Usage:')) { throw 'The top-level WUDriverKit.Cli.exe does not start.' }

Write-Host "Published:"
Write-Host "  $(Join-Path $Output 'WUDriverKit.exe')"
Write-Host "  $(Join-Path $Output 'WUDriverKit.Cli.exe')"
Write-Host "  $folder\   ($((Get-ChildItem $folder -Recurse -File).Count) files)"
