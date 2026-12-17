#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""批量将目录内文本文件转换为 UTF-8 编码并统一换行符为 LF。

审修状态：未审｜审者：—｜审日：—｜审层：—｜结论锚：—
件类：论述
> 状态：审中｜变更：见 §五
> 本件回答：怎样按目录、Git 改动集或显式路径清单转换文本编码与换行。
> 本件不回答：提交范围是否获准、产物质量是否合格、是否应当推送。
> 一眼答案：范围提交前用 `--paths-file <同一清单>`，不要用会扫全工作树的 `--changed`。 → §五

用法:
    python convert_to_utf8.py [目录] [--dry-run] [--backup] [--ext .py,.txt] [--strip-bom] [--eol lf|crlf|none] [--workers N] [--verbose] [--git | --changed | --paths-file 清单]

说明:
    - 默认按文件量与 CPU 自适应开启线程池并行处理（编码转换属 I/O 密集，
      线程数＝min(文件数, 32, max(4, CPU×4))，封顶防内存与句柄暴涨）
    - --workers N 可显式指定线程数（1＝串行；0＝自动，默认）
    - 自动跳过二进制文件及常见二进制扩展名
    - 已是 UTF-8 的文件不重写（带 BOM 的 UTF-8 默认保留，可用 --strip-bom 去除）
    - 默认只打印实际转换与未识别的文件，无需转换的（已 UTF-8 / UTF-8 BOM）不逐条列出，仅计入汇总
    - --verbose 逐条列出带 BOM 的 UTF-8 文件（排查用）
    - 依次尝试识别编码: UTF-8 / UTF-8(BOM) / UTF-16(BOM) / GB18030 / Big5 / Shift-JIS / Latin-1
    - 默认只转换编码，不改动换行符；需要统一换行时显式指定 --eol lf 或 --eol crlf
      （CRLF→目标、孤立 CR→目标；文件内混用（混合换行）一律拉平）
    - --git 只处理 git 可见文件（已跟踪＋未被 .gitignore 忽略的新文件），
      --changed 进一步只处理工作区有改动的文件（修改＋新增），用于提交前；
      二者借 git 过滤，避免全树扫描（本仓全树 ≈30 万文件，git 可见 ≈2.9 万，
      典型提交改动 ≈数百）
