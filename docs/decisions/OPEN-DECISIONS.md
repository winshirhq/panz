# OPEN-DECISIONS — Panz 桌面客户端

> 只追加 + 就地关闭（OPEN → RESOLVED 并补 Resolution 字段）。已关闭项可升格为 ADR。
> 三类 slug：`waiting-on-external-condition` / `design-decision-to-evaluate` / `existing-design-boundary`

**当前汇总**：10 未决 / 6 已决（2026-12-26 关闭「代码签名路径选择」；2026-10-29 关闭「SDK 版本未锚定」与「AOT 下窗口消息泵」；2026-10-28 关闭设计 R-2 / R-3，见文末「已关闭」）

---

| Date | Source | Open Item | Related Constraints | Current Leaning | Blocked By | Resolves When | Status |
|---|---|---|---|---|---|---|---|
| ~~2026-10-28~~ | ~~Phase 2~~ | ~~**设计 Token 未产出**~~ | ~~Lucide 图标已锁定；P0 八条红线~~ | ~~由设计师产出后覆盖 PM 临时令牌~~ | ~~设计师席位 429 中断~~ | **RESOLVED 2026-10-28**：产出其实已完整落盘（前一轮在中断前已完成），本条是**误登记**。已通过 P0 机械扫描（emoji 零命中 / 全项目零渐变 / 无弹跳缓动 / 无裸色）。设计约束已并入 Spec §8，新增 §8.1 趋势面板与 NFR-7、§8.2 懒加载交互解法 | RESOLVED |
| 2026-10-27 | ADR-001 S4 | **引擎选型**：并行 `NtQueryDirectoryFile` 枚举 vs 现状串行 vs MFT | 引擎冻结是 v1.0 发布前门禁；并行化不改口径故不算换 engine；MFT 的 WOF/压缩/稀疏 allocatedSize 口径未验 | **并行枚举第一优先**（不改口径、不需提权、通用，买的是首次启动体感）；MFT 不进 MVP | 需实测：并行枚举 vs 串行对同一棵静止目录树逐目录六字段差异必须为 0；NVMe 与 HDD 各能到多少秒 | v1.0 发布前必出结论 | OPEN · `design-decision-to-evaluate` |
| 2026-10-27 | ADR-003 S5 | **计划任务配「最高权限运行」到底弹不弹 UAC、要不要存用户凭据** | 决定权限方案 (b) 是否翻案为 (a)；(a) 的失败模式恰是本赛道抱怨最多的点 | 维持 (b) 为默认，(a) 降为用户可选项 | 需实测：两种登录配置（仅登录时运行 / 不管是否登录都运行）各建一次，观察弹窗、凭据、多日是否重复弹 | spike 完成即决。**PM 已承诺：测出不弹也不需凭据则改回推荐 (a)** | OPEN · `design-decision-to-evaluate` |
| 2026-10-27 | ADR-001 S6 | **单份快照按需 build 耗时** | 决定每日后台任务是否只做采集不打标；打标 1 535 ms（且跑了两遍）但完整 build 约 3.1 s（PowerShell 口径），C# 重写后不承诺 < 2 s | 倾向「每日任务只采集、打标按需」；**兜底是懒到视图级**（首次打开某视图才计算），不依赖 S6 结果 | 需实测 C# 实现下的真实耗时 | v1.0 发布前必出结论 | OPEN · `design-decision-to-evaluate` |
| 2026-10-27 | PM AC-18 | **「不可见部分是慢变量」这一假设未验证** | (b) 方案的技术代价评估依赖它：涨得快的东西全在用户 profile 里（普通权限可见），看不见的是卷影副本与受保护系统目录 | 接受假设，但已设验证门禁 | 需连续采集 ≥14 天，比对 degraded 与 elevated 两条序列 | 偏差 > 同期净增量 10% 则回退讨论 (a)。**架构承诺：只改默认值不改结构** | OPEN · `design-decision-to-evaluate` |
| ~~2026-10-27~~ | ~~ADR-001~~ | ~~**.NET 10 SDK 版本未锚定 + AOT 前置工具链未安装**~~ | ~~NativeAOT 在 Windows 必须装 VS 2022「使用 C++ 的桌面开发」工作负载（6–8 GB）；本机 `dotnet --list-sdks` 为空~~ | ~~用户已确认：装，走 AOT 方案~~ | ~~需装 .NET 10 SDK + VS C++ 工作负载~~ | **RESOLVED 2026-10-28**：装齐并实测。SDK **10.0.403**（`global.json` 已钉）、MSVC **14.44.35207**、WinSDK **10.0.26100.0**；原有 .NET 8 运行时未被移除。S1a/S1b/S3 三个 spike 在此环境全部跑通 | RESOLVED |
| 2026-10-27 | ADR-001 | **代码签名路径选择** | 未签名安装完成率约 62%；**2024 年起 EV 已无 SmartScreen 即时豁免**，EV 贵 3–5 倍买不到即时信任；Azure Artifact Signing 个人限 US/CA、组织限 12 个地区，中国主体不可用；MSIX / 商店代签要求应用不提权，与 `Panz.Helper.exe` 的 `requireAdministrator` 冲突 | **全量开源 + Apache-2.0**（ADR-005），为 SignPath Foundation 铺路；不通则买 OV（Certum 云签 €209/年起，无需硬件卡，5000 次签名/月） | SignPath 三道硬门槛：OSI 许可证且无商业双许可、无任何闭源组件、必须在可信构建系统上可验证构建且已按待签形态发布过；另需团队三角色 + 全员 MFA + 每版人工审批 | 仓库公开、CI 构建跑通、发布首个版本后提交申请 | **RESOLVED 2026-12-26**：改买 Certum OV 云签名（Standard Code Signing in the Cloud，SimplySign 云端 HSM，发布者显示 Shanghai Wenxun Information Service Co., Ltd.），不走 SignPath 免费证书。`build.yml` 的 tag `package` job 自动登录 SimplySign、签 `Panz.exe` / `Panz.Helper.exe` / `panzcli.exe` / 安装包并验签；README 的未签名说明同批改掉 | RESOLVED |
| 2026-10-28 | 设计 R-2 | **扫描期是否聚合 `childCount` / `childAlloc`** | 目录树懒加载防线 1（折叠行尾常驻 `1,284 项 · 42.1 GB`）依赖它；否则用户在点开前不知道这层多大 | **必须做**。它是「可预测」这条防线的地基，不是优化 | 待架构师确认成本与是否影响扫描期性能 | 架构师回传即决 | RESOLVED 2026-10-28 |
| 2026-10-28 | 设计 R-3 | **差额归因器能否拆出「还原点 / 受保护 / 无权限」三项** | NFR-7 banner 与引擎台阶都依赖它；与 NFR-7 共用同一个归因器 | 能拆则展示明细表；不能则退化为一行总计 + `未分项目`，**不许编造分类** | 待架构师确认 | 架构师回传即决 | RESOLVED 2026-10-28 |
| 2026-10-28 | 设计 R-5 | **复核队列是否按「开发者工具路径家族优先」排序**（docker / wsl / ollama / node_modules…） | 规则层范畴，不是 UI 层；UI 已按占用降序，不受影响 | 建议 PM + 架构定；**Docker 是开发者画像头号元凶**（两篇独立实测 70–138 GB），归类准确率是成败线 | 需 PM 与架构对齐 | 对齐后 | OPEN · `design-decision-to-evaluate` |
| 2026-10-28 | 设计 U-5 | **内容区图标是否偏离 Lucide 改用 Fluent** | P0 要求全项目锁定一套不混用 | 倾向**不偏离**，坚持 Lucide | 需确认 Lucide 是否覆盖全部语义 | 图标选型时 | OPEN · `existing-design-boundary` |
| 2026-10-28 | 设计/宿主 | **宿主需提供「重新对账」的触发命令** | 状态栏对账入口若无可触发命令，A5 会退化为静态文案 —— 而「可点开可复跑」正是差异化第 4 条的核心 | 必须提供 | 需宿主侧实现 | Phase 3 实现时 | OPEN · `design-decision-to-evaluate` |
| 2026-10-28 | 设计/宿主 | **`total` 与两个快照数字之差严格相等由谁保证** | 归因明细表各行之和必须等于差额总量，否则明细表自相矛盾 | 由宿主保证 | 需宿主侧确认 | Phase 3 实现时 | OPEN · `design-decision-to-evaluate` |
| 2026-10-28 | ADR-001 S7 | **Docker/WSL2 的 `ext4.vhdx` 稀疏性与「大小 vs 占用」差多少** | Docker 是开发者画像头号元凶（两篇独立实测 70–138 GB），用户第一次打开就在检验 Top 榜第一条 | 报「占用」是对的，但必须能解释「属性里 256 GB、我们报 70 GB」 | 需一台装了 Docker Desktop（WSL2 后端）的机器实测 `Length` vs `AllocationSize` 与稀疏标志。**本机无 WSL 发行版，未实测** | 有机器时；**不阻塞开工，但阻塞 Docker 相关文案** | OPEN · `design-decision-to-evaluate` |
| 2026-10-28 | Spec §5.2 | **A-B 对账做成用户可触发功能：先做抽样还是直接上全量** | 全量在老 HDD 上会很慢（首次扫描实测近 8 分钟）；抽样必须显示覆盖率 | 先做抽样（默认）+ 全量（手动触发） | 需 PM 定是否接受 `+3 人天`；紧张时可砍到 `+1.5`（只留抽样） | PM 裁人天时 | OPEN · `design-decision-to-evaluate` |
| ~~2026-10-29~~ | ~~ADR-001 S1 实测（S-30）~~ | ~~**AOT 下窗口消息泵：自写 `SynchronizationContext` 的 `Post` 消息收不到**~~ | ~~正式客户端要把 JS 桥、托盘、扫描进度、取消全部挂在这个消息泵上~~ | ~~先用 DirectN 的 `Application` / `Window`，不自研~~ | **RESOLVED 2026-10-29**：**根因是窗口建在主线程、消息循环跑在另一条线程** —— Windows 的消息队列按线程划分，发往该 hwnd 的 `PostMessage` 进的是主线程队列，而主线程在 `Done.Wait()` 上阻塞，自然收不到。改成「窗口 + 消息泵 + WebView2 全在同一条 STA 线程」后一切正常：`await` 续体与 `ExecuteScriptAsync` 往返的 `tid` 全程为 2。另确认：**必须装 `SynchronizationContext`**，否则续体落线程池，调 WebView2 普通 COM 方法抛 `COMException 0x802A000C`（`CreateXxxAsync` 例外，内部同步完成）。→ ADR-001 坑 6 / 坑 8。**不必退回「事件回调里干活、不 await」** | RESOLVED |

