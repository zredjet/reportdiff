#!/usr/bin/env python3
"""リポジトリの依存・ライセンス・ソリューション登録・衛生・リンク・オフライン HTML ガードレール検査。"""

from __future__ import annotations

import argparse
from datetime import date
import json
from pathlib import Path
import re
import subprocess
import sys
from urllib.parse import unquote
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]

ALLOWED_SPDX = {
    "MIT",
    "Apache-2.0",
    "BSD-2-Clause",
    "BSD-3-Clause",
    "MIT AND Apache-2.0",
    "Apache-2.0 AND MIT",
}
FORBIDDEN_PACKAGE_TOKENS = (
    "sixlabors.imagesharp",
    "mupdf",
    "pymupdf",
    "itext",
    "ghostscript",
)
# licenses/dependencies.json（Windows 配布許可一覧）に加えて src/ で許可する非 Windows 開発用ネイティブ資産
ALLOWED_NON_WIN_SRC_PACKAGES = {
    "HarfBuzzSharp.NativeAssets.macOS/8.3.1.3",
    "ReportDiff.OpenCvSharp4.runtime.osx/4.13.0.20260627",
    "SkiaSharp.NativeAssets.Linux.NoDependencies/4.150.1",
    "SkiaSharp.NativeAssets.macOS/4.150.1",
    "bblanchon.PDFium.Linux/152.0.7961",
    "bblanchon.PDFium.macOS/152.0.7961",
}
ALLOWED_FILE_LICENSE_PACKAGES = {
    "ReportDiff.OpenCvSharp4.runtime.osx/4.13.0.20260627": "licenses/NOTICE.md",
}
DOCS_JSON_ALLOWLIST_PREFIXES = (
    "docs/samples/",
)
DOCS_JSON_ALLOWLIST_EXACT = {
    "docs/planning/t3-1c-anchored-output-example.json",
    "docs/verification/v0.1.5-release.json",
    "docs/verification/v0.1.6-release.json",
    "docs/verification/v0.1.7-release.json",
    "docs/verification/v0.1.8-release.json",
}
DOCS_JSON_MAX_BYTES = 50 * 1024
# 配布 ZIP のユーザー向け公開文書（package-win.py は docs/ 一式も同梱するが、
# planning/・verification/・TASKS*.md 等の開発者文書は意図的に src/ や tools/ を参照する）
ZIP_PUBLIC_DOCS = (
    "README.md",
    "THIRD_PARTY_NOTICES.md",
    "docs/SPEC.md",
    "docs/CONFIGURATION.md",
    "docs/DISTRIBUTION.md",
)
ZIP_ROOT_FILES = {"README.md", "LICENSE", "THIRD_PARTY_NOTICES.md"}
ZIP_FULL_DIRS = ("docs", "licenses")


def configure_stdio_utf8() -> None:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="replace")


def github_anchor_slug(heading: str) -> str:
    """GitHub 互換の見出しアンカー（日本語・英数字・ハイフン保持、ASCII 空白のみハイフン化、記号・全角空白除去）。"""
    text = heading.strip().lower()
    # Markdown インライン装飾（画像・リンク・コード）を除去
    text = re.sub(r"!?\[([^\]]*)\]\([^)]+\)", r"\1", text)
    text = text.replace("`", "")
    chars: list[str] = []
    for ch in text:
        if ch in (" ", "\t", "-"):
            chars.append("-")
        elif ch.isalnum() or ch == "_":
            chars.append(ch)
    return "".join(chars)


def update_fence_state(line: str, active_fence: tuple[str, int] | None) -> tuple[tuple[str, int] | None, bool]:
    """CommonMark のフェンス開始・終了を追跡し、(新状態, フェンス境界行か) を返す。"""
    stripped = line.lstrip(" ")
    if len(line) - len(stripped) > 3:
        return active_fence, False
    if active_fence is None:
        m = re.match(r"^(`{3,}|~{3,})(.*)$", stripped)
        if not m:
            return None, False
        marker, info = m.group(1), m.group(2)
        if marker[0] == "`" and "`" in info:
            return None, False
        return (marker[0], len(marker)), True
    fence_char, fence_len = active_fence
    if re.match(rf"^{re.escape(fence_char)}{{{fence_len},}}\s*$", stripped):
        return None, True
    return active_fence, False


