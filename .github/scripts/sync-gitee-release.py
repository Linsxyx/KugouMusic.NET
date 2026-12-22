#!/usr/bin/env python3
"""Sync desktop Velopack update files from a GitHub Release to Gitee fixed update source."""

from __future__ import annotations

import argparse
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
from typing import Any
from urllib.parse import quote, urlencode

REQUIRED_INDEX_CHANNELS: tuple[str, ...] = (
    "win-x64",
    "win-arm64",
    "linux-x64",
    "linux-arm64",
    "osx-x64",
    "osx-arm64",
    "win",
    "linux",
    "osx",
)
REQUIRED_INDEX_FILES: tuple[str, ...] = tuple(
    f"releases.{channel}.json" for channel in REQUIRED_INDEX_CHANNELS
)

SAFE_FILENAME_RE = re.compile(r"^[A-Za-z0-9._-]+$")
SHA256_RE = re.compile(r"^[0-9A-Fa-f]{64}$")

DEFAULT_GITHUB_REPO = "Linsxyx/KugouMusic.NET"
DEFAULT_GITEE_OWNER = "Linsxyx"
DEFAULT_GITEE_REPO = "KAMusic"
DEFAULT_GITEE_TAG = "v1.0.0"
DEFAULT_GITEE_BRANCH = "master"
DEFAULT_GITEE_RELEASE_NAME = "Gitee更新源"

DEFAULT_MAX_FILE_BYTES = 100 * 1024 * 1024  # Gitee community single-file limit (100 MiB)
WARN_FILE_BYTES = 95 * 1000 * 1000
DEFAULT_ROLLING_QUOTA_BYTES = 900 * 1024 * 1024  # Leave safety headroom under Gitee 1 GB repo limit

TRANSIENT_HTTP_STATUSES = {408, 429, 500, 502, 503, 504}
UTC_PLUS_8 = timezone(timedelta(hours=8))


class SyncError(RuntimeError):
    """Raised when sync validation or remote API operations fail."""


class HttpError(SyncError):
    """Raised on non-2xx HTTP responses."""

    def __init__(self, status: int, url: str, body: str) -> None:
        self.status = status
        self.url = url
        self.body = body
        preview = body.strip().replace("\n", " ")[:400]
        super().__init__(f"HTTP {status} for {url}: {preview}")


@dataclass(frozen=True)
class ExpectedPackage:
    filename: str
    version: str
    size: int
    sha256: str


@dataclass(frozen=True)
class SyncFile:
    name: str
    size: int
    path: Path | None
    sha256: str | None = None


@dataclass(frozen=True)
class SyncPayload:
    tag: str
    version: str
    source_url: str | None
    index_files: tuple[SyncFile, ...]
    package_files: tuple[SyncFile, ...]

    @property
    def all_files(self) -> tuple[SyncFile, ...]:
        return self.package_files + self.index_files

    @property
    def expected_sizes(self) -> dict[str, int]:
        return {item.name: item.size for item in self.all_files}

    @property
    def total_bytes(self) -> int:
        return sum(item.size for item in self.all_files)


@dataclass(frozen=True)
class RemoteAttachment:
    id: int
    name: str
    size: int


def log(message: str) -> None:
    print(f"[sync-gitee] {message}", flush=True)


def format_mb(num_bytes: int) -> str:
    return f"{num_bytes / (1024 * 1024):.2f} MB"


def quote_curl_config(value: str) -> str:
    escaped = (
        value.replace("\\", "\\\\")
        .replace('"', '\\"')
        .replace("\r", "\\r")
        .replace("\n", "\\n")
        .replace("\t", "\\t")
    )
    return f'"{escaped}"'


def redact_secrets(text: str, secrets: tuple[str, ...]) -> str:
    redacted = text
    for secret in secrets:
        if secret:
            redacted = redacted.replace(secret, "***")
    return redacted


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest().upper()


def validate_filename(name: str) -> None:
    if not name or not SAFE_FILENAME_RE.match(name) or ".." in name:
        raise SyncError(f"Unsafe or unexpected filename in release manifest: {name!r}")


