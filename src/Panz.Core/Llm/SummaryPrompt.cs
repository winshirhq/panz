using System.Text;

namespace Panz.Core.Llm;

/// <summary>
/// 「快照概述」的写作约定。
///
/// **内置的那份是同目录 <c>Prompts/summary_prompt.md</c>**，编译进程序集的 EmbeddedResource。
/// 提示词是文案不是逻辑：跟代码放一处、改的时候不碰 C#，比在字符串字面量里跟缩进较劲稳当。
/// 只认内置这一份，不读数据目录里的覆盖文件。
/// 读完是空才由调用方报错 —— 那种情况只可能是打包漏了资源。
///
/// 和复核提示词的区别：这里没有工具、没有多轮，只有一段材料 + 一次输出。
/// </summary>
public static class SummaryPrompt
{
    /// <summary>程序集里的资源名，见 Panz.Core.csproj 里的 LogicalName。</summary>
    private const string ResourceName = "prompts/summary_prompt.md";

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
            // 原样返回，不 Trim：输出要跟仓库里那份逐字节一致。
            return text.Trim().Length > 0 ? text : string.Empty;
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 只用内置那一段。**取到空串时返回空串**，由调用方报错：
    /// 这里不能编一份凑合的，那等于把一段说明当提示词发给模型。
    /// </summary>
    public static string System() => Builtin;
}
