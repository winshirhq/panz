"""R4 补验夹具：挖掉 c:\\windows（触发 R4a 系统目录）和 c:\\program files 的 wide（触发 R4b 容器）。

触发条件：
  · R4a 系统目录 —— 需要 C:\\Windows 掉进待补，且「Windows 系统组件」仍在清单里
    （靠 WindowsApps 的 pattern 规则保留），否则 matcher.Contains 为假、R4a 恒不触发。
  · R4b 容器 —— 需要 C:\\Program Files 掉进待补，R4b 用 IsContainerRoot（硬编码）判 wide。
"""
import json
import os

BS = chr(92)

SRC = os.path.join(os.path.dirname(__file__), "..", "..", "..", "diskwatch", "data", "vol_C", "appmap.json")
OUT = os.path.join(os.path.dirname(__file__), "derive-test-r4", "appmap.json")

DROP = [
    "c:" + BS + "windows",          # 触发 R4a：C:\Windows 掉进待补
    "c:" + BS + "program files",    # 触发 R4b：C:\Program Files 掉进待补（IsContainerRoot 判 wide）
]


def main():
    with open(SRC, encoding="utf-8") as f:
        doc = json.load(f)

    rules = doc["rules"]
    before = len(rules)
    kept = [r for r in rules if (r.get("path") or "").lower().rstrip(BS) not in DROP]
    doc["rules"] = kept
    doc["note"] = (
        "夹具：真实映射表，挖掉 c:\\windows 与 c:\\program files 两条顶层规则，"
        "用来触发 R4a（系统目录）与 R4b（容器）两个分支。"
        "「Windows 系统组件」靠 WindowsApps 的 pattern 规则保留在清单里。"
    )

    apps_before = {r["app"] for r in rules if r.get("app")}
    apps_after = {r["app"] for r in kept if r.get("app")}

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8", newline="\n") as f:
        json.dump(doc, f, ensure_ascii=False, indent=2)

    print(f"rules {before} -> {len(kept)}  apps {len(apps_before)} -> {len(apps_after)}")
    print("dropped:", before - len(kept))


if __name__ == "__main__":
    main()
