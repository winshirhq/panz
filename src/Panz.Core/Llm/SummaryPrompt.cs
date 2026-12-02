using System.Text;

namespace Panz.Core.Llm;

/// <summary>
/// 「快照概述」的写作约定。
///
/// **内置的那份是同目录 <c>Prompts/summary_prompt.md</c>**，编译进程序集的 EmbeddedResource。
/// 提示词是文案不是逻辑：跟代码放一处、改的时候不碰 C#，比在字符串字面量里跟缩进较劲稳当。
///
/// 优先级：数据目录里的 <c>summary_prompt.md</c> 存在且非空就整份用它（不改程序也能调措辞），
/// 否则用内置那份。两份都空才由调用方报错 —— 那种情况只可能是打包漏了资源。
///
/// 和复核提示词的区别：这里没有工具、没有多轮，只有一段材料 + 一次输出。
/// </summary>
public static class SummaryPrompt
{
    /// <summary>程序集里的资源名，见 Panz.Core.csproj 里的 LogicalName。</summary>
    private const string ResourceName = "prompts/summary_prompt.md";

    public static string OverridePath => AppPaths.SummaryPromptFile;

    /// <summary>
    /// 有没有可内置的模板。<c>prompt dump summary</c> 据此决定写不写文件。
    ///
    /// **刻意不是 <c>const</c>**：常量的另一条分支会在编译期被判成不可达（CS0162），
    /// 而这个开关每个版本都要能翻回去 —— 一条编译警告挂在「将来要用的分支」上，
    /// 只会逼人加 <c>#pragma</c> 把它关掉。
    /// </summary>
    public static readonly bool HasBuiltin = true;

    /// <summary>
    /// 内置提示词，首次访问时从程序集里读一次。读不到返回空串（打包漏了资源），
    /// 那样 <see cref="System"/> 也是空串，由调用方报错，不会拿半截东西去喂模型。
    /// </summary>
    public static string Builtin => _builtin ??= Load();

    private static string? _builtin;

    private static string Load()
    {
        try
        {
            using var stream = typeof(SummaryPrompt).Assembly
                .GetManifestResourceStream(ResourceName);
            if (stream is null) return string.Empty;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd();
            // 原样返回，不 Trim：TextWriter 那边也是逐字写出去的，
            // 只有两边都不动字节，「prompt dump 出来的文件 == 仓库里那份」才成立。
            return text.Trim().Length > 0 ? text : string.Empty;
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 本地那份优先（存在且非空），否则用内置的。**两份都空时返回空串**，
    /// 由调用方报错：这里不能编一份凑合的，那等于把一段说明当提示词发给模型。
    /// </summary>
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
            // 读不到当没有，回落到内置那份
        }

        return Builtin;
    }
}
