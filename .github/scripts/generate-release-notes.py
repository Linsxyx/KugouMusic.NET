#!/usr/bin/env python3
"""Generate structured GitHub Release notes from git commit history."""

from __future__ import annotations

import argparse
import os
import re
import subprocess
import sys
from dataclasses import dataclass
from pathlib import Path

SEMVER_TAG_RE = re.compile(
    r"^v(?P<major>0|[1-9]\d*)\.(?P<minor>0|[1-9]\d*)\.(?P<patch>0|[1-9]\d*)"
    r"(?:-(?P<prerelease>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$"
)

CONVENTIONAL_RE = re.compile(
    r"^(?P<type>[A-Za-z]+)(?:\((?P<scope>[^)]+)\))?(?P<breaking>!)?\s*[:：]\s*(?P<desc>.+)$"
)

MERGE_PR_RE = re.compile(
    r"^Merge pull request #(?P<number>\d+) from (?P<owner>[^/\s]+)/"
)

TRAILING_PR_RE = re.compile(r"\s*\(#(?P<number>\d+)\)\s*$")

IGNORED_SUBJECT_PATTERNS = [
    re.compile(r"^Merge (?:branch|remote-tracking branch|tag)\b", re.IGNORECASE),
    re.compile(r"^Revert\s+\"", re.IGNORECASE),
    re.compile(r"^wip\b", re.IGNORECASE),
    re.compile(r"^bump\b", re.IGNORECASE),
    re.compile(r"^release\s+v?\d", re.IGNORECASE),
]

IGNORED_TYPES = {"docs", "doc", "chore", "ci", "build", "test", "tests", "revert"}

GROUP_ORDER = [
    ("breaking", "破坏性变更"),
    ("feat", "新功能"),
    ("fix", "问题修复"),
    ("perf", "性能优化与改进"),
    ("other", "其他变更"),
]

TYPE_TO_GROUP = {
    "feat": "feat",
    "feature": "feat",
    "fix": "fix",
    "bugfix": "fix",
    "hotfix": "fix",
    "perf": "perf",
    "refactor": "perf",
    "improve": "perf",
    "improvement": "perf",
    "enhancement": "perf",
    "style": "perf",
    "ui": "perf",
}

SCOPE_LABELS = {
    "desktop": "桌面端",
    "pc": "桌面端",
    "mobile": "移动端",
    "android": "Android",
    "ios": "iOS",
    "macos": "macOS",
    "mac": "macOS",
    "windows": "Windows",
    "win": "Windows",
    "linux": "Linux",
    "cli": "CLI",
    "core": "核心",
    "audio": "音频",
    "player": "播放",
    "lyrics": "歌词",
    "effects": "特效",
    "profile": "个人页",
    "settings": "设置",
    "update": "更新",
    "ui": "界面",
}


@dataclass(frozen=True)
class PrReference:
    number: int
    author: str


@dataclass(frozen=True)
class CommitEntry:
    sha: str
    subject: str
    body: str


