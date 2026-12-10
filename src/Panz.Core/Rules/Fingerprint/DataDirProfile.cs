using System.Text.RegularExpressions;

namespace Panz.Core.Rules.Fingerprint;

/// <summary>
/// 一条数据目录画像：目录名（归一化后）→ 应用 / 类别 + 子目录特征。<see cref="Kids"/> 为空
/// 表示名字本身够专有，不用再看子目录。
///
/// 为什么放在指纹库里而不是规则表里：它和 <see cref="FingerprintEntry"/> 一样，是
/// **名字特征 → 归属结论**的知识，不是推导的语义辅助（别名表 / 类别关键词才是）。
/// 放一起的另一个理由：规则页、自检、外部替换都只需要照顾一个「知识」文件。
///
/// 它和路径指纹的区别只有匹配输入：路径指纹吃整条路径前缀，这里吃「末段目录名 + 直接子目录名」。
/// 后者必须存在，因为聊天软件的数据目录可以建在任意盘、任意父目录下，路径前缀覆盖不到
/// （`D:\xwechat_files` 27.9 万文件 / 49.5 GB，走 exe 探测要扫几十秒）。
/// </summary>
public sealed record DataDirProfile(string App, string Category, IReadOnlyList<Regex> Kids);
