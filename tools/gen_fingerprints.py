#!/usr/bin/env python3
"""生成出厂指纹库 rules/fingerprints.json。

**一次性导出工具，不是日常流程的一部分。** 源是一份已经收敛完成的 appmap.json
（历史来源：脚本版仓库的 data/vol_C/appmap.json，2026-11-03 冻结时的 279 条规则）。
日常改指纹库请直接改生成出来的 json —— 不要再跑这个脚本，否则会把后来的手工修正冲掉。

用法：
    python tools/gen_fingerprints.py --from <appmap.json> --out <fingerprints.json>
"""

import argparse
import json
import os
import re
from collections import OrderedDict

# Windows 保留用户名：抹成 * 会跟真实用户撞（c:\users\default 判 app、c:\users\<名> 判 wide）
RESERVED_USERS = {"default", "default user", "defaultuser0", "public", "all users"}

# 用户名占位符。不能用 * —— PathGlob 的 * 跨反斜杠，users\* 会吃掉所有后代
USER_TOKEN = "<user>"

# 首段 → 作用域。sys = 只在系统盘有意义；any = 每个盘都可能有（安装程序可装到任意盘）
#
# ⚠️ 这张表同时是**路径白名单**：首段不在这里的规则一律不进库（volume_of 返回 None）。
# 所以盘符根下的独立目录必须在这里登记，否则会被静默丢掉。
# 「首段不是目录」的直觉是错的 —— `onedrivetemp`（OneDrive 在 C:\ 底下建的临时目录）
# 就是首段，2026-11-09 因此漏过一条，靠手工补进指纹库才补上。
SYS_ROOTS = {"windows", "users", "programdata", "system volume information", "onedrivetemp", "recovery"}
ANY_ROOTS = {"program files", "program files (x86)", "$recycle.bin"}

GUID_RE = re.compile(r"\{[0-9a-fA-F-]{8,}\}")

# 结构公理全集（VolumeAxioms 的 12 条，展开成数据）
AXIOMS = [
    ("windows", "app", "Windows 系统组件", "系统组件", "整个系统目录"),
    ("users", "wide", "", "", "每个子目录是一个用户，各自判"),
    ("users\\default", "app", "Windows 系统组件", "系统组件", "新用户模板，不是某个人的数据"),
    ("program files", "wide", "", "", "应用安装区根容器，子目录各自是应用"),
    ("program files (x86)", "wide", "", "", "32 位应用安装区根容器，子目录各自是应用"),
    ("programdata", "wide", "", "", "机器级应用数据根容器"),
    ("program files\\windowsapps", "wide", "", "", "UWP 应用安装区，每个包一个目录"),
    ("program files\\common files", "wide", "", "", "共享组件容器"),
    ("program files (x86)\\common files", "wide", "", "", "共享组件容器（32 位）"),
    ("program files (x86)\\microsoft", "wide", "", "", "微软自家多个产品混放"),
    ("program files\\tencent", "wide", "", "", "腾讯系多产品混放"),
    ("system volume information", "app", "系统还原点（卷影副本）", "系统组件", "卷影副本"),
]

# AppData 模式：1 个 appdata + 3 个 scope + 9 个 scope/sub 组合
APPDATA_SCOPES = ["local", "roaming", "locallow"]
APPDATA_SUBS = ["programs", "microsoft", "packages"]


def canon(path):
    """与 Panz.Core.Rules.Fingerprint.PathCanon 同一套规则。"""
    s = path.strip().lower()
    segs = [x for x in s.split("\\") if x]
    if segs and len(segs[0]) == 2 and segs[0][1] == ":":
        segs = segs[1:]

    out = []
    for i, seg in enumerate(segs):
        if i == 1 and segs[0] == "users":
            out.append(seg if seg in RESERVED_USERS else USER_TOKEN)
            continue
        out.append(GUID_RE.sub("{*}", seg))
    return "\\".join(out)


def volume_of(key):
    head = key.split("\\")[0]
    if head in SYS_ROOTS:
        return "sys"
    if head in ANY_ROOTS:
        return "any"
    return None


def form_of(rule):
    if "wide" in rule:
        return "wide"
    if "nonapp" in rule:
        return "nonapp"
    return "app"


def add(entries, key, vol, form, app, cat, note, score):
    if not key or key in entries:
        return
    entries[key] = OrderedDict(
        [("k", key), ("vol", vol), ("f", form), ("a", app), ("c", cat), ("n", note), ("s", score)]
    )


# 厂商壳：目录名是公司，下面只有一个子目录才是产品。
# 规则表当时把它们判成了 app（整棵归那个产品），表现为「PotPlayer 应用 ← C:\Program Files\DAUM」，
# 路径是公司名不是产品名。改判 wide 后子目录自己成为应用。
# 判据见 Panz.Core/Rules/Derive/ContainerCheck.cs 的 ShouldSplit：
#   子目录总数 == 1 且 有独立产品证据。以下 4 条是 2026-11-04 实测（9972 目录 + 221 条卸载项）筛出来的。
VENDOR_SHELLS = {
    "program files\\cpuid",
    "program files\\daum",
    "program files\\nefarius software solutions",
    "program files\\netease",
}

# 提炼排除项：**按主体名（小写）排除**，不按路径。
#
# 这些主体不该进入出厂指纹库 —— 是这台机器私有的，写上等于凭空造一条跨机器结论。
# 加新条目只改这个集合，不用动流程。同一个工具可能有好几条路径，按路径排会漏，
# 所以按名字认；名字是从规则里读的，规则改了名字就得跟着改。
#
#   Steam Toolbox  2026-11-09  本机私有工具，AppData\Local\com.steamtoolbox.shell
#
EXCLUDE_APPS = {
    "steam toolbox",
    "cloudredirect",
}

