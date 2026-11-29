#requires -Version 5.1
<#
.SYNOPSIS
    严格对照：每轮先把 ctfmon 杀掉让它自己重启（归零），再从同一个起点量一次。

.DESCRIPTION
    为什么需要这个脚本：ctfmon 的工作集不线性累积、会自己波动回收。同一份代码
    低水位连跑 3 轮 0 涨、高水位跑一轮 +5，崩溃阈值从 36 MB 到 170 MB 都见过。
    所以「某配置 0 涨」不能当结论 —— 必须每轮从同一个零位起步。

    每轮流程：
      1. Stop-Process ctfmon（系统会在 1~2 秒内自己拉起来，新 PID、工作集约 25 MB）
      2. 等新进程稳定
      3. 起步采样
      4. 跑一轮被测程序
      5. 结束采样，算增量；PID 变了就记一次崩

    被测的几组（同一个页面、同一个点击动作）：
      panz        Panz 本体（外部点任务栏 → 点正文 → 关闭）
      sdk-raw     微软官方 SDK 裸 API，controller 挂在 Form 的顶层 HWND 上
      sdk-child   同上，但挂在 Panel（WS_CHILD 子窗口）上
      sdk-ctl     微软官方 SDK 的 WinForms 控件
      aot-spike   WebView2Aot 的最小宿主

    需要管理员：Stop-Process 对 ctfmon 普通权限是 Access denied。

.PARAMETER Rounds
    每组跑几轮。默认 5。

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\repro-ctfmon-ctl.ps1 -Rounds 5
#>
param(
    [int]$Rounds = 5,
    # 只跑指定的组（名字见下面的 $targets）。空 = 全跑。
    # 名字不能叫 -Targets：PowerShell 变量名不区分大小写，会跟下面的 $targets 数组撞车。
    [string[]]$Only = @(),
    [string]$PanzExe = "$PSScriptRoot\..\src\Panz.App\bin\Release\net10.0\win-x64\publish\Panz.exe",
    [string]$SpikeExe = "$PSScriptRoot\..\spike\S2-ControllerCycle\bin\Release\net10.0\win-x64\PanzS2ControllerCycle.exe",
    [string]$SdkProbeExe = "$env:TEMP\panz-sdk-probe\bin\Release\net10.0-windows\SdkProbe.exe",
    [string]$Page = "$env:TEMP\panz-page-real.html",
    [string]$DataDir = "$env:TEMP\panz-ctfmon-20261129-194156",
    [string]$ReportPath = "$env:TEMP\panz-ctl-report.txt"
)

$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------- 前置

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host "需要管理员权限（Stop-Process ctfmon 普通权限 Access denied）。" -ForegroundColor Red
    exit 2
}

foreach ($p in @($PanzExe, $SpikeExe, $SdkProbeExe, $Page)) {
    if (-not (Test-Path -LiteralPath $p)) { Write-Host "缺文件：$p" -ForegroundColor Red; exit 2 }
}

$script:lines = New-Object System.Collections.Generic.List[string]
function Log([string]$t) {
    Write-Host $t
    $script:lines.Add($t)
}