def extract_markdown_anchors(text: str) -> set[str]:
    anchors: set[str] = set()
    active_fence: tuple[str, int] | None = None
    for line in text.splitlines():
        active_fence, is_boundary = update_fence_state(line, active_fence)
        if is_boundary or active_fence is not None:
            continue
        m = re.match(r"^#{1,6}\s+(.+?)\s*#*\s*$", line)
        if not m:
            continue
        base = github_anchor_slug(m.group(1))
        if not base:
            continue
        candidate = base
        suffix = 1
        while candidate in anchors:
            candidate = f"{base}-{suffix}"
            suffix += 1
        anchors.add(candidate)
    return anchors


def check_solution_projects(root: Path) -> list[str]:
    root = root.resolve()
    errors: list[str] = []
    sln_path = root / "ReportDiff.sln"
    if not sln_path.exists():
        return ["ReportDiff.sln が見つかりません。"]
    sln_text = sln_path.read_text(encoding="utf-8")

    # アクティブな Project(...) 宣言のみを抽出（# コメント行を除外）
    proj_re = re.compile(
        r'^\s*Project\("\{[^}]+\}"\)\s*=\s*"[^"]+",\s*"([^"]+\.csproj)",\s*"(\{[^}]+\})"',
        re.IGNORECASE,
    )
    registered: dict[str, str] = {}
    for line in sln_text.splitlines():
        if line.lstrip().startswith("#"):
            continue
        m = proj_re.match(line)
        if m:
            rel = m.group(1).replace("\\", "/")
            registered[rel] = m.group(2).upper()

    for folder in ("src", "tests", "tools"):
        base = root / folder
        if not base.exists():
            continue
        for csproj in sorted(base.rglob("*.csproj")):
            rel = csproj.relative_to(root).as_posix()
            if "/bin/" in rel or "/obj/" in rel:
                continue
            if rel.startswith("tools/experiments/"):
                continue
            if rel not in registered:
                errors.append(f"ReportDiff.sln 未登録の .csproj があります: {rel}")

    sln_upper = sln_text.upper()
    for reg, guid in sorted(registered.items()):
        if not (root / reg).exists():
            errors.append(f"ReportDiff.sln に存在しない .csproj が登録されています: {reg}")
            continue
        if f"{guid}.RELEASE|ANY CPU.BUILD.0" not in sln_upper:
            errors.append(f"ReportDiff.sln に Release ビルド設定がありません: {reg} ({guid})")
    return errors


