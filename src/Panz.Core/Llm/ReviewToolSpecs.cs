namespace Panz.Core.Llm;

/// <summary>
/// 工具声明：名字、给人看的一句话、给模型看的参数 JSON Schema。
///
/// 这份声明是**只读数据**，既能拼进 OpenAI 兼容的 <c>tools</c> 数组，也能直接渲染成
/// 人看的说明。工具名一旦发版就不能改 —— 模型侧的提示词和审计日志都按名字索引。
/// </summary>
public sealed record ReviewToolSpec(string Name, string Title, string Description, string ParametersJson);

/// <summary>
/// 八个工具的声明。**每个都对应 <c>ai_review_prompt.md</c>「取证」那一节的一条**，
/// 不是拍脑袋加的：多一个工具就多一条外泄面和一次预算消耗。
///
/// 所有轮的 <c>tools</c> 列表都固定是这 8 个：不随轮次切换、也不随用户库里的类别表变化 ——
/// 类别候选清单挂在用户消息末尾，<c>decide.cat</c> 是普通 string（不带 enum），
/// 这样所有用户的请求前缀逐字节一致，跨用户共享上游缓存。
/// </summary>
public static class ReviewToolSpecs
{
    public const string PathFacts = "path_facts";
    public const string ListDir = "list_dir";
    public const string ExeMeta = "exe_meta";
    public const string UninstallLookup = "uninstall_lookup";
    public const string NameHints = "name_hints";
    public const string ShortcutInfo = "shortcut_info";
    public const string BinaryGrep = "binary_grep";
    public const string Decide = "decide";

    public static readonly IReadOnlyList<ReviewToolSpec> All =
    [        new(PathFacts, "目录客观数据",
            "查这条路径在当前快照里的占用、自身占用、文件数、云占位、是否无权限、上次变化。"
            + "先看它，能省掉一次列目录。路径必须在取证范围内。",
            """{"type":"object","properties":{"path":{"type":"string","description":"绝对路径，形如 c:\\folder"}},"required":["path"]}"""),

        new(ListDir, "列目录",
            "列一层子目录和文件名（不读文件内容）。exe / dll / lnk 会被标出来 —— 文件名常常直接暴露产品。"
            + "判容器时要对父目录用一次，看看同级兄弟是不是独立产品。",
            """{"type":"object","properties":{"path":{"type":"string"},"limit":{"type":"integer","description":"最多返回多少条，默认 40，上限 80"}},"required":["path"]}"""),

        new(ExeMeta, "exe 版本资源",
            "扫子树里的 exe 读版本资源（CompanyName / ProductName / FileDescription）。"
            + "产品名明确的目录靠它定名。云同步目录和云占位文件会被跳过（读了会把文件从云端拉下来）。",
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""),

        new(UninstallLookup, "查卸载项",
            "在已采集的卸载项里按关键词搜 DisplayName / InstallLocation / Publisher。"
            + "只有 component=false 的条目能作为「这是独立应用」的依据。",
            """{"type":"object","properties":{"keyword":{"type":"string","description":"产品名或路径片段，不区分大小写"}},"required":["keyword"]}"""),

        new(NameHints, "反查显示名",
            "专治定不了名的反域名目录（com.xxx.yyy）：查 AppUserModelId 的 DisplayName，"
            + "再按产品关键词搜 MuiCache（值名是 exe 全路径、数据是显示名），可以找到装在别的盘的便携版。"
            + "命中一条就说明那个 exe 与这条目录对应 —— **MuiCache 算已登记**："
            + "便携版没有卸载项，靠它定主体名，别再用「没登记」把它判成杂项。",
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""),

        new(ShortcutInfo, "查快捷方式",
            "查已采集的开始菜单 / 任务栏快捷方式里，Target 落在该子树下的条目。"
            + "名称优先级里快捷方式排在前面，卸载项缺失时只有这条能用。",
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""),

        new(BinaryGrep, "扫文件内容",
            "扫这个目录下 exe / dll / node / sys / ocx / cpl / drv 里的**字符串**，按你给的关键词找命中，"
            + "返回命中前后的片段。用来看编译路径、版权串、依赖 DLL 名。"
            + "版本资源为空、没有卸载项和快捷方式时，这是最后一条线索。"
            + "**只扫这一层不递归** —— 要看深层先 list_dir 进去，再对那个子目录调它。"
            + "云占位文件（内容还在云端）不读，跳过的个数在返回里是 cloudSkipped。"
            + "结果只是线索：同一个词可能是编译路径（强证据），也可能只是依赖名（弱），"
            + "强弱要你看片段结构自己判断，别看到某个词就下结论。",
            """{"type":"object","properties":{"path":{"type":"string"},"patterns":{"type":"array","items":{"type":"string"},"description":"1-8 个关键词，字面量不是正则，不区分大小写。最具体的放前面（quark-desktop-app 比 quark 强）"}},"required":["path","patterns"]}"""),

        new(Decide, "落结论",
            "对这条待复核目录下结论。form 只有三种：app（主体，要 app + cat）/ wide（容器）/ nonapp（杂项，app 与 cat 都留空）。"
            + "主体不限于应用 —— 整棵归一个产品、一套驱动、一块系统设施都算。"
            + "拿不准就不要调它，把证据写进 note 留给人工。",
            // cat 只是普通 string（不带 enum）：候选清单在本次用户消息末尾，校验在运行时
            // 拿当前库的类别表做（ReviewTools.Decide）。工具 JSON 不依赖任何库，跨用户逐字节一致。
            """
            {"type":"object","properties":{
              "form":{"type":"string","enum":["app","wide","nonapp"]},
              "app":{"type":"string","description":"主体名，仅 form=app"},
              "cat":{"type":"string","description":"大类名，只能从本次用户消息末尾的类别清单里选；仅 form=app 时填写"},
              "note":{"type":"string","description":"判断依据：哪条证据支撑了这个结论"}},
             "required":["form","note"]}
            """),
    ];

    /// <summary>
    /// 拼成 OpenAI 兼容的 <c>tools</c> 数组。CLI 的 <c>review spec</c> 和请求体共用这一份，
    /// 免得两边各抄一遍、发版时对不上。**输出不依赖任何库 / 类别表**（固定 8 个工具）。
    /// </summary>
    public static string ToOpenAiToolsJson()
    {
        var sb = new System.Text.StringBuilder(2048);
        sb.Append('[');
        var first = true;

        foreach (var spec in All)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"type\":\"function\",\"function\":{\"name\":\"")
              .Append(Evidence.EvidenceFiles.Escape(spec.Name))
              .Append("\",\"description\":\"")
              .Append(Evidence.EvidenceFiles.Escape(spec.Description))
              .Append("\",\"parameters\":")
              .Append(spec.ParametersJson)
              .Append("}}");
        }

        return sb.Append(']').ToString();
    }
}
