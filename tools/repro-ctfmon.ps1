#requires -Version 5.1
<#
.SYNOPSIS
    复现 ctfmon 崩溃：启动 Panz → 点任务栏空白处（失焦）→ 点标题栏（聚焦）→ 点关闭，重复 N 轮。

.DESCRIPTION
    判据只有一条：ctfmon 的 PID（+ 进程启动时间）变了 = 崩过。
    不能用事件日志 —— WER 对同一进程的重复崩溃有节流，每崩 3 次才记 1 条，
    2026-11-29 之前所有「12/24 轮」的数据都被这个坑骗过。

    每轮记 4 个采样点：启动前 / 失焦后 / 聚焦后 / 关闭后。
    PID 在哪个区间变化，崩溃就发生在那个动作上。

    内存同时记两个数：
      WS       物理工作集（WorkingSet64）。2026-11-29 量到的崩溃线是 36–42 MB，历史数据都是这个口径。
      WSPriv   专用工作集（WorkingSetPrivate）。任务管理器「内存」列就是它，以后对外报这个。

.PARAMETER Rounds
    轮数。用户要的流程是 3 轮 —— 观察第 3 轮聚焦时是否崩。

.PARAMETER DataDir
    测试数据目录。默认 %TEMP%\panz-ctfmon-<时间戳>，正式数据一个字节都不碰。

.PARAMETER DbSource
    可选：把某个 panz.db 复制进测试目录当探针库。默认找 %LOCALAPPDATA%\Winshir\Panz\panz.db。
    空库启动时页面几乎没有内容，泄漏量和「完整 dashboard」差一个数量级，所以默认走副本。

.PARAMETER KillExisting
    发现 Panz 已在跑时先杀掉。默认不杀，直接退出 —— 免得把用户正在用的窗口干掉。

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\repro-ctfmon.ps1

.EXAMPLE
    # 从干净状态开始（ctfmon 已经在 36 MB 线上时，第 1 轮就会崩，看不到「第 3 轮」）
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\repro-ctfmon.ps1 -Rounds 5
#>
param(
    [string]$Exe = "$PSScriptRoot\..\src\Panz.App\bin\Release\net10.0\win-x64\publish\Panz.exe",
    [int]$Rounds = 3,
    [string]$DataDir,
    [string]$DbSource,
    [int]$StartWaitMs = 25000,
    [int]$LoadWaitMs = 3500,
    [int]$SampleSettleMs = 1200,
    [ValidateSet('titlebar', 'body')]
    [string]$ClickTarget = 'titlebar',
    [string]$Eval = '',
    [string]$LogPath,
    [switch]$KillExisting
)

$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------- 基础

Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;