def parse_index_files(
    index_contents: dict[str, bytes],
    expected_version: str | None = None,
) -> tuple[str, dict[str, ExpectedPackage]]:
    """Validate all 9 Velopack channel index JSONs and extract referenced packages."""
    missing = [name for name in REQUIRED_INDEX_FILES if name not in index_contents]
    if missing:
        raise SyncError(f"Missing required Velopack index file(s): {', '.join(missing)}")

    resolved_version = expected_version
    packages: dict[str, ExpectedPackage] = {}

    for index_name in REQUIRED_INDEX_FILES:
        try:
            parsed = json.loads(index_contents[index_name].decode("utf-8"))
        except Exception as exc:
            raise SyncError(f"Invalid JSON in {index_name}: {exc}") from exc

        assets = parsed.get("Assets") if isinstance(parsed, dict) else None
        if not isinstance(assets, list) or not assets:
            raise SyncError(f"Index {index_name} has no Assets entries")

        for asset in assets:
            if not isinstance(asset, dict):
                raise SyncError(f"Index {index_name} contains non-object asset entry")
            filename = str(asset.get("FileName", "")).strip()
            version = str(asset.get("Version", "")).strip()
            sha256 = str(asset.get("SHA256", "")).strip().upper()
            size = asset.get("Size")

            validate_filename(filename)
            if not filename.endswith(".nupkg"):
                raise SyncError(f"Index {index_name} references non-.nupkg file: {filename}")
            if not version:
                raise SyncError(f"Index {index_name} asset {filename} is missing Version")
            if not isinstance(size, int) or size <= 0:
                raise SyncError(f"Index {index_name} asset {filename} has invalid Size: {size!r}")
            if not SHA256_RE.match(sha256):
                raise SyncError(f"Index {index_name} asset {filename} has invalid SHA256: {sha256!r}")

            if resolved_version is None:
                resolved_version = version
            elif version != resolved_version:
                raise SyncError(
                    f"Version mismatch in {index_name}: asset {filename} has {version}, expected {resolved_version}"
                )

            candidate = ExpectedPackage(
                filename=filename,
                version=version,
                size=size,
                sha256=sha256,
            )
            existing = packages.get(filename)
            if existing is not None and existing != candidate:
                raise SyncError(
                    f"Conflicting metadata for {filename} across index files: {existing} vs {candidate}"
                )
            packages[filename] = candidate

    if resolved_version is None or not packages:
        raise SyncError("No update packages found in Velopack index files")

    return resolved_version, packages


class CurlTransport:
    """Thin wrapper around curl using 0600 config files so secrets never appear in argv."""

    def __init__(self, secrets_to_redact: tuple[str, ...] = ()) -> None:
        self._secrets = tuple(s for s in secrets_to_redact if s)

    def request(
        self,
        method: str,
        url: str,
        *,
        headers: dict[str, str] | None = None,
        query: dict[str, str] | None = None,
        form_urlencoded: dict[str, str] | None = None,
        multipart_fields: dict[str, str] | None = None,
        multipart_file: tuple[str, Path] | None = None,
        output_path: Path | None = None,
        follow_redirects: bool = False,
        max_time: int = 60,
        speed_limit: int | None = None,
        speed_time: int | None = None,
        retries: int = 3,
        retry_delay: float = 3.0,
        http11: bool = True,
    ) -> tuple[int, bytes]:
        full_url = f"{url}?{urlencode(query)}" if query else url
        display_url = url  # Never log query params (may contain access_token)

        last_error: Exception | None = None
        for attempt in range(1, retries + 1):
            with tempfile.TemporaryDirectory(prefix="sync-gitee-curl-") as tmpdir:
                tmp = Path(tmpdir)
                cfg_path = tmp / "curl.cfg"
                body_path = output_path if output_path is not None else (tmp / "response.bin")

                cfg_lines = [
                    "silent",
                    "show-error",
                    f"request = {quote_curl_config(method)}",
                    f"url = {quote_curl_config(full_url)}",
                    f"output = {quote_curl_config(str(body_path))}",
                    'write-out = "%{http_code}"',
                    "connect-timeout = 30",
                    f"max-time = {max_time}",
                    'user-agent = "KaMusic-Gitee-Sync/1.0"',
                ]
                if http11:
                    cfg_lines.append("http1.1")
                if follow_redirects:
                    cfg_lines.append("location")
                if speed_limit is not None and speed_time is not None:
                    cfg_lines.append(f"speed-limit = {speed_limit}")
                    cfg_lines.append(f"speed-time = {speed_time}")

                for key, val in (headers or {}).items():
                    cfg_lines.append(f"header = {quote_curl_config(f'{key}: {val}')}")
                for key, val in (form_urlencoded or {}).items():
                    cfg_lines.append(f"data-urlencode = {quote_curl_config(f'{key}={val}')}")
                for key, val in (multipart_fields or {}).items():
                    cfg_lines.append(f"form-string = {quote_curl_config(f'{key}={val}')}")
                if multipart_file is not None:
                    field_name, file_path = multipart_file
                    cfg_lines.append(f"form = {quote_curl_config(f'{field_name}=@{file_path}')}")

                cfg_path.write_text("\n".join(cfg_lines) + "\n", encoding="utf-8")
                os.chmod(cfg_path, 0o600)

                proc = subprocess.run(
                    ["curl", "-K", str(cfg_path)],
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                )

                if proc.returncode != 0:
                    stderr = redact_secrets(proc.stderr.strip(), self._secrets)
                    last_error = SyncError(
                        f"curl failed (exit {proc.returncode}) for {method} {display_url}: {stderr}"
                    )
                    if attempt < retries:
                        sleep_s = retry_delay * (2 ** (attempt - 1))
                        log(f"Attempt {attempt}/{retries} failed ({last_error}); retrying in {sleep_s:.0f}s...")
                        time.sleep(sleep_s)
                        continue
                    raise last_error

                status_str = proc.stdout.strip()
                try:
                    status = int(status_str)
                except ValueError as exc:
                    raise SyncError(
                        f"Unexpected curl HTTP status {status_str!r} for {method} {display_url}"
                    ) from exc

                data = b"" if output_path is not None else body_path.read_bytes()
                if status in TRANSIENT_HTTP_STATUSES and attempt < retries:
                    body_preview = redact_secrets(
                        (body_path.read_bytes() if output_path is not None and body_path.exists() else data)
                        .decode("utf-8", errors="replace")[:300],
                        self._secrets,
                    )
                    sleep_s = retry_delay * (2 ** (attempt - 1))
                    log(
                        f"Transient HTTP {status} for {method} {display_url} ({body_preview}); "
                        f"retrying in {sleep_s:.0f}s (attempt {attempt}/{retries})..."
                    )
                    time.sleep(sleep_s)
                    continue

                return status, data

        assert last_error is not None
        raise last_error


