"""生成推导夹具的映射表。

做法：拿真实 appmap **只挖掉几条精确路径规则**（应用本身还留在清单里），
这样 build 会把这几个目录当待补，而推导又能"正向匹配到已有应用"——
如果直接把整个应用删掉，推导只能回退成 NameReview，测不到别名/相似度那条路。

用法：python make_derive_fixture.py
"""
import json
import os

BS = chr(92)  # 反斜杠。shell 里转义太容易出错，这里用 chr 拼。
# 用户名不写死：这脚本在谁的机器上跑就用谁的名字。
USER = (os.environ.get("USERNAME") or "me").lower()

SRC = os.path.join(os.path.dirname(__file__), "..", "..", "..", "diskwatch", "data", "vol_C", "appmap.json")
OUT = os.path.join(os.path.dirname(__file__), "derive-test", "appmap.json")

DROP = [
    "c:" + BS + "program files (x86)" + BS + "steam",
    "c:" + BS + "program files" + BS + "tencent" + BS + "qqnt",
    "c:" + BS + "users" + BS + USER + BS + "appdata" + BS + "local" + BS + "programs" + BS + "workbuddy",
    "c:" + BS + "program files (x86)" + BS + "samsung",
    "c:" + BS + "programdata" + BS + "samsung",
]

# 挖掉的 WindowsApps pattern 规则：这些包目录会掉进待补，R2 再反过来把它们推出来。
DROP_PATTERNS = [
    "microsoft.paint_",
    "microsoft.windows.photos_",
    "microsoft.gamingapp_",
]


def main():
    with open(SRC, encoding="utf-8") as f:
        doc = json.load(f)

    rules = doc["rules"]
    before = len(rules)
    kept = [
        r
        for r in rules
        if (r.get("path") or "").lower().rstrip(BS) not in DROP
        and not any(p in (r.get("pattern") or "").lower() for p in DROP_PATTERNS)
    ]
    doc["rules"] = kept
    doc["note"] = (
        "夹具：真实映射表，挖掉 5 条精确规则（Steam / QQNT / WorkBuddy / Samsung 各一条）"
        "与 3 条 WindowsApps pattern（paint / photos / gamingapp），"
        "应用本身保留在清单里 —— 精确规则让 R1/R3 走正向匹配，pattern 让 R2 走重新推导。"
    )

    apps_before = {r["app"] for r in rules if r.get("app")}
    apps_after = {r["app"] for r in kept if r.get("app")}

    with open(OUT, "w", encoding="utf-8", newline="\n") as f:
        json.dump(doc, f, ensure_ascii=False, indent=2)

    print(f"rules {before} -> {len(kept)}  apps {len(apps_before)} -> {len(apps_after)}")
    print("dropped:", before - len(kept))


if __name__ == "__main__":
    main()