def run_git(repo_root: Path, *args: str, check: bool = True) -> str:
    result = subprocess.run(
        ["git", *args],
        cwd=repo_root,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    if check and result.returncode != 0:
        raise RuntimeError(f"git {' '.join(args)} failed: {result.stderr.strip()}")
    return result.stdout


def ref_exists(repo_root: Path, ref: str) -> bool:
    result = subprocess.run(
        ["git", "rev-parse", "--verify", "--quiet", f"{ref}^{{commit}}"],
        cwd=repo_root,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )
    return result.returncode == 0


def semver_sort_key(tag: str) -> tuple | None:
    match = SEMVER_TAG_RE.match(tag)
    if not match:
        return None
    major = int(match.group("major"))
    minor = int(match.group("minor"))
    patch = int(match.group("patch"))
    pre = match.group("prerelease")
    if pre is None:
        return (major, minor, patch, 1, ())
    pre_parts = tuple(
        (0, int(part)) if part.isdigit() else (1, part)
        for part in pre.split(".")
    )
    return (major, minor, patch, 0, pre_parts)


def find_previous_tag(repo_root: Path, current_tag: str, to_ref: str) -> str | None:
    current_key = semver_sort_key(current_tag)
    current_is_prerelease = "-" in current_tag.lstrip("v")

    raw_tags = run_git(repo_root, "tag", "--merged", to_ref, "--list", "v[0-9]*", check=False)
    candidates: list[tuple[tuple, str, bool]] = []
    for line in raw_tags.splitlines():
        tag = line.strip()
        if not tag or tag == current_tag:
            continue
        key = semver_sort_key(tag)
        if key is None:
            continue
        if current_key is not None and not current_tag.startswith("v0.0.0-") and key >= current_key:
            continue
        is_pre = key[3] == 0
        candidates.append((key, tag, is_pre))

    if not candidates:
        return None

    candidates.sort(key=lambda item: item[0], reverse=True)
    if not current_is_prerelease:
        for _, tag, is_pre in candidates:
            if not is_pre:
                return tag
    return candidates[0][1]


def collect_pr_map(repo_root: Path, rev_range: str) -> dict[str, PrReference]:
    pr_map: dict[str, PrReference] = {}
    output = run_git(
        repo_root,
        "log",
        rev_range,
        "--merges",
        "--format=%H%x1f%P%x1f%s",
        check=False,
    )
    for line in output.splitlines():
        parts = line.split("\x1f")
        if len(parts) != 3:
            continue
        merge_sha, parents_raw, subject = parts
        match = MERGE_PR_RE.match(subject.strip())
        if not match:
            continue
        parents = parents_raw.split()
        if len(parents) < 2:
            continue
        pr_ref = PrReference(number=int(match.group("number")), author=match.group("owner"))
        merged_commits = run_git(
            repo_root,
            "rev-list",
            f"{parents[0]}..{parents[1]}",
            check=False,
        )
        for sha in merged_commits.splitlines():
            sha = sha.strip()
            if sha and sha not in pr_map:
                pr_map[sha] = pr_ref
        pr_map.setdefault(merge_sha, pr_ref)
    return pr_map


def collect_commits(repo_root: Path, rev_range: str | None, to_ref: str) -> list[CommitEntry]:
    args = ["log", "--no-merges", "--format=%H%x1f%s%x1f%b%x1e"]
    if rev_range:
        args.insert(1, rev_range)
    else:
        args.insert(1, to_ref)
        args.insert(2, "-n")
        args.insert(3, "30")

    output = run_git(repo_root, *args, check=False)
    entries: list[CommitEntry] = []
    for record in output.split("\x1e"):
        record = record.strip("\n\r")
        if not record:
            continue
        parts = record.split("\x1f")
        if len(parts) < 2:
            continue
        sha = parts[0].strip()
        subject = parts[1].strip()
        body = parts[2].strip() if len(parts) > 2 else ""
        if sha and subject:
            entries.append(CommitEntry(sha=sha, subject=subject, body=body))
    return entries


def format_scope(raw_scope: str | None) -> str:
    if not raw_scope:
        return ""
    tokens = [token.strip() for token in re.split(r"[,/]", raw_scope) if token.strip()]
    if not tokens:
        return ""
    mapped = [SCOPE_LABELS.get(token.lower(), token) for token in tokens]
    return f"**{' / '.join(mapped)}**："


def normalize_description(desc: str) -> tuple[str, int | None]:
    pr_number: int | None = None
    match = TRAILING_PR_RE.search(desc)
    if match:
        pr_number = int(match.group("number"))
        desc = desc[: match.start()].rstrip()
    return desc.strip(), pr_number


def is_ignored_subject(subject: str) -> bool:
    return any(pattern.search(subject) for pattern in IGNORED_SUBJECT_PATTERNS)


def build_changelog_sections(
    commits: list[CommitEntry],
    pr_map: dict[str, PrReference],
    repo_owner: str,
) -> tuple[dict[str, list[str]], list[str]]:
    grouped: dict[str, list[str]] = {key: [] for key, _ in GROUP_ORDER}
    fallback_items: list[str] = []
    seen_keys: set[tuple[str, str]] = set()
    external_contributors: list[str] = []
    seen_contributors: set[str] = set()

    for commit in commits:
        subject = commit.subject.strip()
        if not subject or is_ignored_subject(subject):
            continue

        pr_ref = pr_map.get(commit.sha)
        conv = CONVENTIONAL_RE.match(subject)
        has_breaking = "BREAKING CHANGE:" in commit.body or "BREAKING-CHANGE:" in commit.body

        if conv:
            commit_type = conv.group("type").lower()
            scope_prefix = format_scope(conv.group("scope"))
            is_breaking = bool(conv.group("breaking")) or has_breaking
            desc, inline_pr = normalize_description(conv.group("desc"))
            if not desc:
                continue

            if commit_type in IGNORED_TYPES and not is_breaking:
                fallback_items.append(f"{scope_prefix}{desc}")
                continue

            group_key = "breaking" if is_breaking else TYPE_TO_GROUP.get(commit_type, "other")
            display_text = f"{scope_prefix}{desc}"
        else:
            desc, inline_pr = normalize_description(subject)
            if not desc:
                continue
            group_key = "breaking" if has_breaking else "other"
            display_text = desc

        dedup_key = (group_key, re.sub(r"\s+", " ", display_text).lower())
        if dedup_key in seen_keys:
            continue
        seen_keys.add(dedup_key)

        suffix_parts: list[str] = []
        pr_number = pr_ref.number if pr_ref else inline_pr
        if pr_number is not None:
            suffix_parts.append(f"#{pr_number}")
        if pr_ref and pr_ref.author.lower() != repo_owner.lower():
            suffix_parts.append(f"@{pr_ref.author}")
            author_lower = pr_ref.author.lower()
            if author_lower not in seen_contributors:
                seen_contributors.add(author_lower)
                external_contributors.append(pr_ref.author)

        if suffix_parts:
            display_text = f"{display_text} ({', '.join(suffix_parts)})"

        grouped[group_key].append(display_text)

    if not any(grouped.values()):
        if fallback_items:
            deduped: list[str] = []
            seen: set[str] = set()
            for item in fallback_items:
                key = item.lower()
                if key not in seen:
                    seen.add(key)
                    deduped.append(item)
            grouped["other"].extend(deduped[:8])
        else:
            grouped["other"].append("常规维护与构建稳定性改进。")

    return grouped, external_contributors


def load_override_notes(repo_root: Path, release_tag: str) -> str | None:
    candidate = repo_root / "docs" / "release-notes" / f"{release_tag}.md"
    if not candidate.is_file():
        return None
    text = candidate.read_text(encoding="utf-8").strip()
    return text or None


def build_downloads_section(repository: str, release_tag: str) -> str:
    base = f"https://github.com/{repository}/releases/download/{release_tag}"
    lines = [
        "## 安装包下载",
        "",
        "| 平台 | 架构 | 推荐安装包 | 便携 / 压缩包 |",
        "| --- | --- | --- | --- |",
        f"| Windows | x64 | [Setup.exe]({base}/KugouAvaloniaPlayer-win-x64.exe) / [.msi]({base}/KugouAvaloniaPlayer-win-x64.msi) | [Portable.zip]({base}/KugouAvaloniaPlayer-win-x64.zip) |",
        f"| Windows | ARM64 | [Setup.exe]({base}/KugouAvaloniaPlayer-win-arm64.exe) / [.msi]({base}/KugouAvaloniaPlayer-win-arm64.msi) | [Portable.zip]({base}/KugouAvaloniaPlayer-win-arm64.zip) |",
        f"| macOS | Apple Silicon | [Setup.pkg]({base}/KugouAvaloniaPlayer-mac-arm64-Setup.pkg) | [.app.zip]({base}/KugouAvaloniaPlayer-mac-arm64.app.zip) |",
        f"| macOS | Intel | [Setup.pkg]({base}/KugouAvaloniaPlayer-mac-x64-Setup.pkg) | [.app.zip]({base}/KugouAvaloniaPlayer-mac-x64.app.zip) |",
        f"| Linux | x64 | [.AppImage]({base}/KugouAvaloniaPlayer-linux-x64.AppImage) | — |",
        f"| Linux | ARM64 | [.AppImage]({base}/KugouAvaloniaPlayer-linux-arm64.AppImage) | — |",
        f"| Android | 64位 (arm64-v8a) | [.apk]({base}/KaMusic-android-arm64-v8a.apk) | — |",
        f"| Android | 32位 (armeabi-v7a) | [.apk]({base}/KaMusic-android-armeabi-v7a.apk) | — |",
        f"| iOS | ARM64 | [无签 .ipa]({base}/KaMusic-ios-arm64-unsigned.ipa) | 需自签安装 |",
        "",
        "> 提示：附件中的 `*.nupkg` 与 `releases.*.json` 为桌面端自动更新元数据，普通用户无需手动下载。",
    ]
    return "\n".join(lines)


def generate_release_notes(
    repo_root: Path,
    repository: str,
    release_tag: str,
    to_ref: str | None = None,
    previous_tag: str | None = None,
) -> str:
    resolved_to_ref = to_ref or (release_tag if ref_exists(repo_root, release_tag) else "HEAD")
    resolved_prev = previous_tag if previous_tag is not None else find_previous_tag(repo_root, release_tag, resolved_to_ref)
    rev_range = f"{resolved_prev}..{resolved_to_ref}" if resolved_prev else None
    repo_owner = repository.split("/", 1)[0] if "/" in repository else repository

    override = load_override_notes(repo_root, release_tag)
    parts: list[str] = []
    include_auto_changelog = True

    if override:
        if re.search(r"^##\s+(更新内容|更新日志|Changelog|Release Notes)\s*$", override, re.MULTILINE | re.IGNORECASE):
            parts.append(override)
            include_auto_changelog = False
        else:
            if re.match(r"^##\s+", override):
                parts.append(override)
            else:
                parts.append(f"## 更新亮点\n\n{override}")

    if include_auto_changelog:
        pr_map = collect_pr_map(repo_root, rev_range) if rev_range else {}
        commits = collect_commits(repo_root, rev_range, resolved_to_ref)
        grouped, contributors = build_changelog_sections(commits, pr_map, repo_owner)

        changelog_lines = ["## 更新内容", ""]
        for key, heading in GROUP_ORDER:
            items = grouped[key]
            if not items:
                continue
            changelog_lines.append(f"### {heading}")
            for item in items:
                changelog_lines.append(f"- {item}")
            changelog_lines.append("")

        if contributors:
            thanks = "、".join(f"@{author}" for author in contributors)
            changelog_lines.append(f"> 感谢本版本贡献者：{thanks}")
            changelog_lines.append("")

        parts.append("\n".join(changelog_lines).rstrip())

    parts.append(build_downloads_section(repository, release_tag))

    if resolved_prev:
        compare_url = f"https://github.com/{repository}/compare/{resolved_prev}...{release_tag}"
        parts.append(f"**Full Changelog**: {compare_url}")

    return "\n\n".join(part.strip() for part in parts if part.strip()) + "\n"


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Generate GitHub Release notes from git history.")
    parser.add_argument("--tag", required=True, help="Target release tag, e.g. v5.1.5")
    parser.add_argument(
        "--repo",
        default=os.environ.get("GITHUB_REPOSITORY", "Linsxyx/KugouMusic.NET"),
        help="GitHub repository in owner/name format",
    )
    parser.add_argument("--to-ref", default=None, help="Git ref representing the target commit (defaults to tag or HEAD)")
    parser.add_argument("--prev-tag", default=None, help="Optional explicit previous tag")
    parser.add_argument("--output", default=None, help="Output file path (prints to stdout if omitted)")
    parser.add_argument("--repo-root", default=".", help="Path to git repository root")
    return parser.parse_args(argv)


def main(argv: list[str]) -> int:
    args = parse_args(argv)
    repo_root = Path(args.repo_root).resolve()
    notes = generate_release_notes(
        repo_root=repo_root,
        repository=args.repo,
        release_tag=args.tag,
        to_ref=args.to_ref,
        previous_tag=args.prev_tag,
    )
    if args.output:
        output_path = Path(args.output)
        output_path.write_text(notes, encoding="utf-8")
    else:
        sys.stdout.write(notes)
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