class GitHubReleaseClient:
    """Fetches GitHub Release metadata and assets."""

    def __init__(self, repo: str, token: str | None = None) -> None:
        self.repo = repo
        self.token = token or ""
        self._http = CurlTransport(secrets_to_redact=(self.token,))

    def _headers(self, accept: str = "application/vnd.github+json") -> dict[str, str]:
        headers = {
            "Accept": accept,
            "X-GitHub-Api-Version": "2022-11-28",
        }
        if self.token:
            headers["Authorization"] = f"Bearer {self.token}"
        return headers

    def get_release(self, tag: str | None) -> dict[str, Any]:
        if tag:
            url = f"https://api.github.com/repos/{self.repo}/releases/tags/{quote(tag, safe='')}"
        else:
            url = f"https://api.github.com/repos/{self.repo}/releases/latest"

        status, body = self._http.request("GET", url, headers=self._headers(), retries=3)
        if status != 200:
            raise HttpError(status, url, body.decode("utf-8", errors="replace"))
        return json.loads(body.decode("utf-8"))

    def download_asset(self, asset: dict[str, Any], dest: Path) -> None:
        # Use API asset URL when authenticated (works for private repos too), browser URL otherwise.
        if self.token and asset.get("url"):
            url = str(asset["url"])
            headers = self._headers(accept="application/octet-stream")
        else:
            url = str(asset["browser_download_url"])
            headers = {}

        status, _ = self._http.request(
            "GET",
            url,
            headers=headers,
            output_path=dest,
            follow_redirects=True,
            max_time=300,
            speed_limit=10240,
            speed_time=60,
            retries=4,
            retry_delay=4.0,
        )
        if status != 200:
            err_body = dest.read_text(encoding="utf-8", errors="replace") if dest.exists() else ""
            if dest.exists():
                dest.unlink()
            raise HttpError(status, url, err_body)


