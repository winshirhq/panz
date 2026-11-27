# CLAUDE.md

本仓库的开发纪律全在 [`AGENTS.md`](AGENTS.md)。**动手改代码前先读它** —— 那份是权威，这里只是摘要。

最容易违反的四条：

- 测试一律用 `--data-dir <临时目录>`（绝对路径），不碰 `%LOCALAPPDATA%\Winshir\Panz` 里的正式数据
- 发布走 `tools\publish_all.bat`（先 Helper 后 App），只 `build` 不算交付
- 改完一个任务就提交，不攒
- 提交前扫一遍注释 / 文档 / 记忆，本次改动造成失实的话要同批改掉

内容和 `AGENTS.md` 冲突时，以 `AGENTS.md` 为准。