public static class PanzNav
{
    [StructLayout(LayoutKind.Sequential)] public struct RC { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] public struct PT { public int X, Y; }

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string name);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RC r);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(PT p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint f);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);

    public static void Dpi() { try { SetProcessDPIAware(); } catch { } }
    public static IntPtr FindPanz() { return FindWindowW("PanzMainWindow", null); }
    public static IntPtr Foreground() { return GetForegroundWindow(); }
    public static bool IsWin(IntPtr h) { return IsWindow(h); }
    public static bool Visible(IntPtr h) { return IsWindowVisible(h); }
    public static bool PostClose(IntPtr h) { return PostMessageW(h, 0x0010, IntPtr.Zero, IntPtr.Zero); }
    public static bool Fore(IntPtr h) { return SetForegroundWindow(h); }
    public static int DpiOf(IntPtr h) { return (int)GetDpiForWindow(h); }

    // 任务栏空白点扫不到时的降级：把桌面推到前台，效果同样是让 Panz 失焦。
    public static bool BlurToDesktop()
    {
        IntPtr desk = FindWindowW("Progman", null);
        if (desk == IntPtr.Zero) desk = FindWindowW("WorkerW", null);
        if (desk == IntPtr.Zero) return false;
        return SetForegroundWindow(desk);
    }

    // 点歪了点到任务按钮会把窗口最小化 —— 下一轮点击前得先恢复，否则点击全落在别处。
    public static void Restore(IntPtr h) { ShowWindow(h, 9); }

    public static int ForePid()
    {
        uint pid;
        GetWindowThreadProcessId(GetForegroundWindow(), out pid);
        return (int)pid;
    }

    static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassNameW(h, sb, sb.Capacity);
        return sb.ToString();
    }
    public static string Class(IntPtr h) { return ClassOf(h); }

    static void ClickXY(int x, int y)
    {
        SetCursorPos(x, y);
        System.Threading.Thread.Sleep(120);
        mouse_event(0x0002, 0, 0, 0, IntPtr.Zero);
        System.Threading.Thread.Sleep(60);
        mouse_event(0x0004, 0, 0, 0, IntPtr.Zero);
    }

    // 标题栏：客户区等于整个窗口（自绘标题栏），顶部 28 CSS px 就是那条。
    // 取水平中点，避开左侧菜单和右侧三个按钮。
    public static string ClickTitleBar(IntPtr h)
    {
        RC r;
        if (!GetWindowRect(h, out r)) return "fail";
        double dpr = GetDpiForWindow(h) / 96.0;
        int x = r.L + (r.R - r.L) / 2;
        int y = r.T + (int)(14 * dpr);
        ClickXY(x, y);
        return x + "," + y;
    }

    // 点窗口正中间 —— 这一下必定落在 WebView 子窗口里。
    // 和点标题栏区分开：标题栏在标准窗口形态下是非客户区，点击根本进不了 WebView，
    // 两件事不能混着比（2026-11-29 差点被这个骗到）。
    public static string ClickBody(IntPtr h)
    {
        RC r;
        if (!GetWindowRect(h, out r)) return "fail";
        int x = (r.L + r.R) / 2;
        int y = (r.T + r.B) / 2;
        ClickXY(x, y);
        return x + "," + y;
    }

    // 关闭按钮：右上角，.tb-win 宽 44 CSS px、标题栏高 28 CSS px → 中心 (右-22, 上+14)。
    public static string ClickCloseBtn(IntPtr h)
    {
        RC r;
        if (!GetWindowRect(h, out r)) return "fail";
        double dpr = GetDpiForWindow(h) / 96.0;
        int x = r.R - (int)(22 * dpr);
        int y = r.T + (int)(14 * dpr);
        ClickXY(x, y);
        return x + "," + y;
    }

    // 任务栏空白：横向任务栏，从右往左扫（跳过最右 380px 的托盘/时钟）。
    //
    // 两遍扫描：第一遍只认外壳自己（类名正好是 Shell_TrayWnd），那是任务栏上真正的空档；
    // 第二遍才退到 MSTaskSwWClass（任务按钮容器）的空白处。
    // 不能图省事只看「不含 TaskList」—— 容器里就是按钮，Panz 自己开着一个窗口时，
    // 那块空白会被它的任务按钮占掉，点下去等于点了最小化（2026-11-29 踩过）。
    //
    // 托盘区必须按类名精确排除：TrayNotifyWnd。**别用 "Tray" 做包含匹配** ——
    // "Shell_TrayWnd" 里也有 Tray，一包含就把整个任务栏都跳过了。
    //
    // skip 用于「点完没失焦，换下一个点重试」。
    // 返回 "x,y,类名"，找不到返回空串。
    public static string ClickTaskbarBlank(int skip)
    {
        IntPtr tb = FindWindowW("Shell_TrayWnd", null);
        if (tb == IntPtr.Zero) return "";
        RC r;
        if (!GetWindowRect(tb, out r)) return "";
        int y = r.T + (r.B - r.T) / 2;
        int seen = 0;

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
                if (seen++ < skip) continue;
                ClickXY(x, y);
                return x + "," + y + "," + c;
            }
        }
        return "";
    }
}
'@

[PanzNav]::Dpi()

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
if (-not $LogPath) { $LogPath = Join-Path $env:TEMP "panz-ctfmon-repro-$stamp.log" }
if (-not $DataDir) { $DataDir = Join-Path $env:TEMP "panz-ctfmon-$stamp" }

function Write-Line {
    param([string]$Text, [string]$Color = 'Gray')
    Write-Host $Text -ForegroundColor $Color
    Add-Content -LiteralPath $LogPath -Value $Text -Encoding UTF8
}

# ---------------------------------------------------------------- ctfmon 采样