class GiteeClient:
    """Client for Gitee OpenAPI v5 release & attach_files endpoints."""

    def __init__(self, owner: str, repo: str, token: str | None = None) -> None:
        self.owner = owner
        self.repo = repo
        self.token = token or ""
        self._base = f"https://gitee.com/api/v5/repos/{quote(owner, safe='')}/{quote(repo, safe='')}"
        self._http = CurlTransport(secrets_to_redact=(self.token,))

    def _require_token(self) -> str:
        if not self.token:
            raise SyncError("GITEE_TOKEN is required for non-dry-run operations.")
        return self.token

    def get_release_by_tag(self, tag: str) -> dict[str, Any] | None:
        url = f"{self._base}/releases/tags/{quote(tag, safe='')}"
        query = {"access_token": self.token} if self.token else None
        status, body = self._http.request("GET", url, query=query, retries=3)
        if status == 404:
            return None
        if status != 200:
            raise HttpError(status, url, body.decode("utf-8", errors="replace"))
        return json.loads(body.decode("utf-8"))

    def create_release(self, tag: str, name: str, body: str, target_commitish: str) -> dict[str, Any]:
        token = self._require_token()
        url = f"{self._base}/releases"
        status, resp = self._http.request(
            "POST",
            url,
            form_urlencoded={
                "access_token": token,
                "tag_name": tag,
                "name": name,
                "body": body,
                "prerelease": "false",
                "target_commitish": target_commitish,
            },
            retries=3,
        )
        if status not in (200, 201):
            raise HttpError(status, url, resp.decode("utf-8", errors="replace"))
        return json.loads(resp.decode("utf-8"))

    def update_release(self, release_id: int, tag: str, name: str, body: str) -> dict[str, Any]:
        token = self._require_token()
        url = f"{self._base}/releases/{release_id}"
        status, resp = self._http.request(
            "PATCH",
            url,
            form_urlencoded={
                "access_token": token,
                "tag_name": tag,
                "name": name,
                "body": body,
                "prerelease": "false",
            },
            retries=3,
        )
        if status != 200:
            raise HttpError(status, url, resp.decode("utf-8", errors="replace"))
        return json.loads(resp.decode("utf-8"))

    def list_attach_files(self, release_id: int) -> list[RemoteAttachment]:
        url = f"{self._base}/releases/{release_id}/attach_files"
        seen_ids: set[int] = set()
        attachments: list[RemoteAttachment] = []
        page = 1
        per_page = 100

        while True:
            query: dict[str, str] = {"page": str(page), "per_page": str(per_page)}
            if self.token:
                query["access_token"] = self.token
            status, body = self._http.request("GET", url, query=query, retries=3)
            if status != 200:
                raise HttpError(status, url, body.decode("utf-8", errors="replace"))
            items = json.loads(body.decode("utf-8"))
            if not isinstance(items, list):
                raise SyncError(f"Unexpected attach_files response for release {release_id}: {items!r}")

            for item in items:
                aid = int(item["id"])
                if aid in seen_ids:
                    continue
                seen_ids.add(aid)
                attachments.append(
                    RemoteAttachment(
                        id=aid,
                        name=str(item["name"]),
                        size=int(item.get("size", 0)),
                    )
                )

            if len(items) < per_page:
                break
            page += 1
            if page > 50:
                raise SyncError("Aborting pagination after 50 pages of Gitee attach_files")

        return attachments

    def upload_attach_file(self, release_id: int, file_path: Path) -> RemoteAttachment:
        token = self._require_token()
        local_size = file_path.stat().st_size
        url = f"{self._base}/releases/{release_id}/attach_files"
        status, body = self._http.request(
            "POST",
            url,
            multipart_fields={"access_token": token},
            multipart_file=("file", file_path),
            max_time=600,
            speed_limit=10240,
            speed_time=60,
            retries=4,
            retry_delay=5.0,
        )
        if status not in (200, 201):
            raise HttpError(status, url, body.decode("utf-8", errors="replace"))

        parsed = json.loads(body.decode("utf-8"))
        if not isinstance(parsed, dict) or "id" not in parsed or "name" not in parsed:
            raise SyncError(f"Unexpected upload response for {file_path.name}: {parsed!r}")

        uploaded = RemoteAttachment(
            id=int(parsed["id"]),
            name=str(parsed["name"]),
            size=int(parsed.get("size", local_size)),
        )
        if uploaded.name != file_path.name:
            raise SyncError(
                f"Uploaded filename mismatch: sent {file_path.name}, Gitee returned {uploaded.name}"
            )
        if uploaded.size != local_size:
            raise SyncError(
                f"Uploaded size mismatch for {file_path.name}: local {local_size} != remote {uploaded.size}"
            )
        return uploaded

    def delete_attach_file(self, release_id: int, attach_file_id: int) -> None:
        token = self._require_token()
        url = f"{self._base}/releases/{release_id}/attach_files/{attach_file_id}"
        status, body = self._http.request(
            "DELETE",
            url,
            query={"access_token": token},
            retries=3,
        )
        if status not in (200, 204, 404):
            raise HttpError(status, url, body.decode("utf-8", errors="replace"))

    def fetch_public_download(self, target_tag: str, filename: str) -> bytes:
        url = (
            f"https://gitee.com/{quote(self.owner, safe='')}/{quote(self.repo, safe='')}"
            f"/releases/download/{quote(target_tag, safe='')}/{quote(filename, safe='')}"
        )
        status, body = self._http.request(
            "GET",
            url,
            follow_redirects=True,
            max_time=60,
            retries=3,
        )
        if status != 200:
            raise HttpError(status, url, body.decode("utf-8", errors="replace"))
        return body


def enforce_file_size_limits(files: tuple[SyncFile, ...], max_file_bytes: int) -> None:
    for item in files:
        if item.size > max_file_bytes:
            raise SyncError(
                f"File {item.name} is {format_mb(item.size)}, exceeding Gitee single-file limit "
                f"({format_mb(max_file_bytes)})."
            )
        if item.size >= WARN_FILE_BYTES:
            log(f"WARNING: {item.name} is {format_mb(item.size)}, approaching Gitee 100 MB limit.")


