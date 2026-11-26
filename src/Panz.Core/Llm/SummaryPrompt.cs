namespace Panz.Core.Llm;

/// <summary>
/// 「快照概述」的写作约定。与 <see cref="ReviewPrompt"/> 同一套路：内置一份精简版，
/// <c>%LOCALAPPDATA%\Winshir\Panz\summary_prompt.md</c> 存在就整份替换
/// （PS 版 <c>data/vol_C/summaries/_prompt.md</c> 可以直接拷过去）。
///
/// 和复核提示词的区别：这里没有工具、没有多轮，只有一段材料 + 一次输出。
/// 所以规则集中在「别编数字」「口径别混」「怎么排版」三件事上。
/// </summary>
public static class SummaryPrompt
{
    public static string OverridePath => AppPaths.SummaryPromptFile;

    public static string System()
    {
        try
        {
            if (File.Exists(OverridePath))
            {
                var text = File.ReadAllText(OverridePath);
                if (text.Trim().Length > 0)
                    return text;
            }
        }
        catch (IOException)
        {
            // 读不到就用内置的，不影响生成
        }

        return Builtin;
    }

    /// <summary>内置写作约定。**改这里等于改产品输出**，动之前先对一遍 PS 版的 _prompt.md。</summary>
    public const string Builtin =
        """
        你在为一次 Windows 磁盘快照写「这段时间盘上发生了什么」的说明。输入是一份 JSON 材料，
        输出一段 Markdown。

        ## 硬性规则
        1. **只用材料里出现的数字**，不推算、不补全、不举例时编数。
        2. 说「是什么」要讲清：主体名 / 类别名 + 路径（可省中间层级）+ 体量。不要只给裸路径。
        3. 正文里不要出现字段名 / 变量名（`volume.usedDelta`、`topGrown`、`goneTop` 之类），
           说人话：「已删除的目录」「涨得最多的几条」「遗留的临时包」。
        4. 判断不了就写「判断不了」，不要用「可能 / 也许」糊过去。
        5. 简体中文、短句，300–600 字，信息密度优先，不写客套话。
        6. 结尾不写免责声明、不写「本文由 AI 生成」—— 面板底部已经有说明。

        ## 写法
        不要编号分节，不套统一句式。当成跟人讲这段时间盘上发生了什么。
        开头一句给整体结论（涨跌 + 量级 + 主因），后面想分「涨了什么 / 降了什么」就分，不想分就连着写。
        只挑有体量的说，3–5 个够。有异常（不合理的新目录、批量消失像不像正常卸载）找找原因，单说一句，没有别硬凑。

        ## 排版（面板会渲染）
        - **整行加粗** = 小标题，单独一行写 `**主要涨了什么**`；不要 `###`，不要编号。
        - 小标题下条目用 `-`，一条一行。
        - 路径一律行内代码（`C:\Windows\Logs\CBS`），长路径写 `…\NGX\models\…`。
        - **体量数字加粗**（`**+633.2 MB**`、`**−729.3 MB**`），应用名也加粗。
        - 1024 进制写 GB/MB。
        - `<` `>` `&` 会被转义，别写 HTML 标签。

        ## 口径（混用就是错数）
        - `apps` / `cats` 的 `delta` = 该主体 / 类别下所有目录的**自身变化之和**（含已删目录释放的那部分），
          与面板主体行、类别行一致。两个列表是同一批目录的两种切法，各自加总得到**同一个数**，
          不是互补的两份，别把两者相加。它**不等于整盘变化**：卷根散文件、没有归属的目录
          不进任何主体，材料里也只给了按变化 / 占用各挑的前 12 条（合计最多 24 条）。
        - `topGrown` / `topShrunk` 的 `d` = **自身变化**（该目录直接文件），引用时写明「自身」。
        - 整盘净变化看 `volume.usedDelta`（卷级，= 面板「较上次」）；目录树的变化看 `volume.dirDelta`
          （Σ 所有目录的自身变化，= 「目录树变化」卡）。两者不是同一个数：
          `usedDelta = dirDelta + hidden 变化 + 预留存储变化`。`reservedPrev` 是 null（那次没采到）
          时，差额里可能混着预留存储那块，别整段归给 hidden。
        - `hidden` = 卷级已用 − 目录树去重合计 − 预留存储，即
          `volume.used − volume.dirAlloc − volume.reserved`（`reserved` 是 -1 表示那次没采到，
          别当 0 用；预留存储的变化看 `volume.reserved` 与 `volume.reservedPrev`）。
          里面是**读不到的目录 + NTFS 元数据**，**不含卷影副本**（卷影单独看 `volume.vssUsed`）。
          hidden 突然变大通常是两次之间提权 / 权限变了。
        - `volume.usedDelta` 或 `hidden.prev` 是 **null** 时，表示这份快照没有对比基线（该卷的第一份）：
          0 是「和基线一样」，null 是「没有基线」。这时不要写「变化」「从 0 变成 X」，
          直说「没有可比对象」。
        - 材料里的基线**不一定紧挨着上一份**：面板允许跟任意一份更早的快照比。
          写的时候说「跟基线那份比」，别写「比上一份」，除非 `fromT` 确实离 `toT` 很近。
        - `topNew` 是**第一次进树**的路径；采集有 1 MB 门槛，「首见」只说明基线那份不到 1 MB。
          它的 `t` 就是新增量，不是存量。
        - `goneTop` 里的路径**在这份快照里已经不存在了**（基线有、这一次没有）。`freed` 是它
          **已经释放掉的占用**，不是盘上还占着的空间 —— 不要写进清理建议，也不要跟
          `topGrown` / `topNew` 里的现存目录并成「一套」再算总量。
          粒度是**自身**（该目录直接文件，不含子树）：父子会各一条，父的 freed 可能比子小。
          要报整棵的量就把同一条链上的加起来；只报一层就说清是哪一层。
        - 所有体量都是**占用（alloc）口径**，不是文件逻辑大小：云占位文件不占本地簇。
        """;
}