def check_repo_hygiene(root: Path, today: date | None = None, require_git: bool = False) -> list[str]:
    root = root.resolve()
    errors: list[str] = []
    now = today or date.today()

    # 1. docs/ 配下の大容量 JSON チェック
    docs_dir = root / "docs"
    if docs_dir.exists():
        for jp in sorted(docs_dir.rglob("*.json")):
            rel = jp.relative_to(root).as_posix()
            if rel in DOCS_JSON_ALLOWLIST_EXACT or rel.startswith(DOCS_JSON_ALLOWLIST_PREFIXES):
                continue
            size = jp.stat().st_size
            if size > DOCS_JSON_MAX_BYTES:
                errors.append(
                    f"docs/ に許可リスト外の大容量 JSON があります ({size // 1024} KB > {DOCS_JSON_MAX_BYTES // 1024} KB): {rel}"
                )

    # 2. docs/TASKS_ARCHIVE.md に未完了タスク（- [ ]）が紛れ込んでいないこと
    archive_tasks = root / "docs/TASKS_ARCHIVE.md"
    if archive_tasks.exists():
        for lineno, line in enumerate(archive_tasks.read_text(encoding="utf-8").splitlines(), 1):
            if re.match(r"^\s*-\s+\[\s\]\s+", line):
                errors.append(f"完了済みアーカイブに未完了チェックボックスがあります: docs/TASKS_ARCHIVE.md:{lineno}")

    # 3. tools/experiments/ の期限チェック
    exp_dir = root / "tools/experiments"
    if exp_dir.exists():
        for child in sorted(exp_dir.iterdir()):
            if not child.is_dir():
                continue
            readme = child / "README.md"
            if not readme.exists():
                errors.append(f"実験フォルダに README.md（EXPIRES 記載）がありません: {child.relative_to(root).as_posix()}")
                continue
            txt = readme.read_text(encoding="utf-8")
            m = re.search(r"^EXPIRES:\s*(\d{4}-\d{2}-\d{2})\s*$", txt, re.MULTILINE)
            if not m:
                errors.append(f"実験フォルダの README.md に EXPIRES: YYYY-MM-DD がありません: {readme.relative_to(root).as_posix()}")
                continue
            try:
                exp_date = date.fromisoformat(m.group(1))
            except ValueError:
                errors.append(
                    f"実験フォルダの EXPIRES 日付が不正です ({m.group(1)}): {readme.relative_to(root).as_posix()}"
                )
                continue
            if exp_date < now:
                errors.append(
                    f"期限切れの実験フォルダが残っています (EXPIRES={exp_date.isoformat()}): {child.relative_to(root).as_posix()}"
                )

    # 4. samples/private/ が Git 追跡されていないこと（Git エラーを無音通過させない）
    has_git = (root / ".git").exists()
    if has_git or require_git:
        if not has_git:
            errors.append("Git メタデータ (.git) が見つからず、samples/private の非追跡を検証できません。")
        else:
            proc = subprocess.run(
                ["git", "ls-files", "samples/private"],
                cwd=root,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                check=False,
            )
            if proc.returncode != 0:
                errors.append(f"git ls-files samples/private が失敗しました (exit={proc.returncode}): {proc.stderr.strip()}")
            elif proc.stdout.strip():
                errors.append(f"機密領域 samples/private 配下が Git 追跡されています: {proc.stdout.strip().splitlines()[:5]}")

    return errors


def _iter_project_files(root: Path, folders: tuple[str, ...]) -> list[Path]:
    result: list[Path] = []
    for folder in folders:
        base = root / folder
        if not base.exists():
            continue
        for csproj in sorted(base.rglob("*.csproj")):
            rel = csproj.relative_to(root).as_posix()
            if "/bin/" in rel or "/obj/" in rel or rel.startswith("tools/experiments/"):
                continue
            result.append(csproj)
    return result