def prepare_payload_from_local_dir(
    local_dir: Path,
    *,
    tag: str | None,
    version: str | None,
    max_file_bytes: int,
) -> SyncPayload:
    if not local_dir.is_dir():
        raise SyncError(f"Local directory does not exist: {local_dir}")

    expected_version = version or (tag.lstrip("v") if tag else None)
    index_contents: dict[str, bytes] = {}
    index_files: list[SyncFile] = []

    for index_name in REQUIRED_INDEX_FILES:
        index_path = local_dir / index_name
        if not index_path.is_file():
            raise SyncError(f"Missing required index file in {local_dir}: {index_name}")
        content = index_path.read_bytes()
        index_contents[index_name] = content
        index_files.append(SyncFile(name=index_name, size=len(content), path=index_path))

    resolved_version, expected_packages = parse_index_files(
        index_contents,
        expected_version=expected_version,
    )
    resolved_tag = tag or f"v{resolved_version}"

    package_files: list[SyncFile] = []
    for filename in sorted(expected_packages):
        spec = expected_packages[filename]
        pkg_path = local_dir / filename
        if not pkg_path.is_file():
            raise SyncError(f"Missing referenced package in {local_dir}: {filename}")
        actual_size = pkg_path.stat().st_size
        if actual_size != spec.size:
            raise SyncError(
                f"Size mismatch for {filename}: actual {actual_size} != manifest {spec.size}"
            )
        actual_sha = sha256_file(pkg_path)
        if actual_sha != spec.sha256:
            raise SyncError(
                f"SHA256 mismatch for {filename}: actual {actual_sha} != manifest {spec.sha256}"
            )
        package_files.append(
            SyncFile(name=filename, size=actual_size, path=pkg_path, sha256=actual_sha)
        )

    payload = SyncPayload(
        tag=resolved_tag,
        version=resolved_version,
        source_url=None,
        index_files=tuple(index_files),
        package_files=tuple(package_files),
    )
    enforce_file_size_limits(payload.all_files, max_file_bytes)
    return payload


def prepare_payload_from_github(
    gh_client: GitHubReleaseClient,
    staging_dir: Path,
    *,
    tag: str | None,
    allow_prerelease: bool,
    download_packages: bool,
    max_file_bytes: int,
) -> SyncPayload:
    release = gh_client.get_release(tag)
    release_tag = str(release.get("tag_name", "")).strip()
    if not release_tag:
        raise SyncError("GitHub Release response is missing tag_name")
    if release.get("draft"):
        raise SyncError(f"Refusing to sync draft GitHub Release: {release_tag}")
    if release.get("prerelease") and not allow_prerelease:
        raise SyncError(
            f"Refusing to sync prerelease {release_tag} to stable Gitee feed "
            "(pass --allow-prerelease to override)"
        )
    if not release_tag.startswith("v"):
        raise SyncError(f"Refusing to sync non-desktop release tag: {release_tag}")

    assets_by_name: dict[str, dict[str, Any]] = {}
    for asset in release.get("assets", []):
        name = str(asset.get("name", "")).strip()
        if name:
            assets_by_name[name] = asset

    missing_indexes = [name for name in REQUIRED_INDEX_FILES if name not in assets_by_name]
    if missing_indexes:
        raise SyncError(
            f"GitHub Release {release_tag} is missing required Velopack index file(s): "
            f"{', '.join(missing_indexes)}"
        )

    index_contents: dict[str, bytes] = {}
    index_files: list[SyncFile] = []
    for index_name in REQUIRED_INDEX_FILES:
        dest = staging_dir / index_name
        gh_client.download_asset(assets_by_name[index_name], dest)
        raw = dest.read_bytes()
        index_contents[index_name] = raw
        index_files.append(SyncFile(name=index_name, size=len(raw), path=dest))

    expected_version = release_tag[1:]
    resolved_version, expected_packages = parse_index_files(
        index_contents,
        expected_version=expected_version,
    )

    package_files: list[SyncFile] = []
    for filename in sorted(expected_packages):
        spec = expected_packages[filename]
        asset = assets_by_name.get(filename)
        if asset is None:
            raise SyncError(
                f"GitHub Release {release_tag} is missing package referenced by index JSON: {filename}"
            )
        remote_size = int(asset.get("size", 0))
        if remote_size != spec.size:
            raise SyncError(
                f"GitHub asset size mismatch for {filename}: asset {remote_size} != index {spec.size}"
            )
        if remote_size > max_file_bytes:
            raise SyncError(
                f"GitHub asset {filename} is {format_mb(remote_size)}, exceeding Gitee single-file limit "
                f"({format_mb(max_file_bytes)})."
            )

        if download_packages:
            dest = staging_dir / filename
            log(f"Downloading {filename} ({format_mb(remote_size)}) from GitHub Release {release_tag}...")
            gh_client.download_asset(asset, dest)
            actual_size = dest.stat().st_size
            if actual_size != spec.size:
                raise SyncError(
                    f"Downloaded size mismatch for {filename}: {actual_size} != {spec.size}"
                )
            actual_sha = sha256_file(dest)
            if actual_sha != spec.sha256:
                raise SyncError(
                    f"Downloaded SHA256 mismatch for {filename}: {actual_sha} != {spec.sha256}"
                )
            package_files.append(
                SyncFile(name=filename, size=actual_size, path=dest, sha256=actual_sha)
            )
        else:
            package_files.append(
                SyncFile(name=filename, size=remote_size, path=None, sha256=spec.sha256)
            )

    payload = SyncPayload(
        tag=release_tag,
        version=resolved_version,
        source_url=release.get("html_url"),
        index_files=tuple(index_files),
        package_files=tuple(package_files),
    )
    enforce_file_size_limits(payload.all_files, max_file_bytes)
    return payload