function Get-CtfmonSnapshot {
    $rows = @()
    $list = Get-CimInstance -ClassName Win32_PerfFormattedData_PerfProc_Process `
        -Filter "Name LIKE 'ctfmon%'" -ErrorAction SilentlyContinue
    foreach ($r in $list) {
        $rows += [pscustomobject]@{
            Pid    = [int]$r.IDProcess
            WsMb   = [math]::Round($r.WorkingSet / 1MB, 1)
            WsPriv = [math]::Round($r.WorkingSetPrivate / 1MB, 1)
        }
    }
    return $rows
}

# 判据：PID 集合。崩溃后系统会拉起新的 ctfmon，PID 一定变。
# 工作集波动不算 —— 它每轮都涨，那是泄漏本身，不是崩溃。
function Get-CtfmonKey {
    param($Snap)
    if (-not $Snap -or @($Snap).Count -eq 0) { return 'none' }
    return (@($Snap) | Sort-Object Pid | ForEach-Object { $_.Pid }) -join ','
}

function Format-Ctfmon {
    param($Snap)
    if (-not $Snap -or @($Snap).Count -eq 0) { return 'none' }
    return (@($Snap) | Sort-Object Pid | ForEach-Object {
            "pid={0} ws={1}MB priv={2}MB" -f $_.Pid, $_.WsMb, $_.WsPriv
        }) -join ' | '
}

$script:samples = @()

function Add-Sample {
    param([int]$Round, [string]$Stage, [string]$Note = '')
    Start-Sleep -Milliseconds $SampleSettleMs
    # 崩溃后系统拉起新 ctfmon 要一两秒，采到空就等一会儿再采一次；
    # 不能把「空」当成结论 —— 空值会让前后两次比较失去意义。
    $snap = Get-CtfmonSnapshot
    for ($retry = 0; $retry -lt 3 -and @($snap).Count -eq 0; $retry++) {
        Start-Sleep -Milliseconds 1000
        $snap = Get-CtfmonSnapshot
    }
    $key = Get-CtfmonKey $snap
    $prev = if ($script:samples.Count -gt 0) { $script:samples[-1] } else { $null }
    $crashed = $false
    if ($prev -and $prev.Key -ne 'none' -and $key -ne 'none' -and $prev.Key -ne $key) {
        $crashed = $true
    }
    $rec = [pscustomobject]@{
        Round   = $Round
        Stage   = $Stage
        Key     = $key
        Crash   = $crashed
        Text    = (Format-Ctfmon $snap)
        Prev    = $(if ($prev) { $prev.Text } else { '' })
        PrevKey = $(if ($prev) { $prev.Key } else { '' })
        Note    = $Note
    }
    $script:samples += $rec
    $mark = if ($crashed) { '  <== ctfmon 崩了（PID 变了）' } else { '' }
    Write-Line ("  {0,-10} {1}{2}" -f $Stage, $rec.Text, $mark) $(if ($crashed) { 'Red' } else { 'DarkGray' })
    return $rec
}

# ---------------------------------------------------------------- 前置检查

Write-Line ""
Write-Line "=== ctfmon 崩溃复现 ===" 'Cyan'
Write-Line "exe       : $Exe"
Write-Line "rounds    : $Rounds"
Write-Line "data-dir  : $DataDir"
Write-Line "log       : $LogPath"

if (-not (Test-Path -LiteralPath $Exe)) {
    Write-Line "找不到 exe：$Exe" 'Red'
    exit 2
}
$Exe = (Resolve-Path -LiteralPath $Exe).Path

$running = @(Get-Process Panz -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    if ($KillExisting) {
        Write-Line "已有 $($running.Count) 个 Panz，按 -KillExisting 结束" 'Yellow'
        foreach ($p in $running) { try { $p.Kill(); $p.WaitForExit(5000) | Out-Null } catch { } }
        Start-Sleep -Milliseconds 600
    }
    else {
        Write-Line "Panz 已经在跑（$($running.Count) 个进程）。关掉它，或加 -KillExisting 让脚本处理。" 'Red'
        exit 3
    }
}

if (-not (Test-Path -LiteralPath $DataDir)) { New-Item -ItemType Directory -Path $DataDir -Force | Out-Null }
$DataDir = (Resolve-Path -LiteralPath $DataDir).Path

# 探针库：空库启动时页面几乎是空的，泄漏量和完整 dashboard 差一个数量级
$dbTarget = Join-Path $DataDir 'panz.db'
if (-not (Test-Path -LiteralPath $dbTarget)) {
    if (-not $DbSource) { $DbSource = Join-Path $env:LOCALAPPDATA 'Winshir\Panz\panz.db' }
    if (Test-Path -LiteralPath $DbSource) {
        $mb = [math]::Round((Get-Item -LiteralPath $DbSource).Length / 1MB, 0)
        Write-Line "复制探针库：$DbSource (${mb} MB) → $DataDir" 'DarkGray'
        Copy-Item -LiteralPath $DbSource -Destination $dbTarget -Force
    }
    else {
        Write-Line "没有可复制的 panz.db（$DbSource），本轮用空库启动 —— 页面文本量小，泄漏会明显偏小。" 'Yellow'
    }
}
else {
    Write-Line "复用已有测试库：$dbTarget" 'DarkGray'
}

# 首屏/快照缓存可能来自别的盘符，清了免得启动报口径不一致
$cacheDir = Join-Path $DataDir 'cache'
if (Test-Path -LiteralPath $cacheDir) { Remove-Item -LiteralPath $cacheDir -Recurse -Force -ErrorAction SilentlyContinue }

# ---------------------------------------------------------------- 主循环

Write-Line ""
Write-Line "3 秒后开始，期间请不要动鼠标键盘。" 'Yellow'
Start-Sleep -Seconds 3

$base = Add-Sample -Round 0 -Stage 'baseline'
$baseKey = $base.Key
Write-Line ""

$results = @()

for ($i = 1; $i -le $Rounds; $i++) {
    Write-Line "--- 第 $i 轮 ---" 'Cyan'

    # 1) 启动
    $argList = @('--data-dir', $DataDir, '--no-elevate')
    if ($Eval) { $argList += @('--eval', $Eval) }
    $proc = Start-Process -FilePath $Exe -ArgumentList $argList -PassThru
    $hwnd = [IntPtr]::Zero
    $deadline = (Get-Date).AddMilliseconds($StartWaitMs)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
        if ($proc.HasExited) { break }
        $h = [PanzNav]::FindPanz()
        if ($h.ToInt64() -ne 0 -and [PanzNav]::Visible($h)) { $hwnd = $h; break }
    }
    if ($hwnd.ToInt64() -eq 0) {
        Write-Line "  窗口没起来（exited=$($proc.HasExited)）" 'Red'
        if (-not $proc.HasExited) { try { $proc.Kill() } catch { } }
        $results += [pscustomobject]@{ Round = $i; Ok = $false; Why = 'no-window' }
        continue
    }
    Write-Line "  已启动 pid=$($proc.Id) hwnd=0x$($hwnd.ToString('X'))" 'DarkGray'

    # 等 dashboard 渲染完 —— 泄漏量跟页面文本量近线性，没渲染完就关，量出来的增量偏小
    Start-Sleep -Milliseconds $LoadWaitMs
    $wsPanz = 0
    try { $proc.Refresh(); $wsPanz = [math]::Round($proc.WorkingSet64 / 1MB, 0) } catch { }

    # 2) 点任务栏空白 → 失焦
    [void][PanzNav]::Fore($hwnd)
    Start-Sleep -Milliseconds 400
    $tbHit = ''
    $blurred = $false
    # 点到任务按钮会切走/最小化，所以每个候选点都验一次「Panz 是否真的失焦」，
    # 没失焦就恢复窗口、换下一个点。最多 4 个点。
    for ($try = 0; $try -lt 4 -and -not $blurred; $try++) {
        $tbHit = [PanzNav]::ClickTaskbarBlank($try)
        if ($tbHit -eq '') { break }
        Start-Sleep -Milliseconds 700
        $blurred = [int][PanzNav]::ForePid() -ne $proc.Id
        if (-not $blurred) {
            Write-Line "  点 $tbHit 没让窗口失焦，换下一个点" 'DarkGray'
            [PanzNav]::Restore($hwnd)
            [void][PanzNav]::Fore($hwnd)
            Start-Sleep -Milliseconds 400
        }
    }
    if ($tbHit -eq '') {
        Write-Line "  任务栏空白点没找到 —— 降级成「把桌面推到前台」让窗口失焦（结论仍有效，只是路不一样）" 'Yellow'
        [void][PanzNav]::BlurToDesktop()
        Start-Sleep -Milliseconds 700
        $blurred = [int][PanzNav]::ForePid() -ne $proc.Id
    }
    else {
        Write-Line "  点任务栏空白：$tbHit" 'DarkGray'
    }
    $foreground = [int][PanzNav]::ForePid()
    if (-not $blurred) {
        Write-Line "  [!] 点完任务栏后 Panz 仍是前台窗口（前台 pid=$foreground）" 'Yellow'
    }
    $s2 = Add-Sample -Round $i -Stage 'after-blur' -Note $(if ($blurred) { 'ok' } else { 'not-blurred' })

    # 3) 点标题栏 → 聚焦
    if ($ClickTarget -eq 'body') {
        $titleHit = [PanzNav]::ClickBody($hwnd)
        Write-Line "  点正文：$titleHit" 'DarkGray'
    }
    else {
        $titleHit = [PanzNav]::ClickTitleBar($hwnd)
        Write-Line "  点标题栏：$titleHit" 'DarkGray'
    }
    Start-Sleep -Milliseconds 700
    $focused = [int][PanzNav]::ForePid() -eq $proc.Id
    Write-Line "  聚焦=$(if ($focused) { 'ok' } else { 'fail' })" 'DarkGray'
    $s3 = Add-Sample -Round $i -Stage 'after-focus' -Note $(if ($focused) { 'ok' } else { 'not-focused' })

    # 4) 点关闭按钮 → 退出
    $closeHit = [PanzNav]::ClickCloseBtn($hwnd)
    $exited = $proc.WaitForExit(12000)
    $closePath = 'click'
    if (-not $exited) {
        Write-Line "  点关闭没让进程退出，退回 WM_CLOSE" 'Yellow'
        [void][PanzNav]::PostClose($hwnd)
        $exited = $proc.WaitForExit(12000)
        $closePath = 'wm_close'
    }
    if (-not $exited) {
        Write-Line "  进程仍没退出，强杀（这一轮的结论作废）" 'Red'
        try { $proc.Kill(); $proc.WaitForExit(6000) | Out-Null } catch { }
        $closePath = 'kill'
    }
    else {
        Write-Line "  已关闭（$closePath @ $closeHit）" 'DarkGray'
    }
    $s4 = Add-Sample -Round $i -Stage 'after-close' -Note $closePath

    # 每轮小结
    $stage = ''
    if ($s2.Crash) { $stage = 'after-blur' }
    elseif ($s3.Crash) { $stage = 'after-focus' }
    elseif ($s4.Crash) { $stage = 'after-close' }
    $results += [pscustomobject]@{
        Round = $i; Ok = $true; Why = $closePath; Crash = ($stage -ne ''); Stage = $stage
    }
    $verdict = if ($stage) { "ctfmon 崩在 $stage" } else { 'ctfmon 未变' }
    Write-Line "  第 $i 轮：panz ws=${wsPanz}MB  $verdict" $(if ($stage) { 'Red' } else { 'Green' })
    Write-Line ""
}

# ---------------------------------------------------------------- 汇总

Write-Line "=== 采样记录 ===" 'Cyan'
"{0,-5} {1,-12} {2,-6} {3}" -f 'round', 'stage', 'crash', 'ctfmon' | Add-Content -LiteralPath $LogPath -Encoding UTF8
foreach ($s in $script:samples) {
    $line = "{0,-5} {1,-12} {2,-6} {3}" -f $s.Round, $s.Stage, $(if ($s.Crash) { 'YES' } else { '-' }), $s.Text
    Write-Host $line
    Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
}

Write-Line ""
$crashes = @($results | Where-Object { $_.Crash })
$final = Get-CtfmonSnapshot

if ($crashes.Count -gt 0) {
    foreach ($c in $crashes) {
        Write-Line ("RESULT: 复现成功 —— 第 {0} 轮崩在 {1}" -f $c.Round, $c.Stage) 'Red'
    }
    Write-Line "ctfmon 现在：$(Format-Ctfmon $final)"
    $code = 0
}
else {
    Write-Line "RESULT: $Rounds 轮内没崩。" 'Yellow'
    Write-Line "ctfmon 现在：$(Format-Ctfmon $final)"
    Write-Line "先看工作集有没有一路涨 —— 不崩不等于没问题，泄漏还在就只是还没到线。" 'Yellow'
    $code = 1
}

Write-Line "日志：$LogPath"
Write-Line "测试数据：$DataDir（确认结论后可整个删）"
exit $code
