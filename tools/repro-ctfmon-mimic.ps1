#requires -Version 5.1
<#
.SYNOPSIS
    严格对照（每轮归零）的通用跑批器：按给定的配置列表跑，量 ctfmon 增量。

.DESCRIPTION
    和 repro-ctfmon-ctl.ps1 同一套判据，但被测对象由 -Configs 指定，
    专用于「官方 SDK 的 WinForms 控件为什么 0 涨」这个二分。

    被测程序自己不点击，点击由程序内部完成（SdkProbe 自带）。
    每轮：杀 ctfmon（系统自己拉起来，约 25 MB）→ 起步采样 → 跑一轮 → 结束采样。
    不归零的对照没有意义：ctfmon 的工作集不线性累积，同一份代码在不同水位
    表现完全不同（30.6 MB 时 control 涨 +3、raw 涨 0；归零后 control +0.4、raw +2.8）。

    需要管理员：Stop-Process ctfmon 普通权限 Access denied。

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\repro-ctfmon-mimic.ps1 -Rounds 3
#>
param(
    [int]$Rounds = 3,
    [string]$ProbeExe = "$env:TEMP\panz-sdk-probe\bin\Release\net10.0-windows\SdkProbe.exe",
    [string]$Page = "$env:TEMP\panz-page-real.html",
    [string]$ReportPath = "$env:TEMP\panz-mimic-report.txt"
)

$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host "需要管理员权限（Stop-Process ctfmon 普通权限 Access denied）。" -ForegroundColor Red
    exit 2
}

foreach ($p in @($ProbeExe, $Page)) {
    if (-not (Test-Path -LiteralPath $p)) { Write-Host "缺文件：$p" -ForegroundColor Red; exit 2 }
}

$script:lines = New-Object System.Collections.Generic.List[string]
function Log([string]$t) {
    Write-Host $t
    $script:lines.Add($t)
}

function Get-Ctfmon {
    $rows = @()
    foreach ($r in @(Get-CimInstance -ClassName Win32_PerfFormattedData_PerfProc_Process `
            -Filter "Name LIKE 'ctfmon%'" -ErrorAction SilentlyContinue)) {
        $rows += [pscustomobject]@{ Pid = [int]$r.IDProcess; WsMb = [math]::Round($r.WorkingSet / 1MB, 1) }
    }
    if ($rows.Count -eq 0) { return [pscustomobject]@{ Key = 'none'; WsMb = -1 } }
    $rows = @($rows | Sort-Object Pid)
    return [pscustomobject]@{
        Key  = ($rows | ForEach-Object { $_.Pid }) -join ','
        WsMb = ($rows | Measure-Object -Property WsMb -Sum).Sum
    }
}

function Reset-Ctfmon {
    foreach ($p in @(Get-Process ctfmon -ErrorAction SilentlyContinue)) {
        try { $p.Kill(); $p.WaitForExit(4000) | Out-Null } catch { }
    }
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 300
        if (@(Get-Process ctfmon -ErrorAction SilentlyContinue).Count -gt 0) { break }
    }
    Start-Sleep -Milliseconds 2500
    return (Get-Ctfmon)
}

# ---------------------------------------------------------------- 被测配置
# control      : WinForms 控件本体，已知 +0.3~0.5，作参照
# base         : 裸 API 挂 Panel，和控件结构最接近，但没有任何多余调用（+2.8）
# transparent  : 只给 host 窗口加 WS_EX_TRANSPARENT —— 控件 CreateParams 里就是这么干的，
#                也是两者窗口样式的唯一差异（控件 ex=0x20，Panel ex=0x10000）
# transparent+f: 再加上建完 controller 就 MoveFocus（控件 OnGotFocus 里做的事）
#
# 已经排除过的（各跑 3 轮，全是 2.8）：ZoomFactor / DefaultBackgroundColor /
# AllowExternalDrop / 三个事件订阅 / 默认 UDF / movefocus / focusnav。

$page = (Resolve-Path -LiteralPath $Page).Path
$outFile = "$env:TEMP\panz-mimic-probe.txt"

$configs = @(
    @{ Name = 'base';           Args = @('--rawchild', $page, $outFile) }
    @{ Name = 'transparent+f';  Args = @('--rawchild', '--mimic=transparent,movefocus', $page, $outFile) }
)

Log "=== 控件 vs 裸 API 二分（每轮归零） ==="
Log ("rounds per config = {0}   page = {1}" -f $Rounds, $page)
Log ""

$results = @()

foreach ($c in $configs) {
    Log ("--- {0} ---" -f $c.Name)
    for ($i = 1; $i -le $Rounds; $i++) {
        $start = Reset-Ctfmon
        $proc = Start-Process -FilePath $ProbeExe -ArgumentList $c.Args -PassThru
        if (-not $proc.WaitForExit(90000)) { try { $proc.Kill() } catch { } }
        Start-Sleep -Milliseconds 400
        $end = Get-Ctfmon

        $delta = [math]::Round($end.WsMb - $start.WsMb, 1)
        $crashed = ($start.Key -ne 'none' -and $end.Key -ne 'none' -and $start.Key -ne $end.Key)

        # 页面侧证据：点着了没。没有这行就无法区分「没泄漏」和「没点着」。
        $pageLine = ''
        if (Test-Path -LiteralPath $outFile) {
            $hit = Select-String -LiteralPath $outFile -Pattern '^page = ' | Select-Object -Last 1
            $err = Select-String -LiteralPath $outFile -Pattern '^ERR ' | Select-Object -Last 1
            if ($hit) { $pageLine = $hit.Line.Substring(7) } elseif ($err) { $pageLine = $err.Line }
        }

        $results += [pscustomobject]@{
            Config = $c.Name; Round = $i; StartWs = $start.WsMb; EndWs = $end.WsMb
            Delta = $delta; Crashed = $crashed; Page = $pageLine
        }

        $dTxt = if ($delta -gt 0) { '+' + $delta.ToString('0.0') } elseif ($delta -lt 0) { $delta.ToString('0.0') } else { '0' }
        $crashTxt = if ($crashed) { '  <== 崩了' } else { '' }
        Log ("  {0}: {1,6:N1} -> {2,6:N1}  ({3})  {4}{5}" -f `
            $i, $start.WsMb, $end.WsMb, $dTxt, $pageLine, $crashTxt)
    }
    Log ""
}

Log "=== 汇总 ==="
Log ("{0,-10} {1,6} {2,10} {3,10} {4,10} {5}" -f 'config', 'rounds', 'avgDelta', 'minDelta', 'maxDelta', 'crashes')
foreach ($g in ($results | Group-Object Config)) {
    $d = @($g.Group | ForEach-Object { $_.Delta })
    $avg = [math]::Round((($d | Measure-Object -Average).Average), 1)
    $min = ($d | Measure-Object -Minimum).Minimum
    $max = ($d | Measure-Object -Maximum).Maximum
    $crashes = @($g.Group | Where-Object { $_.Crashed }).Count
    Log ("{0,-10} {1,6} {2,10:N1} {3,10:N1} {4,10:N1} {5}" -f $g.Name, $g.Count, $avg, $min, $max, $crashes)
}

$script:lines | Set-Content -LiteralPath $ReportPath -Encoding UTF8
"done $(Get-Date -Format 'HH:mm:ss')" | Set-Content -LiteralPath "$ReportPath.done" -Encoding UTF8
