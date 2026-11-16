# ps_baseline.ps1 - run the shipped PowerShell scanner on C:\ and dump a comparable summary.
#
# Purpose: this is the A/B baseline. Never compare a C# scan against a historical
# number from a different moment - the disk changes. Run both in the same session.
#
# Writes: ..\benchmark\scan-C-ps.txt
# Must run elevated (otherwise the 23+ protected branches come back denied).

$ErrorActionPreference = 'Stop'

# 归档到 tools\archive 之后要往上两级才是仓库根（原位置在 tools\ 下）
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$outFile  = Join-Path $repoRoot 'benchmark\scan-C-ps.txt'
$scanLib  = Join-Path (Split-Path -Parent $repoRoot) 'diskwatch\lib\Dw.Scan2.ps1'

if (-not (Test-Path $scanLib)) {
    Write-Host "[!] scanner not found: $scanLib"
    exit 1
}

. $scanLib
if (-not (Initialize-DwScanner2)) {
    Write-Host "[!] Initialize-DwScanner2 failed"
    exit 2
}

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$r  = [DwScan2.Scanner]::Run('C:\', $null, 0, 16, 4096, $true, $false)
$sw.Stop()

$gb = 1024 * 1024 * 1024
$lines = @(
    'root      = C:\'
    ('dirs      = {0}   (denied-paths {1})' -f $r.Dirs.Count, $r.DeniedPaths.Count)
    ('enum      = {0:F1} ms' -f $r.EnumMs)
    ('alloc-ms  = {0:F1} ms' -f $r.AllocMs)
    ('wall      = {0:F1} ms' -f $sw.Elapsed.TotalMilliseconds)
    ('alloc     = {0} B  ({1:F1} GB)' -f $r.RootAlloc, ($r.RootAlloc / $gb))
    ('size      = {0} B  ({1:F1} GB)' -f $r.RootSize, ($r.RootSize / $gb))
    ('link      = {0} B' -f $r.LinkBytes)
    ('files     = {0}' -f $r.TotalFiles)
    ('fast/handle/suspect = {0}/{1}/{2}' -f $r.FastFiles, $r.HandleFiles, $r.SuspectFiles)
    ('threads   = {0}' -f $r.Threads)
)

$lines | Set-Content -Path $outFile -Encoding UTF8
$lines | Write-Host
exit 0