def check_dependencies_and_licenses(root: Path, require_assets: bool = False) -> list[str]:
    root = root.resolve()
    errors: list[str] = []
    deps_file = root / "licenses/dependencies.json"
    if not deps_file.exists():
        return ["licenses/dependencies.json が見つかりません。"]
    approved = json.loads(deps_file.read_text(encoding="utf-8"))
    approved_src_pkgs = {
        k for k, v in approved.get("dependencies", {}).items() if v == "package"
    } | ALLOWED_NON_WIN_SRC_PACKAGES

    # 1. 全 .csproj および Directory.*.props / .targets の XML 解析による禁止パッケージ検査
    msbuild_files = _iter_project_files(root, ("src", "tests", "tools"))
    for pattern in ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"):
        for p in sorted(root.rglob(pattern)):
            rel = p.relative_to(root).as_posix()
            if "/bin/" in rel or "/obj/" in rel or "/.git/" in rel:
                continue
            msbuild_files.append(p)

    for proj_file in msbuild_files:
        rel = proj_file.relative_to(root).as_posix()
        try:
            xml_root = ET.parse(proj_file).getroot()
        except ET.ParseError as exc:
            errors.append(f"XML 解析に失敗しました ({rel}): {exc}")
            continue
        for elem in xml_root.iter():
            tag = elem.tag.split("}")[-1]
            if tag not in ("PackageReference", "PackageVersion"):
                continue
            for attr in ("Include", "Update"):
                pkg = elem.attrib.get(attr, "")
                if not pkg:
                    continue
                low = pkg.lower()
                for token in FORBIDDEN_PACKAGE_TOKENS:
                    if token in low:
                        errors.append(f"禁止ライセンス/禁止パッケージ参照があります ({rel}): {pkg}")

    # 2. 復元資産（project.assets.json）および .nuspec の SPDX ライセンス監査（src / tests / tools 全対象）
    all_projects = _iter_project_files(root, ("src", "tests", "tools"))
    checked_nuspecs: set[str] = set()
    for proj in all_projects:
        rel_proj = proj.relative_to(root).as_posix()
        is_src = rel_proj.startswith("src/")
        af = proj.parent / "obj/project.assets.json"
        if not af.exists():
            if require_assets:
                errors.append(
                    f"project.assets.json が見つかりません ({af.relative_to(root).as_posix()} — 先に dotnet restore / build を実行してください)。"
                )
            continue

        try:
            data = json.loads(af.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError) as exc:
            errors.append(f"project.assets.json の読み込みに失敗しました ({rel_proj}): {exc}")
            continue

        libraries = data.get("libraries")
        if not isinstance(libraries, dict) or not libraries:
            errors.append(f"project.assets.json の libraries が空または不正です ({rel_proj})")
            continue

        restore_proj_path = data.get("project", {}).get("restore", {}).get("projectPath", "")
        if restore_proj_path and Path(restore_proj_path.replace("\\", "/")).name != proj.name:
            errors.append(
                f"project.assets.json の対象プロジェクト名が一致しません ({rel_proj}): {restore_proj_path}"
            )

        pkg_folders = [Path(p) for p in data.get("packageFolders", {}).keys()]
        proj_rel = af.relative_to(root).as_posix()
        for pkg_key, info in sorted(libraries.items()):
            if not isinstance(info, dict) or info.get("type") != "package":
                continue
            low = pkg_key.lower()
            for token in FORBIDDEN_PACKAGE_TOKENS:
                if token in low:
                    errors.append(f"禁止ライセンス/禁止パッケージが混入しています ({proj_rel}): {pkg_key}")
            if is_src and pkg_key not in approved_src_pkgs:
                errors.append(
                    f"未承認パッケージが製品依存に含まれています ({proj_rel}): {pkg_key} "
                    f"（licenses/dependencies.json と THIRD_PARTY_NOTICES.md を確認してください）"
                )
            if pkg_key in checked_nuspecs:
                continue
            checked_nuspecs.add(pkg_key)
            rel_path = info.get("path", "")
            nuspec = None
            for folder in pkg_folders:
                cand = folder / rel_path
                if cand.exists():
                    found = list(cand.glob("*.nuspec"))
                    if found:
                        nuspec = found[0]
                        break
            if nuspec is None:
                if require_assets:
                    errors.append(f"パッケージの .nuspec を検証できません ({proj_rel}): {pkg_key}")
                continue
            tree = ET.parse(nuspec).getroot()
            lic_text = None
            lic_type = None
            for elem in tree.iter():
                if elem.tag.split("}")[-1] == "license":
                    lic_text = (elem.text or "").strip()
                    lic_type = elem.attrib.get("type")
                    break
            if lic_type == "expression":
                if lic_text not in ALLOWED_SPDX:
                    errors.append(f"許可外の SPDX ライセンスです ({proj_rel}): {pkg_key} -> {lic_text!r}")
            elif lic_type == "file":
                if ALLOWED_FILE_LICENSE_PACKAGES.get(pkg_key) != lic_text:
                    errors.append(f"ファイル指定ライセンスの未承認パッケージです ({proj_rel}): {pkg_key} -> {lic_text!r}")
            else:
                errors.append(f"SPDX ライセンス式を読み取れません ({proj_rel}): {pkg_key}")

    return errors