---

## 已关闭

| Date | Item | Resolution |
|---|---|---|
| 2026-10-28 | 设计 Token 未产出 | 误登记 —— 产出已完整落盘并通过 P0 机械扫描。设计约束已并入 Spec §8 / §8.1 / §8.2 |
| 2026-10-28 | 设计 R-2（扫描期是否聚合 `childCount`/`childAlloc`） | **RESOLVED：能做，成本约等于零。** 逆先序累加循环已遍历每条父子边，每条边多一次加法（`p.ChildAlloc += r.Alloc`）与一次自增（`p.ChildDirs += 1`）即可，81k 条边 ≈ 微秒，对照 17 s 扫描等于零，不新增一次磁盘 IO、**不加人天**（并入 Core.Scan 的 9 人天）。`child_count = child_dirs + own_files`（`own_files` 是 `DirRec` 现成字段）。新增 `child_dirs` / `child_alloc` 两列（additive，符合 ADR-002 不变量 2；`self_alloc` schema 已有），内存 +12 B/目录 ≈ 1 MB。**历史快照由迁移器在首次插入时顺带算出**（不 `UPDATE`），所以老快照也有数字，前端不做「—」降级。恒等式 `alloc == self_alloc + child_alloc` 写进不变量 5 常驻对账用例。→ ADR-001「目录树懒加载的宿主能力」一节、Spec §6 / §8.2 |
| 2026-10-28 | 设计 R-3（归因器能否拆出三项） | **RESOLVED：能拆，但桶是四项不是三项，「受保护目录」语义必须改。** 提权差额的唯一来源是「普通权限枚举不到、提权后枚举到的目录」，而 TrustedInstaller 类受保护目录提权后**仍进不去**，不产生差额 —— 放进去会得到一个恒为 0 的假拆分。实测（`data/vol_C/summaries/2026-10-25_1736.digest.json` 的 `deniedBranches`，23 个拒访点）分四桶：① 系统还原点（6.851 GB / 5 个还原点，路径固定可识别）② 服务账户配置（`Windows\ServiceProfiles\*`）③ 受保护系统目录（5 条）④ 其他用户数据（按 SID 比较；本机单用户故为 0）+ **残差**。每个差额目录带实测 NTSTATUS 作副标签。前端拿 `elevationDelta{total, items[{name,bytes,dirs,errTag}], residual}`，`bytes==0` 的桶不出现在数组里。→ Spec §5.3、`elevation_delta` 表、ADR-001「差额归因器的归因项」一节 |
| 2026-10-29 | .NET 10 SDK 版本未锚定 + AOT 工具链未安装 | **RESOLVED：装齐并实测。** SDK **10.0.403**（`Panz/global.json` 钉死，`rollForward: latestFeature`）、MSVC **14.44.35207**（VS 2022 BuildTools）、Windows SDK **10.0.26100.0**；原有 .NET 8 运行时未被移除（同 major 才清，10.0 与 8.0 是两个注册表键）。三个 spike 在此环境全部跑通 → ADR-001 §版本锚定、S-12。**注意：本机有环境缺陷（`ProgramData` / `OS` 等为空、继承坏代理），构建须走 `Panz/tools/envfix.bat`，见 S-29** |
| 2026-12-26 | 代码签名路径选择（ADR-001） | **RESOLVED：买 Certum OV 云签名（SimplySign，€189 档，主体 Shanghai Wenxun Information Service Co., Ltd.；证书 2026-12-22 签发、2027-12-22 到期，SHA1 `90479983B4129668BE6AD06181C9769339F1A2EA`）。** 未走 SignPath：审核门槛与时间成本高于 189 欧。CI 接入：`build.yml` 的 tag `package` job 用托管 windows-latest + SimplySign action 自动登录，签 3 个 exe 与安装包，验签失败不发布。 |