# 反例（**不要**加进来）：下面这些子目录总数 > 1，只有其中一个带产品证据，
# 判 wide 会让父目录本体丢掉归属：
#   program files (x86)\microsoft visual studio (3) / ccbcomponents (8) /
#   nvidia corporation (5) / intel (3) / microsoft onedrive (3) / samsung (2)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--from", dest="src", required=True, help="收敛完成的 appmap.json")
    ap.add_argument("--out", dest="dst", required=True, help="输出 fingerprints.json")
    args = ap.parse_args()

    with open(args.src, encoding="utf-8") as f:
        rules = json.load(f)["rules"]

    entries = OrderedDict()
    skipped = []
    excluded = []

    # 1) 从规则提炼：路径 + pattern
    for r in rules:
        raw = r.get("path") or r.get("pattern")
        if not raw:
            continue
        key = canon(raw)
        vol = volume_of(key)
        if vol is None:
            skipped.append(key)
            continue
        if (r.get("app") or "").strip().lower() in EXCLUDE_APPS:
            excluded.append(key)
            continue

        form = form_of(r)
        if key in VENDOR_SHELLS:
            add(entries, key, vol, "wide", "", "",
                "厂商壳：规则表当时判成了 app，实测只有唯一子目录才是产品", 88)
            continue
        # note 留空：「从规则提炼」这句对每一条都成立，等于没说，列在指纹页上是纯噪音。
        # 真正需要解释的条目（厂商壳、公理）在下面各自带 note。
        add(entries, key, vol, form,
            r.get("app", "") if form == "app" else "",
            r.get("cat", "") if form == "app" else "",
            "", 96)

    # 2) 公理全集（已在规则里的会被 add 跳过）
    for key, form, app, cat, why in AXIOMS:
        add(entries, key, volume_of(key) or "sys", form, app, cat, "结构公理：" + why, 92)

    # 3) AppData 模式展开（13 条）
    base = "users\\" + USER_TOKEN + "\\appdata"
    add(entries, base, "sys", "wide", "", "", "结构公理：用户级数据容器", 92)
    for scope in APPDATA_SCOPES:
        add(entries, f"{base}\\{scope}", "sys", "wide", "", "", "结构公理：用户级数据容器", 92)
        for sub in APPDATA_SUBS:
            add(entries, f"{base}\\{scope}\\{sub}", "sys", "wide", "", "",
                "结构公理：用户级数据容器", 92)

    # 4) R4a 兜底（通配，精确条目优先命中）
    #
    # `windows\*` 2026-11-09 删除：`windows` 已经是 f=app 整棵封闭，子目录靠父级继承，
    # 这条通配从来没起过作用（命中的结果跟继承完全一样）。删掉之后 C:\\Windows\\System32
    # 指纹「未命中」但归属仍是 Windows 系统组件 —— 这正是要的，别再加回来。
    add(entries, "programdata\\microsoft\\*", "sys", "app", "Windows 系统组件", "系统组件",
        "ProgramData\\Microsoft 下非独立产品的目录", 85)

    out_entries = sorted(entries.values(), key=lambda e: e["k"])

    payload = OrderedDict()
    payload["v"] = 1
    payload["source"] = "seed"
    payload["entries"] = out_entries
    payload["traits"] = OrderedDict([
        # containerRoots 2026-11-04 删除：那 5 条在 entries 里也是 wide，命中后不进 pending，
        # LooksContainer 永远问不到（见 SPEC-derive-layering.md §3）
        # 用户级数据目录也算安装区：npm / pip / uv 这些工具把东西装在这里，
        # 少了这 4 条，判「是不是安装位」时会漏掉整个 AppData 一侧（2026-11-09 补）
        ("installAreas", [
            "program files", "program files (x86)", "program files\\windowsapps", "programdata",
            "users\\" + USER_TOKEN + "\\appdata\\local",
            "users\\" + USER_TOKEN + "\\appdata\\local\\packages",
            "users\\" + USER_TOKEN + "\\appdata\\local\\programs",
            "users\\" + USER_TOKEN + "\\appdata\\locallow",
            "users\\" + USER_TOKEN + "\\appdata\\roaming",
        ]),
        ("cacheLeafKeys", [
            "cache", "package cache", "installation information",
            "installshield installation information", "installer", "installers",
            "uninstall", "uninstaller", "uninstall information", "setup", "setups",
            "download", "downloads", "update", "updates", "updater",
            "temp", "tmp", "redist", "redistributable", "crashdumps", "logs", "packages",
        ]),
        # R3 不对系统区读 exe 版本资源（原先硬编码在 RuleExe.IsSystemPath）
        ("systemPrefixes", ["windows", "programdata\\microsoft"]),
    ])

    os.makedirs(os.path.dirname(os.path.abspath(args.dst)), exist_ok=True)
    with open(args.dst, "w", encoding="utf-8", newline="\n") as f:
        json.dump(payload, f, ensure_ascii=False, indent=1)
        f.write("\n")

    wildcard = sum(1 for e in out_entries if "*" in e["k"] or "?" in e["k"])
    buckets = {}
    for e in out_entries:
        if "*" in e["k"] or "?" in e["k"]:
            buckets[e["k"].split("\\")[0]] = buckets.get(e["k"].split("\\")[0], 0) + 1

    print(f"条目 {len(out_entries)}（精确 {len(out_entries) - wildcard} / 通配 {wildcard}）")
    print(f"桶：{buckets}")
    print(f"跳过（首段不在白名单）{len(skipped)}：{skipped}")
    print(f"排除（本机私有主体）{len(excluded)}：{excluded}")


if __name__ == "__main__":
    main()