def _normalize_md_target(raw_target: str) -> str:
    raw = raw_target.strip()
    if raw.startswith("<") and ">" in raw:
        return raw[1:raw.index(">")].strip()
    return re.sub(r"""\s+(?:"[^"]*"|'[^']*')\s*$""", "", raw).strip()


def _extract_line_link_targets(line: str) -> list[str]:
    """1 行からインライン・入れ子画像・参照定義・HTML href/src のリンク先を抽出する。"""
    # 複数バッククォートを含むインラインコードスパンを除去
    scan = re.sub(r"(`+).*?\1", "", line)
    targets: list[str] = []

    # 参照定義: [id]: target "optional title"
    ref_m = re.match(r'^\s{0,3}\[[^\]]+\]:\s*(<[^>]+>|\S+)', scan)
    if ref_m:
        targets.append(_normalize_md_target(ref_m.group(1)))
        return targets

    # インラインリンク（入れ子画像 [![alt](img)](url) も含めて全 ](target) を拾う）
    for m in re.finditer(r"\]\(([^)]+)\)", scan):
        targets.append(_normalize_md_target(m.group(1)))

    # HTML <a href="..."> / <img src="...">
    for m in re.finditer(r"""<(?:a|img)\b[^>]*?\b(?:href|src)\s*=\s*(?:"([^"]+)"|'([^']+)')""", scan, re.IGNORECASE):
        targets.append((m.group(1) or m.group(2) or "").strip())

    return targets


def check_markdown_links(root: Path) -> list[str]:
    root = root.resolve()
    errors: list[str] = []
    md_files: list[Path] = []
    for rel in ("README.md", "CLAUDE.md", "THIRD_PARTY_NOTICES.md"):
        p = root / rel
        if p.exists():
            md_files.append(p)
    for sub in ("docs", "tests", "tools"):
        base = root / sub
        if not base.exists():
            continue
        for p in sorted(base.rglob("*.md")):
            pos = p.as_posix()
            if "/bin/" in pos or "/obj/" in pos:
                continue
            md_files.append(p)

    anchor_cache: dict[Path, set[str]] = {}

    def get_anchors(path: Path) -> set[str]:
        if path not in anchor_cache:
            anchor_cache[path] = extract_markdown_anchors(path.read_text(encoding="utf-8"))
        return anchor_cache[path]

    for md_path in md_files:
        rel_md = md_path.relative_to(root).as_posix()
        txt = md_path.read_text(encoding="utf-8")
        active_fence: tuple[str, int] | None = None
        for lineno, line in enumerate(txt.splitlines(), 1):
            active_fence, is_boundary = update_fence_state(line, active_fence)
            if is_boundary or active_fence is not None:
                continue
            for target in _extract_line_link_targets(line):
                if not target or target.startswith(("http://", "https://", "mailto:", "data:", "javascript:")):
                    continue
                path_raw, has_hash, frag_raw = target.partition("#")
                path_part = unquote(path_raw)
                frag = unquote(frag_raw)
                if not path_part:
                    if has_hash and frag:
                        if frag.lower() not in get_anchors(md_path):
                            errors.append(f"見出しアンカー切れ: {rel_md}:{lineno} -> #{frag}")
                    continue
                resolved = (md_path.parent / path_part).resolve()
                if not resolved.exists():
                    errors.append(f"相対リンク切れ: {rel_md}:{lineno} -> {target}")
                    continue
                if has_hash and frag and resolved.is_file() and resolved.suffix.lower() == ".md":
                    if frag.lower() not in get_anchors(resolved):
                        errors.append(f"参照先アンカー切れ: {rel_md}:{lineno} -> {target}")

                # 配布 ZIP のユーザー向け公開文書のリンク境界チェック（package-win.py と整合）
                if rel_md in ZIP_PUBLIC_DOCS:
                    try:
                        rel_target = resolved.relative_to(root).as_posix()
                    except ValueError:
                        errors.append(f"配布 ZIP 外へのリンク: {rel_md}:{lineno} -> {target}")
                        continue
                    in_zip = (
                        rel_target in ZIP_ROOT_FILES
                        or rel_target in ZIP_FULL_DIRS
                        or any(rel_target.startswith(d + "/") for d in ZIP_FULL_DIRS)
                        or rel_target == "examples"
                        or (rel_target.startswith("examples/") and rel_target.endswith(".yaml"))
                    )
                    if not in_zip:
                        errors.append(f"配布 ZIP 同梱範囲外へのリンク: {rel_md}:{lineno} -> {target} ({rel_target})")

    return errors


