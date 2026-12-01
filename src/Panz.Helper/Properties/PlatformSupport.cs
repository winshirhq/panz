using System.Runtime.Versioning;

// Panz 只在 Windows 上跑（Win11 / Win10 1809+）。四个项目的 TFM 刻意保持 net10.0，
// 不是 net10.0-windows（后者会把 WinRT 投影拉进来，见 ADR-001「版本锚定」）。
// 代价是 SDK 不再自动生成这条程序集级声明 —— 缺了它，平台兼容性分析器（CA1416）
// 会把每个调用点都当成「可在所有平台上访问」，WebView2 / DirectN /
// Microsoft.Win32.Registry 的每一处调用都刷一条警告，真信号（某个 API 在 1809
// 上不存在）被整个淹掉。
//
// 版本号写 17763（Win10 1809，产品的最低支持版本）：要求更高版本的 API 仍然会被
// 报出来，这是要保留的检查，别改成不带版本号的 "windows"。
//
// App / Core / Helper / Cli 四份内容必须一致，改一处就改四处。
[assembly: SupportedOSPlatform("windows10.0.17763.0")]