def build_release_body(payload: SyncPayload, synced_at: datetime | None = None) -> str:
    now = synced_at or datetime.now(UTC_PLUS_8)
    lines = [
        DEFAULT_GITEE_RELEASE_NAME,
        "",
        f"- 当前同步版本：{payload.tag}",
        f"- 同步时间：{now.strftime('%Y-%m-%d %H:%M:%S')} UTC+8",
    ]
    if payload.source_url:
        lines.append(f"- 来源：{payload.source_url}")
    return "\n".join(lines)


def sync_to_gitee(
    gitee: GiteeClient,
    payload: SyncPayload,
    *,
    target_tag: str = DEFAULT_GITEE_TAG,
    target_branch: str = DEFAULT_GITEE_BRANCH,
    release_name: str = DEFAULT_GITEE_RELEASE_NAME,
    rolling_quota_bytes: int = DEFAULT_ROLLING_QUOTA_BYTES,
    dry_run: bool = False,
) -> None:
    log(
        f"Prepared payload for {payload.tag} (version={payload.version}): "
        f"{len(payload.package_files)} packages + {len(payload.index_files)} indexes, "
        f"total {format_mb(payload.total_bytes)}"
    )

    release = gitee.get_release_by_tag(target_tag)
    existing: list[RemoteAttachment] = []
    if release is not None:
        release_id = int(release["id"])
        existing = gitee.list_attach_files(release_id)
        log(
            f"Found Gitee release {target_tag} (id={release_id}) with "
            f"{len(existing)} attachments ({format_mb(sum(a.size for a in existing))})"
        )
    else:
        release_id = -1
        log(f"Gitee release {target_tag} does not exist yet; will create on branch {target_branch}.")

    existing_total = sum(a.size for a in existing)
    expected_names = set(payload.expected_sizes)
    index_name_set = set(REQUIRED_INDEX_FILES)

    stale_packages = [
        att for att in existing if att.name not in expected_names and att.name not in index_name_set
    ]
    pre_prune = (existing_total + payload.total_bytes) > rolling_quota_bytes

    if dry_run:
        log("=== DRY RUN PLAN (no changes sent to Gitee) ===")
        log(
            f"Mode: {'pre-prune stale packages first (quota guard)' if pre_prune else 'zero-downtime rolling update'} "
            f"(existing={format_mb(existing_total)}, new={format_mb(payload.total_bytes)}, "
            f"rolling ceiling={format_mb(rolling_quota_bytes)})"
        )
        if release is None:
            log(f"Would create Gitee release tag={target_tag} name={release_name!r} target={target_branch}")
        if pre_prune and stale_packages:
            for att in stale_packages:
                log(f"  [Pre-delete stale] {att.name} (id={att.id}, {format_mb(att.size)})")
        for item in payload.package_files:
            dups = [a for a in existing if a.name == item.name]
            if dups:
                log(f"  [Replace package] {item.name} ({format_mb(item.size)}, replacing {len(dups)} existing)")
            else:
                log(f"  [Upload package]  {item.name} ({format_mb(item.size)})")
        for item in payload.index_files:
            dups = [a for a in existing if a.name == item.name]
            log(f"  [Swap index]      {item.name} ({item.size} B, replacing {len(dups)} existing)")
        if not pre_prune and stale_packages:
            for att in stale_packages:
                log(f"  [Post-delete stale] {att.name} (id={att.id}, {format_mb(att.size)})")
        log(f"Would update Gitee release body to record {payload.tag}")
        return

    if release is None:
        release = gitee.create_release(
            tag=target_tag,
            name=release_name,
            body=build_release_body(payload),
            target_commitish=target_branch,
        )
        release_id = int(release["id"])
        log(f"Created Gitee release {target_tag} (id={release_id})")

    existing_by_name: dict[str, list[RemoteAttachment]] = {}
    for att in existing:
        existing_by_name.setdefault(att.name, []).append(att)

    # Quota guard: if keeping old + new packages simultaneously risks hitting Gitee's 1 GB limit,
    # remove obsolete packages before uploading the new ones.
    if pre_prune and stale_packages:
        log(
            f"Existing ({format_mb(existing_total)}) + new ({format_mb(payload.total_bytes)}) exceeds "
            f"rolling ceiling ({format_mb(rolling_quota_bytes)}); pruning stale packages first."
        )
        for att in stale_packages:
            log(f"Pre-deleting stale attachment {att.name} (id={att.id}, {format_mb(att.size)})...")
            gitee.delete_attach_file(release_id, att.id)

    uploaded_ids: dict[str, int] = {}

    # Phase A: Upload all new .nupkg packages while existing releases.*.json still serve the previous version.
    for pkg in payload.package_files:
        assert pkg.path is not None
        for old in existing_by_name.get(pkg.name, []):
            log(f"Deleting same-name package before re-upload: {old.name} (id={old.id})...")
            gitee.delete_attach_file(release_id, old.id)
        log(f"Uploading package {pkg.name} ({format_mb(pkg.size)})...")
        uploaded = gitee.upload_attach_file(release_id, pkg.path)
        uploaded_ids[pkg.name] = uploaded.id
        log(f"Uploaded {uploaded.name} -> id={uploaded.id}")

    # Phase B: Swap all 9 releases.*.json files now that every referenced .nupkg is already live.
    for idx in payload.index_files:
        assert idx.path is not None
        for old in existing_by_name.get(idx.name, []):
            log(f"Deleting old index {old.name} (id={old.id})...")
            gitee.delete_attach_file(release_id, old.id)
        log(f"Uploading index {idx.name} ({idx.size} B)...")
        uploaded = gitee.upload_attach_file(release_id, idx.path)
        uploaded_ids[idx.name] = uploaded.id

    # Phase C: Prune obsolete packages and any leftover duplicate attachments.
    current_attachments = gitee.list_attach_files(release_id)
    for att in current_attachments:
        keep_id = uploaded_ids.get(att.name)
        if keep_id is None or att.id != keep_id:
            log(f"Deleting obsolete attachment {att.name} (id={att.id}, {format_mb(att.size)})...")
            gitee.delete_attach_file(release_id, att.id)

    # Phase D: Post-sync verification & Release description update.
    final_attachments = gitee.list_attach_files(release_id)
    final_by_name: dict[str, list[RemoteAttachment]] = {}
    for att in final_attachments:
        final_by_name.setdefault(att.name, []).append(att)

    expected_sizes = payload.expected_sizes
    problems: list[str] = []
    for name, expected_size in sorted(expected_sizes.items()):
        entries = final_by_name.get(name, [])
        if len(entries) != 1:
            problems.append(f"{name}: expected 1 attachment, found {len(entries)}")
        elif entries[0].size != expected_size:
            problems.append(f"{name}: expected size {expected_size}, found {entries[0].size}")
    unexpected = sorted(set(final_by_name) - set(expected_sizes))
    if unexpected:
        problems.append(f"unexpected leftover attachments: {', '.join(unexpected)}")
    if problems:
        raise SyncError("Post-sync Gitee verification failed: " + "; ".join(problems))

    # Verify the public redirect download endpoint serves the newly published version.
    probe_index = REQUIRED_INDEX_FILES[0]
    probe_versions: set[str] = set()
    for probe_attempt in range(1, 4):
        try:
            probe_raw = gitee.fetch_public_download(target_tag, probe_index)
            probe_json = json.loads(probe_raw.decode("utf-8"))
            probe_versions = {str(a.get("Version", "")) for a in probe_json.get("Assets", [])}
            if payload.version in probe_versions:
                break
        except Exception as exc:
            if probe_attempt == 3:
                raise SyncError(f"Public download probe for {probe_index} failed: {exc}") from exc
        if probe_attempt < 3:
            log(f"Public download probe attempt {probe_attempt}/3 not yet reflecting {payload.version}; retrying...")
            time.sleep(2.0)
    if payload.version not in probe_versions:
        raise SyncError(
            f"Public download probe for {probe_index} returned versions {probe_versions}, "
            f"expected {payload.version}"
        )

    gitee.update_release(
        release_id=release_id,
        tag=target_tag,
        name=release_name,
        body=build_release_body(payload),
    )
    log(
        f"Sync complete! Verified {len(final_attachments)} attachments "
        f"({format_mb(sum(a.size for a in final_attachments))}) and public index {probe_index} == {payload.version}."
    )


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Sync Velopack desktop update files from GitHub Release (or local dir) to Gitee Release."
    )
    parser.add_argument(
        "--github-repo",
        default=os.environ.get("GITHUB_REPOSITORY", DEFAULT_GITHUB_REPO),
        help=f"Source GitHub repository in owner/name format (default: {DEFAULT_GITHUB_REPO})",
    )
    parser.add_argument(
        "--tag",
        default="",
        help="Source GitHub Release tag (e.g. v5.1.6). Omit to use the latest stable GitHub Release.",
    )
    parser.add_argument(
        "--local-dir",
        default="",
        help="Optional local directory containing releases.*.json and *.nupkg instead of downloading from GitHub.",
    )
    parser.add_argument(
        "--version",
        default="",
        help="Optional version override when using --local-dir (e.g. 5.1.6).",
    )
    parser.add_argument(
        "--gitee-owner",
        default=os.environ.get("GITEE_OWNER", DEFAULT_GITEE_OWNER),
        help=f"Target Gitee owner (default: {DEFAULT_GITEE_OWNER})",
    )
    parser.add_argument(
        "--gitee-repo",
        default=os.environ.get("GITEE_REPO", DEFAULT_GITEE_REPO),
        help=f"Target Gitee repository (default: {DEFAULT_GITEE_REPO})",
    )
    parser.add_argument(
        "--gitee-tag",
        default=os.environ.get("GITEE_RELEASE_TAG", DEFAULT_GITEE_TAG),
        help=f"Fixed Gitee Release tag serving SimpleWebSource (default: {DEFAULT_GITEE_TAG})",
    )
    parser.add_argument(
        "--gitee-branch",
        default=os.environ.get("GITEE_TARGET_BRANCH", DEFAULT_GITEE_BRANCH),
        help=f"Branch used if the Gitee Release must be created (default: {DEFAULT_GITEE_BRANCH})",
    )
    parser.add_argument(
        "--gitee-release-name",
        default=os.environ.get("GITEE_RELEASE_NAME", DEFAULT_GITEE_RELEASE_NAME),
        help=f"Display name of the Gitee Release (default: {DEFAULT_GITEE_RELEASE_NAME})",
    )
    parser.add_argument(
        "--allow-prerelease",
        action="store_true",
        help="Allow syncing a GitHub prerelease to Gitee (disabled by default).",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Validate manifest and print sync plan without modifying Gitee.",
    )
    parser.add_argument(
        "--verify-downloads",
        action="store_true",
        help="Also download and SHA256-verify .nupkg files during --dry-run.",
    )
    parser.add_argument(
        "--max-file-bytes",
        type=int,
        default=DEFAULT_MAX_FILE_BYTES,
        help="Maximum allowed single-file size in bytes (default: 100 MiB).",
    )
    parser.add_argument(
        "--rolling-quota-bytes",
        type=int,
        default=DEFAULT_ROLLING_QUOTA_BYTES,
        help="Safety threshold in bytes for overlap before pre-pruning stale packages (default: 900 MiB).",
    )
    return parser.parse_args(argv)