# ---------------------------------------------------------------- 点击（和 repro 脚本同一套）

Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class CtlNav
{
    [StructLayout(LayoutKind.Sequential)] public struct RC { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] public struct PT { public int X, Y; }

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string c, string n);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RC r);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(PT p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint f);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);

    public static void Dpi() { try { SetProcessDPIAware(); } catch { } }
    public static IntPtr FindPanz() { return FindWindowW("PanzMainWindow", null); }
    public static bool Vis(IntPtr h) { return IsWindowVisible(h); }
    public static IntPtr Fore() { return GetForegroundWindow(); }
    public static int ForePid() { uint p; GetWindowThreadProcessId(GetForegroundWindow(), out p); return (int)p; }
    public static bool ForeSet(IntPtr h) { return SetForegroundWindow(h); }
    public static bool Close(IntPtr h) { return PostMessageW(h, 0x0010, IntPtr.Zero, IntPtr.Zero); }
    static string ClassOf(IntPtr h) { var sb = new StringBuilder(256); GetClassNameW(h, sb, sb.Capacity); return sb.ToString(); }

    static void ClickXY(int x, int y)
    {
        SetCursorPos(x, y);
        System.Threading.Thread.Sleep(110);
        mouse_event(0x0002, 0, 0, 0, IntPtr.Zero);
        System.Threading.Thread.Sleep(60);
        mouse_event(0x0004, 0, 0, 0, IntPtr.Zero);
    }

    public static string ClickBody(IntPtr h)
    {
        RC r; if (!GetWindowRect(h, out r)) return "fail";
        int x = (r.L + r.R) / 2, y = (r.T + r.B) / 2;
        ClickXY(x, y);
        return x + "," + y;
    }

    public static string ClickTaskbarBlank()
    {
        IntPtr tb = FindWindowW("Shell_TrayWnd", null);
        if (tb == IntPtr.Zero) return "";
        RC r; if (!GetWindowRect(tb, out r)) return "";
        int y = r.T + (r.B - r.T) / 2;
        for (int pass = 0; pass < 2; pass++)
        {
            for (int x = r.R - 380; x > r.L + 160; x -= 6)
            {
                PT pt; pt.X = x; pt.Y = y;
                IntPtr w = WindowFromPoint(pt);
                if (w == IntPtr.Zero) continue;
                if (GetAncestor(w, 2) != tb) continue;
                string c = ClassOf(w);
                if (c.Equals("TrayNotifyWnd", StringComparison.OrdinalIgnoreCase)) continue;
                if (c.IndexOf("MSTaskList", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (c.IndexOf("Button", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (pass == 0 && !c.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase)) continue;
                ClickXY(x, y);
                return x + "," + y + "," + c;
            }
        }
        return "";
    }
}
'@
[CtlNav]::Dpi()

# ---------------------------------------------------------------- ctfmon 采样与归零

function Get-Ctfmon {
    $rows = @()
    $list = Get-CimInstance -ClassName Win32_PerfFormattedData_PerfProc_Process `
        -Filter "Name LIKE 'ctfmon%'" -ErrorAction SilentlyContinue
    foreach ($r in $list) {
        $rows += [pscustomobject]@{
            Pid    = [int]$r.IDProcess
            WsMb   = [math]::Round($r.WorkingSet / 1MB, 1)
            PrivMb = [math]::Round($r.WorkingSetPrivate / 1MB, 1)
        }
    }
    if ($rows.Count -eq 0) { return [pscustomobject]@{ Key = 'none'; WsMb = -1; PrivMb = -1; Text = 'none' } }
    $rows = @($rows | Sort-Object Pid)
    return [pscustomobject]@{
        Key    = ($rows | ForEach-Object { $_.Pid }) -join ','
        WsMb   = ($rows | Measure-Object -Property WsMb -Sum).Sum
        PrivMb = ($rows | Measure-Object -Property PrivMb -Sum).Sum
        Text   = (($rows | ForEach-Object { "pid=$($_.Pid) ws=$($_.WsMb)MB" }) -join ' | ')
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
    # 给新进程一点时间把输入法框架挂完，否则会量到它自己的启动期波动
    Start-Sleep -Milliseconds 2500
    return (Get-Ctfmon)
}

# ---------------------------------------------------------------- 一轮：Panz

function Invoke-PanzRound {
    $proc = Start-Process -FilePath $PanzExe -ArgumentList @('--data-dir', $DataDir, '--no-elevate') -PassThru
    $hwnd = [IntPtr]::Zero
    $deadline = (Get-Date).AddSeconds(25)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
        if ($proc.HasExited) { break }
        $h = [CtlNav]::FindPanz()
        if ($h.ToInt64() -ne 0 -and [CtlNav]::Vis($h)) { $hwnd = $h; break }
    }
    if ($hwnd.ToInt64() -eq 0) {
        if (-not $proc.HasExited) { try { $proc.Kill() } catch { } }
        return 'no-window'
    }

    Start-Sleep -Milliseconds 3500
    [void][CtlNav]::ForeSet($hwnd)
    Start-Sleep -Milliseconds 400

    $tb = [CtlNav]::ClickTaskbarBlank()
    Start-Sleep -Milliseconds 800
    $blur = [CtlNav]::ForePid() -ne $proc.Id

    [void][CtlNav]::ClickBody($hwnd)
    Start-Sleep -Milliseconds 800
    $focus = [CtlNav]::ForePid() -eq $proc.Id
    Start-Sleep -Milliseconds 1200

    [void][CtlNav]::Close($hwnd)
    if (-not $proc.WaitForExit(12000)) { try { $proc.Kill() } catch { } }
    Start-Sleep -Milliseconds 800

    return ("tb={0} blur={1} focus={2}" -f ($(if ($tb) { 'ok' } else { 'none' })), $blur, $focus)
}

# ---------------------------------------------------------------- 一轮：外部程序自己跑完

function Invoke-ToolRound {
    param([string]$Exe, [string[]]$Arguments, [int]$TimeoutSec = 90)
    $proc = Start-Process -FilePath $Exe -ArgumentList $Arguments -PassThru
    if (-not $proc.WaitForExit($TimeoutSec * 1000)) {
        try { $proc.Kill() } catch { }
        return 'timeout'
    }
    return 'ok'
}

# ---------------------------------------------------------------- 主循环

$page = (Resolve-Path -LiteralPath $Page).Path
$sdkOut = "$env:TEMP\panz-ctl-sdk.txt"

$targets = @(
    @{ Name = 'panz';      Kind = 'panz' },
    @{ Name = 'sdk-raw';   Kind = 'tool'; Exe = $SdkProbeExe; Args = @('--raw', $page, $sdkOut) },
    @{ Name = 'sdk-child'; Kind = 'tool'; Exe = $SdkProbeExe; Args = @('--rawchild', $page, $sdkOut) },
    @{ Name = 'sdk-ctl';   Kind = 'tool'; Exe = $SdkProbeExe; Args = @($page, $sdkOut) },
    @{ Name = 'aot-spike'; Kind = 'tool'; Exe = $SpikeExe;  Args = @('--page', $page, '--rounds', '0', '--log', "$env:TEMP\panz-ctl-spike.log", '--userdata', "$env:TEMP\panz-s2-udf") }
)

if ($Only.Count -gt 0) {
    # -File 传参时 "panz,sdk-ctl" 进来是**一个字符串**（-File 模式不按逗号拆），
    # 所以这里自己拆开再比。直接按元素比会一个都匹配不上。
    $Only = @((($Only -join ',') -split ',') |
        ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $targets = @($targets | Where-Object { $Only -contains $_.Name })
    if ($targets.Count -eq 0) { Log ("没有匹配的组：{0}" -f ($Only -join ',')); exit 2 }
}

Log "=== ctfmon 严格对照（每轮归零） ==="
Log ("rounds per target = {0}   page = {1}" -f $Rounds, $page)
Log ""

$results = @()

foreach ($t in $targets) {
    Log ("--- {0} ---" -f $t.Name)
    for ($i = 1; $i -le $Rounds; $i++) {
        $start = Reset-Ctfmon
        $note = if ($t.Kind -eq 'panz') { Invoke-PanzRound } else { Invoke-ToolRound -Exe $t.Exe -Arguments $t.Args }
        $end = Get-Ctfmon

        $delta = [math]::Round($end.WsMb - $start.WsMb, 1)
        $crashed = ($start.Key -ne 'none' -and $end.Key -ne 'none' -and $start.Key -ne $end.Key)

        $rec = [pscustomobject]@{
            Target  = $t.Name
            Round   = $i
            StartWs = $start.WsMb
            EndWs   = $end.WsMb
            Delta   = $delta
            Crashed = $crashed
            Note    = $note
        }
        $results += $rec

        # 正负号自己拼。.NET 复合格式里 {3,+0.0} 的逗号是对齐分隔符，对齐值必须是整数，
        # 写成 {3,+0.0;-0.0;0} 会直接抛 FormatException（第一版就栽在这）。
        $dTxt = if ($delta -gt 0) { '+' + $delta.ToString('0.0') }
                elseif ($delta -lt 0) { $delta.ToString('0.0') }
                else { '0' }
        $crashTxt = if ($crashed) { '  <== ctfmon 崩了' } else { '' }
        Log ("  {0}: {1,6:N1} -> {2,6:N1}  ({3})  {4}{5}" -f `
            $i, $start.WsMb, $end.WsMb, $dTxt, $note, $crashTxt)
    }
    Log ""
}

Log "=== 汇总 ==="
Log ("{0,-10} {1,-6} {2,10} {3,10} {4,10} {5}" -f 'target', 'rounds', 'avgDelta', 'minDelta', 'maxDelta', 'crashes')
foreach ($g in ($results | Group-Object Target)) {
    $d = @($g.Group | ForEach-Object { $_.Delta })
    $avg = [math]::Round((($d | Measure-Object -Average).Average), 1)
    $min = ($d | Measure-Object -Minimum).Minimum
    $max = ($d | Measure-Object -Maximum).Maximum
    $crashes = @($g.Group | Where-Object { $_.Crashed }).Count
    Log ("{0,-10} {1,-6} {2,10:N1} {3,10:N1} {4,10:N1} {5}" -f $g.Name, $g.Count, $avg, $min, $max, $crashes)
}

Log ""
Log "报告：$ReportPath"
$script:lines | Set-Content -LiteralPath $ReportPath -Encoding UTF8

# 完成标记：提权进程是另一个会话，外面拿不到它的 PID，靠这个文件判断跑完了
"done $(Get-Date -Format 'HH:mm:ss')" | Set-Content -LiteralPath "$ReportPath.done" -Encoding UTF8