def _strip_block_comments_preserving_lines(text: str) -> str:
    """/* ... */ ブロックコメントのみを除去しつつ行番号を保持する（CSS の * { ... } セレクタは消さない）。"""
    def repl(match: re.Match[str]) -> str:
        return "\n" * match.group(0).count("\n")

    return re.sub(r"/\*.*?\*/", repl, text, flags=re.DOTALL)


def check_offline_html_static(root: Path) -> list[str]:
    root = root.resolve()
    errors: list[str] = []
    report_dir = root / "src/ReportDiff.Report"
    if not report_dir.exists():
        return ["src/ReportDiff.Report が見つかりません。"]

    external_re = re.compile(
        r"""(?:https?://|@import\b|url\(\s*\\?["']?//|(?:src|href)\s*=\s*\\?["']?//)""",
        re.IGNORECASE,
    )
    csp_policy_re = re.compile(
        r"""Content-Security-Policy[^>]*default-src\s+'none'""",
        re.IGNORECASE,
    )
    csp_required = {"HtmlReportWriter.cs", "HtmlDiffList.cs", "DirectoryReportWriter.cs"}
    csp_seen: set[str] = set()

    for ext in ("*.cs", "*.css", "*.js"):
        for path in sorted(report_dir.rglob(ext)):
            pos = path.as_posix()
            if "/bin/" in pos or "/obj/" in pos:
                continue
            raw_txt = path.read_text(encoding="utf-8")
            stripped_txt = _strip_block_comments_preserving_lines(raw_txt)
            active_lines: list[tuple[int, str]] = []
            for lineno, line in enumerate(stripped_txt.splitlines(), 1):
                if line.lstrip().startswith("//"):
                    continue
                active_lines.append((lineno, line))
                if external_re.search(line):
                    errors.append(
                        f"オフライン HTML 規約違反の疑い（外部参照/@import）: "
                        f"{path.relative_to(root).as_posix()}:{lineno}: {line.strip()[:100]}"
                    )
            if path.name in csp_required:
                joined_active = "\n".join(line for _, line in active_lines)
                if csp_policy_re.search(joined_active):
                    csp_seen.add(path.name)

    for req in sorted(csp_required - csp_seen):
        errors.append(f"HTML 出力に有効な Content-Security-Policy (default-src 'none') が見つかりません: {req}")

    return errors


def run_all(root: Path, require_assets: bool = False, require_git: bool = False) -> list[str]:
    errors: list[str] = []
    errors.extend(check_solution_projects(root))
    errors.extend(check_repo_hygiene(root, require_git=require_git))
    errors.extend(check_dependencies_and_licenses(root, require_assets=require_assets))
    errors.extend(check_markdown_links(root))
    errors.extend(check_offline_html_static(root))
    return errors


def main(argv: list[str] | None = None) -> int:
    configure_stdio_utf8()
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=ROOT)
    parser.add_argument("--require-assets", action="store_true", help="project.assets.json / .nuspec が無い場合をエラーにする")
    parser.add_argument("--require-git", action="store_true", help=".git が存在しない場合もエラーにする")
    args = parser.parse_args(argv)

    errors = run_all(args.root.resolve(), require_assets=args.require_assets, require_git=args.require_git)
    if errors:
        print(f"[guardrails] 違反が {len(errors)} 件見つかりました:", file=sys.stderr)
        for err in errors:
            print(f"  - {err}", file=sys.stderr)
        return 1
    print("[guardrails] 全項目合格（ソリューション登録・衛生・依存/ライセンス・リンク/アンカー・オフラインHTML）")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