def main(argv: list[str]) -> int:
    args = parse_args(argv)
    gitee_token = os.environ.get("GITEE_TOKEN", "").strip()
    github_token = os.environ.get("GITHUB_TOKEN", "").strip()

    if not args.dry_run and not gitee_token:
        log("ERROR: GITEE_TOKEN environment variable is empty.")
        return 1

    gitee = GiteeClient(args.gitee_owner, args.gitee_repo, token=gitee_token or None)

    with tempfile.TemporaryDirectory(prefix="sync-gitee-stage-") as staging_root:
        staging_dir = Path(staging_root)
        if args.local_dir:
            payload = prepare_payload_from_local_dir(
                Path(args.local_dir).resolve(),
                tag=args.tag or None,
                version=args.version or None,
                max_file_bytes=args.max_file_bytes,
            )
        else:
            gh = GitHubReleaseClient(args.github_repo, token=github_token or None)
            payload = prepare_payload_from_github(
                gh,
                staging_dir,
                tag=args.tag.strip() or None,
                allow_prerelease=args.allow_prerelease,
                download_packages=(not args.dry_run) or args.verify_downloads,
                max_file_bytes=args.max_file_bytes,
            )

        sync_to_gitee(
            gitee,
            payload,
            target_tag=args.gitee_tag,
            target_branch=args.gitee_branch,
            release_name=args.gitee_release_name,
            rolling_quota_bytes=args.rolling_quota_bytes,
            dry_run=args.dry_run,
        )

    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main(sys.argv[1:]))
    except SyncError as exc:
        log(f"ERROR: {exc}")
        raise SystemExit(1)