"""

# 输出目录＝原位（本器只按原路径改写输入件，不产出新目录/文件；--backup 亦随原文件同目录）

import argparse
import os
import re
import shutil
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

# 并行参数：I/O 密集任务，线程数＝min(文件数, MAX_WORKERS, max(MIN_WORKERS, CPU×4))
MAX_WORKERS = 32
MIN_WORKERS = 4

# UTF-8 之后的候选编码（按顺序尝试）
CANDIDATE_ENCODINGS = ["gb18030", "big5", "shift_jis", "latin-1"]

# 跳过的目录名
SKIP_DIRS = {".git", ".hg", ".svn", "__pycache__", "node_modules", ".venv", "venv", ".idea", ".vscode"}

# 常见二进制扩展名，直接跳过
BINARY_EXTS = {
    ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp",
    ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
    ".zip", ".rar", ".7z", ".tar", ".gz",
    ".exe", ".dll", ".so", ".dylib", ".bin", ".dat",
    ".mp3", ".mp4", ".avi", ".mkv", ".mov", ".wav", ".flac",
    ".ttf", ".otf", ".woff", ".woff2", ".eot",
    ".pyc", ".pyd", ".class", ".jar", ".db", ".sqlite",
}

# 字节级快速判定用白名单（C 层 translate，避免逐字节 Python 循环）
_TEXT_BYTES = bytes([9, 10, 11, 12, 13, *range(32, 256)])
_PRINTABLE_ASCII = bytes(range(32, 127))

STATUS_LABELS = {
    "converted": "已转换",
    "utf8": "已是UTF-8",
    "bom": "UTF-8 BOM",
    "binary": "二进制",
    "locked": "被占用跳过",
    "unknown": "未识别",
}


def looks_binary(data: bytes) -> bool:
    """启发式判断是否为二进制内容。"""
    if not data:
        return False
    if b"\x00" in data:
        return True
    sample = data[:8192]
    # 不可打印控制字节（除 \t \n \v \f \r）占比过高视为二进制（translate 在 C 层剔除，免逐字节循环）
    non_text = len(sample.translate(None, _TEXT_BYTES))
    return non_text / len(sample) > 0.3


def detect_encoding(data: bytes) -> str | None:
    """返回检测到的编码名；'utf-8'/'utf-8-sig' 表示无需转换；None 表示无法识别。"""
    if data.startswith(b"\xef\xbb\xbf"):
        return "utf-8-sig"
    if data.startswith((b"\xff\xfe", b"\xfe\xff")):
        return "utf-16"
    try:
        data.decode("utf-8")
        return "utf-8"
    except UnicodeDecodeError:
        pass
    for enc in CANDIDATE_ENCODINGS:
        try:
            data.decode(enc)
        except UnicodeDecodeError:
            continue
        # latin-1 永远能解码成功，若几乎不含可打印 ASCII 则视为二进制误判
        if enc == "latin-1":
            sample = data[:8192]
            printable = len(sample) - len(sample.translate(None, _PRINTABLE_ASCII))
            if printable < len(sample) * 0.3:
                return None
        return enc
    return None


def unify_eol(text: str, eol: str) -> tuple[str, str | None]:
    """统一换行符；返回 (文本, 变更说明)。变更说明为 None 表示无需改动。

    先把 CRLF 与孤立 CR 拉平为 LF，再按目标形态落位——保证混合换行（LF/CRLF/CR 混用）一律统一。
    """
    if eol == "lf":
        if "\r" not in text:
            return text, None
        fixed = text.replace("\r\n", "\n").replace("\r", "\n")
        return fixed, "CRLF/CR -> LF"
    if eol == "crlf":
        has_lone_lf = bool(re.search(r"(?<!\r)\n", text))
        has_lone_cr = bool(re.search(r"\r(?!\n)", text))
        if not has_lone_lf and not has_lone_cr:
            return text, None
        fixed = text.replace("\r\n", "\n").replace("\r", "\n").replace("\n", "\r\n")
        return fixed, "LF/CR -> CRLF"
    return text, None


def auto_worker_count(task_count: int) -> int:
    """按任务量与 CPU 自适应线程数：I/O 密集取 4×CPU，封顶 32、保底 4，且不超过任务数。"""
    cpu = os.cpu_count() or 4
    ideal = min(MAX_WORKERS, max(MIN_WORKERS, cpu * 4))
    return max(1, min(ideal, task_count))


def git_candidates(root: Path, changed: bool) -> list[Path]:
    """借 git 列候选文件，免全树 rglob 扫描。

    changed=False（--git）: 已跟踪文件＋未被 .gitignore 忽略的新文件
    changed=True （--changed）: 工作区有改动的文件（已修改＋未跟踪新增），提交前用
    """
    args = ["git", "-C", str(root), "ls-files", "-z", "--exclude-standard"]
    args += ["-m", "-o"] if changed else ["--cached", "--others"]
    try:
        proc = subprocess.run(args, capture_output=True, check=False)
    except OSError as e:
        raise RuntimeError(f"无法执行 git: {e}") from e
    if proc.returncode != 0:
        msg = proc.stderr.decode("utf-8", "replace").strip()
        raise RuntimeError(f"git 列取文件失败（{root} 是 git 仓库吗？）: {msg}")
    names = [n for n in proc.stdout.decode("utf-8", "replace").split("\0") if n]
    return sorted(root / n for n in names)


def declared_candidates(root: Path, paths_file: str) -> list[Path]:
    """只读取显式申报清单，避免 --changed 扫到他窗改动。

    清单兼容 UTF-8 文本（每行一个相对路径）与 NUL 分隔格式；绝对路径和
    爬出仓库根的路径一律拒绝。不存在的路径留给后续 is_file 过滤（删除件）。
    """
    raw = Path(paths_file).read_bytes()
    if b"\0" in raw:
        names = [n.decode("utf-8") for n in raw.split(b"\0") if n]
    else:
        names = [line.strip() for line in raw.decode("utf-8-sig").splitlines() if line.strip()]
    root_resolved = root.resolve()
    out: list[Path] = []
    seen: set[str] = set()
    for name in names:
        rel = name.replace("\\", "/")
        while rel.startswith("./"):
            rel = rel[2:]
        if not rel or rel in seen:
            continue
        if rel.startswith("/") or re.match(r"^[A-Za-z]:", rel) or ".." in rel.split("/"):
            raise RuntimeError(f"申报路径必须是仓库内相对路径: {name}")
        candidate = (root / rel).resolve()
        try:
            candidate.relative_to(root_resolved)
        except ValueError as exc:
            raise RuntimeError(f"申报路径越出仓库根: {name}") from exc
        seen.add(rel)
        out.append(candidate)
    return sorted(out)


def process_file_safe(path: Path, args: argparse.Namespace) -> tuple[Path, str, str]:
    """线程池入口：把单文件异常收敛为状态值，避免单点失败打断整批。"""
    try:
        status, detail = process_file(path, args)
    except PermissionError:
        # 被其他进程锁定（如浏览器缓存），计入汇总但不逐个打印
        return path, "locked", ""
    except (UnicodeDecodeError, UnicodeEncodeError, OSError) as e:
        return path, "unknown", f"处理失败: {e}"
    return path, status, detail


def process_file(path: Path, args: argparse.Namespace) -> tuple[str, str]:
    """处理单个文件，返回 (状态, 详情)。"""
    data = path.read_bytes()
    if looks_binary(data):
        return "binary", "疑似二进制内容"

    enc = detect_encoding(data)
    if enc is None:
        return "unknown", "无法识别编码"

    # 已是 UTF-8 且不改换行：无需二次解码，直接计入汇总
    if enc == "utf-8" and args.eol == "none":
        return "utf8", ""

    needs_rewrite = False
    details: list[str] = []

    if enc == "utf-8-sig":
        if args.strip_bom:
            text = data.decode("utf-8-sig")
            needs_rewrite = True
            details.append("UTF-8 BOM -> UTF-8")
        else:
            # BOM 保留语义：不做任何改写（换行统一也跳过，防静默剥 BOM）
            return "bom", "已是 UTF-8（带 BOM）"
    else:
        text = data.decode(enc)
        if enc != "utf-8":
            needs_rewrite = True
            details.append(f"{enc} -> UTF-8")

    if args.eol != "none":
        text, eol_detail = unify_eol(text, args.eol)
        if eol_detail:
            needs_rewrite = True
            details.append(eol_detail)

    if not needs_rewrite:
        return "utf8", ""

    if args.dry_run:
        return "converted", "、".join(details) + "（未写入）"
    if args.backup:
        shutil.copy2(path, path.with_name(path.name + ".bak"))
    path.write_bytes(text.encode("utf-8"))
    return "converted", "、".join(details)


def main() -> None:
    parser = argparse.ArgumentParser(description="批量将目录内文本文件转换为 UTF-8 编码")
    parser.add_argument("directory", nargs="?", default=".", help="目标目录，默认当前目录")
    parser.add_argument("--dry-run", action="store_true", help="仅检测，不实际写入")
    parser.add_argument("--backup", action="store_true", help="转换前生成 <文件名>.bak 备份")
    parser.add_argument("--ext", default="", help="仅处理指定扩展名，逗号分隔，如: .py,.txt")
    parser.add_argument("--strip-bom", action="store_true", help="将带 BOM 的 UTF-8 文件重写为无 BOM UTF-8")
    parser.add_argument("--eol", choices=["lf", "crlf", "none"], default="none",
                        help="换行符统一目标（可选）：lf / crlf / none（默认，不改动换行符）")
    parser.add_argument("--workers", type=int, default=0,
                        help="并行线程数（0＝按文件量与 CPU 自适应，1＝串行）")
    parser.add_argument("--git", action="store_true",
                        help="只处理 git 可见文件（已跟踪＋未忽略的新文件），跳过 .gitignore 忽略树")
    parser.add_argument("--changed", action="store_true",
                        help="只处理工作区有改动的文件（修改＋新增）；会扫全部改动，显式范围提交请改用 --paths-file")
    parser.add_argument("--paths-file", default="",
                        help="只处理清单内路径（UTF-8 逐行或 NUL 分隔）；与 --changed 互斥")
    parser.add_argument("-v", "--verbose", action="store_true",
                        help="逐条列出带 BOM 的 UTF-8 文件（默认不列出，仅计入汇总）")
    args = parser.parse_args()
    if args.workers < 0:
        parser.error("--workers 必须 >= 0")
    if args.paths_file and args.changed:
        parser.error("--paths-file 与 --changed 互斥：前者限定本单范围，后者会扫全部工作区改动")

    root = Path(args.directory)
    if not root.is_dir():
        print(f"错误: 目录不存在 -> {root}")
        sys.exit(1)

    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(errors="replace")

    exts = None
    if args.ext:
        exts = {x.lower() if x.lower().startswith(".") else "." + x.lower()
                for x in (e.strip() for e in args.ext.split(",")) if x}

    counts = dict.fromkeys(STATUS_LABELS, 0)
    if args.paths_file:
        try:
            candidates = declared_candidates(root, args.paths_file)
        except (OSError, UnicodeError, RuntimeError) as e:
            print(f"错误: 读取申报路径清单失败 -> {e}")
            sys.exit(2)
    elif args.git or args.changed:
        try:
            candidates = git_candidates(root, args.changed)
        except RuntimeError as e:
            print(f"错误: {e}")
            sys.exit(2)
    else:
        candidates = sorted(root.rglob("*"))

    targets: list[Path] = []
    for path in candidates:
        if not path.is_file():
            continue
        if any(part in SKIP_DIRS for part in path.parts):
            continue
        if exts is not None and path.suffix.lower() not in exts:
            continue
        if path.suffix.lower() in BINARY_EXTS:
            counts["binary"] += 1
            continue
        targets.append(path)

    def render(path: Path, status: str, detail: str) -> None:
        counts[status] += 1
        if status == "converted":
            print(f"[已转换] {path}  ({detail})")
        elif status == "unknown":
            print(f"[未识别] {path}  ({detail})")
        elif status == "bom" and args.verbose:
            print(f"[UTF-8 BOM] {path}  (可用 --strip-bom 去除)")

    workers = args.workers if args.workers > 0 else auto_worker_count(len(targets))
    if args.verbose:
        print(f"[并行] 线程数 {workers} / 待处理文件 {len(targets)}")

    if workers <= 1:
        for path in targets:
            render(*process_file_safe(path, args))
    else:
        with ThreadPoolExecutor(max_workers=workers) as pool:
            # map 保序：输出仍按路径排序，结果与串行执行一致
            for path, status, detail in pool.map(lambda p: process_file_safe(p, args), targets):
                render(path, status, detail)

    print("\n===== 汇总 =====")
    for key, label in STATUS_LABELS.items():
        print(f"{label}: {counts[key]}")


if __name__ == "__main__":
    main()

_FACE_TAIL = """
## 收口三行

- 已定：支持 `--paths-file` 限定转码范围；与 `--changed` 互斥；清单路径禁越出仓库根。
- 未闭合：本器只负责编码与换行，不判定提交范围，也不保证转换后的业务内容正确。
- 下一步：范围上传时由 commit_scope.py convert 复用同一清单；全量转换仍须显式选择目录或 Git 面。

## 五、变更记录

| 日期 | 改了什么 |
| --- | --- |
| 2026-12-16 | T-900494：新增 `--paths-file`，与 `--changed` 互斥；上传前转码可限定在本单申报清单内，避免扫改他窗文件。 |
"""
