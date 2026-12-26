# ADR-005：全量开源，许可证 Apache-2.0

- **状态**：已接受
- **日期**：2026-11-16
- **取代**：无
- **相关**：ADR-001（技术栈）、OPEN-DECISIONS「代码签名路径选择」

## 背景

发布前要解决代码签名。未签名安装完成率约 62%（独立开发者的实测数据），用户第一次双击会撞上 SmartScreen 的「未知发布者」，大部分人看到蓝色的「不运行」就走了。

拿到免费证书的路只有三条，全部要求开源或海外主体：

| 路径 | 门槛 | 结论 |
|---|---|---|
| SignPath Foundation | OSI 许可证、无商业双许可、无闭源组件、可信构建、已按待签形态发布 | 闭源时不可用 |
| Certum 开源证书 | GitHub 托管 + Star > 1000 + 中国国籍 | 闭源时不可用 |
| Azure Artifact Signing | 个人限美/加，组织限 12 个地区 | 中国主体不可用 |

第四条看起来最省事的路是 Microsoft Store 的 MSIX 代签（微软免费签，无 SmartScreen 警告），但微软明确不支持 `requireAdministrator` —— 要求提权的应用不会被商店接受。`Panz.Helper.exe` 是存储的唯一写者且必须提权，这条与 MSIX 的用户级上下文正面冲突，改不动也不该改。

## 决策

**全量开源。** 四个项目（`Panz.Core` / `Panz.App` / `Panz.Helper` / `Panz.Cli`）加 `web/` 全部公开，许可证 **Apache-2.0**。

## 为什么不选另外两个

**MIT** —— 最短最宽松，一样能拿 SignPath 证书。但它没有专利条款。这个软件的核心是规则层的判据设计，属于"方法"层面的东西，万一被谁先申请了专利，手上没有反制牌。Apache-2.0 的专利授权条款（贡献者授予使用者专利许可，谁起诉专利侵权谁的授权立刻终止）正好补这个洞。

**AGPL-3.0** —— 唯一能真正阻止"竞品抄走闭源卖"的许可证。代价是：任何通过网络提供服务的使用方式都要开源。以后想加商业版、做双许可，需要所有贡献者签字同意——一个收过几次外部 PR 的个人项目，这条路基本走不通。用防抄换掉未来的商业空间，不划算。

**闭源 + 买 OV** —— 直接成本 €209/年起，不算贵。但要清楚买到了什么：不是"没有警告"，是"UAC 弹窗里显示公司名而不是未知发布者"。2024 年后 EV 不再即时豁免 SmartScreen，新发布者一样要积累声誉（微软的说法是数周到数百次干净安装）。花钱买不到最想要的那个效果，那就先不花。

## 后果

**正面**

- 满足 SignPath 的许可证与"无闭源组件"要求，可以申请免费证书
- 设计文档（4 份 SPEC、5 份 ADR、规则层计划、UI 设计稿）可以一并公开——这类工具的可信度很大程度来自"它怎么判的"能不能查
- 外部可以报 bug、提 PR，规则层的判据覆盖面能靠社区扩

**负面**

- 规则层的判据逻辑全部公开。Apache-2.0 允许别人闭源商用，只要求保留声明。竞品照抄无法阻止

**中性**

- 每版发布要经可信构建系统（GitHub Actions）+ 人工审批，发布节奏会比本地 `publish_all.bat` 慢
- 构建必须能脱离本机环境（`tools/envfix.bat` 里那套 MSVC 工具链定位逻辑要在 CI 上重做一遍）

## 待办

1. GitHub Actions 跑通 NativeAOT 构建（.NET 10 + WebView2Aot + SQLite）
2. 首发一个版本，作为"已按待签形态发布"的证据
3. 提交 SignPath 申请

## 后续变更

- 2026-12-16：`Panz.Cli` 迁入私有仓库 `Panz.Pro`（`panzcli.exe`），不再随公开仓库发布；
  其余项目（`Panz.Core` / `Panz.App` / `Panz.Helper`）与 `web/` 仍全量开源、Apache-2.0。
  本决策中「全量开源」的范围据此调整。
- 2026-12-25：`Panz.Cli` 迁回本仓库（`src/Panz.Cli/`），随桌面客户端安装包一起分发、按 Apache-2.0 公开；
  四个项目（`Panz.Core` / `Panz.App` / `Panz.Helper` / `Panz.Cli`）与 `web/` 均为全量开源。上文 2026-12-16 那条按此恢复。
- 2026-12-26：签名落地 —— 购买 Certum OV 云签名（Standard Code Signing in the Cloud，SimplySign 云端 HSM；主体 `Shanghai Wenxun Information Service Co., Ltd.`，2026-12-22 签发、2027-12-22 到期），未走 SignPath 免费证书。`build.yml` 的 tag 构建自动签名：`Panz.exe` / `Panz.Helper.exe` / `panzcli.exe` / 安装包；许可证决策不受影响。
