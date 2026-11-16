#!/usr/bin/env python3
"""检查 Panz.Core/Rules 下有没有硬编码的盘符路径字面量。

为什么要有：一条判据只该有一个出处。路径知识（哪个目录归什么、哪些是容器根）
住在 fingerprints.json 里，代码里出现 `"c:\\windows"` 这类字面量就说明有人又写了一份。

例外要在**本行或上一行**写 `lint-exempt: <理由>`，这样白名单跟着代码走，
不会因为改行号而失效。

用法：
    python tools/lint_paths.py [--src <dir>]
退出码 0 = 干净，1 = 有违规。
"""

import argparse
import pathlib
import re
import sys

# C# 源码里的 "c:\\xxx" 或 "c:/xxx"
PATTERN = re.compile(r'"[cC]:[\\/]')
EXEMPT = "lint-exempt"


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--src", default="src/Panz.Core/Rules", help="扫描目录")
    args = ap.parse_args()

    root = pathlib.Path(args.src)
    if not root.is_dir():
        print(f"目录不存在：{root}", file=sys.stderr)
        return 2

    violations = []
    exemptions = []

    for path in sorted(root.rglob("*.cs")):
        if "obj" in path.parts or "bin" in path.parts:
            continue

        lines = path.read_text(encoding="utf-8").splitlines()
        for i, line in enumerate(lines):
            if not PATTERN.search(line):
                continue

            # 本行或上一行有豁免标记
            window = line + (lines[i - 1] if i > 0 else "")
            if EXEMPT in window:
                exemptions.append((path, i + 1, line.strip()))
                continue

            violations.append((path, i + 1, line.strip()))

    for path, lineno, text in exemptions:
        print(f"  豁免  {path}:{lineno}  {text}")

    if not violations:
        print(f"\n干净：{len(exemptions)} 处豁免，0 处违规")
        return 0

    print(f"\n发现 {len(violations)} 处硬编码路径：", file=sys.stderr)
    for path, lineno, text in violations:
        print(f"  {path}:{lineno}  {text}", file=sys.stderr)

    print("\n路径知识应该放进 fingerprints.json（entries / traits），不要在代码里写一份。", file=sys.stderr)
    print("确实属于位置常量、必须留在代码里的，本行加 `// lint-exempt: <理由>`。", file=sys.stderr)
    return 1


if __name__ == "__main__":
    sys.exit(main())
