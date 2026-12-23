#!/usr/bin/env python3
"""Sync desktop Velopack and Android APK update files from a GitHub Release to Cloudflare R2."""

from __future__ import annotations

import argparse
from dataclasses import dataclass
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
from urllib.parse import quote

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
PACKAGE_VERSION_RE = re.compile(
    r"^(?:win-x64|win-arm64|linux-x64|linux-arm64|osx-x64|osx-arm64)-"
    r"KugouAvaloniaPlayer-"
    r"(?P<version>\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)-"
    r"(?:win-x64|win-arm64|linux-x64|linux-arm64|osx-x64|osx-arm64)-full\.nupkg$"
)
ANDROID_VERSION_KEY_RE = re.compile(
    r"^v(?P<version>\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)/(?P<name>[A-Za-z0-9._-]+\.apk)$"
)
SEMVER_RE = re.compile(
    r"^(?P<major>0|[1-9]\d*)\.(?P<minor>0|[1-9]\d*)\.(?P<patch>0|[1-9]\d*)"
    r"(?:-(?P<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$"
)

DEFAULT_GITHUB_REPO = "Linsxyx/KugouMusic.NET"
DEFAULT_PREFIX = "desktop"
DEFAULT_PUBLIC_BASE_URL = "https://update.kamusic.org/desktop/"
DEFAULT_ANDROID_PREFIX = "android"
DEFAULT_ANDROID_PUBLIC_BASE_URL = "https://update.kamusic.org/android/"
DEFAULT_RETAIN_VERSIONS = 2

PACKAGE_CACHE_CONTROL = "public, max-age=31536000, immutable"
INDEX_CACHE_CONTROL = "no-cache, max-age=0"
ANDROID_FEED_FILENAME = "releases.json"
APK_CONTENT_TYPE = "application/vnd.android.package-archive"

TRANSIENT_HTTP_STATUSES = {408, 429, 500, 502, 503, 504}


class SyncError(RuntimeError):
    """Raised when manifest validation or remote sync fails."""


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
class AndroidSyncPayload:
    tag: str
    version: str
    published_at: str
    html_url: str
    body: str
    prerelease: bool
    apk_files: tuple[SyncFile, ...]

    @property
    def total_bytes(self) -> int:
        return sum(item.size for item in self.apk_files)


@dataclass(frozen=True)
class RemoteObject:
    key: str
    size: int


def log(message: str) -> None:
    print(f"[sync-r2] {message}", flush=True)


def format_mb(num_bytes: int) -> str:
    return f"{num_bytes / (1024 * 1024):.2f} MB"


def normalize_prefix(prefix: str) -> str:
    cleaned = prefix.strip().strip("/")
    return f"{cleaned}/" if cleaned else ""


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


def semver_sort_key(version: str) -> tuple | None:
    match = SEMVER_RE.match(version)
    if not match:
        return None
    major = int(match.group("major"))
    minor = int(match.group("minor"))
    patch = int(match.group("patch"))
    pre = match.group("pre")
    if pre is None:
        return (major, minor, patch, 1, ())
    pre_parts = tuple(
        (0, int(part)) if part.isdigit() else (1, part)
        for part in pre.split(".")
    )
    return (major, minor, patch, 0, pre_parts)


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


def select_keys_to_prune(
    remote_objects: list[RemoteObject],
    *,
    prefix: str,
    current_version: str,
    current_filenames: set[str],
    retain_versions: int,
) -> list[RemoteObject]:
    """Identify obsolete Velopack package keys under prefix while keeping recent versions."""
    if retain_versions < 1:
        raise SyncError("retain_versions must be >= 1")

    versioned_packages: dict[str, list[RemoteObject]] = {}
    obsolete: list[RemoteObject] = []

    for obj in remote_objects:
        if prefix and not obj.key.startswith(prefix):
            continue
        rel = obj.key[len(prefix) :]
        if "/" in rel:
            # Never touch nested directories below prefix.
            continue
        if rel in current_filenames:
            continue
        match = PACKAGE_VERSION_RE.match(rel)
        if match:
            ver = match.group("version")
            versioned_packages.setdefault(ver, []).append(obj)

    kept_versions: set[str] = {current_version}
    if retain_versions > 1:
        other_versions: list[tuple[tuple, str]] = []
        for ver in versioned_packages:
            if ver == current_version:
                continue
            key = semver_sort_key(ver)
            if key is not None:
                other_versions.append((key, ver))
        other_versions.sort(key=lambda item: item[0], reverse=True)
        for _, ver in other_versions[: retain_versions - 1]:
            kept_versions.add(ver)

    for ver, objs in sorted(versioned_packages.items()):
        if ver not in kept_versions:
            obsolete.extend(objs)

    return obsolete


def select_android_keys_to_prune(
    remote_objects: list[RemoteObject],
    *,
    prefix: str,
    current_version: str,
    current_keys: set[str],
    retain_versions: int,
) -> list[RemoteObject]:
    """Identify obsolete versioned Android APK keys under android/v<ver>/*.apk."""
    if retain_versions < 1:
        raise SyncError("retain_versions must be >= 1")

    versioned_apks: dict[str, list[RemoteObject]] = {}
    obsolete: list[RemoteObject] = []

    for obj in remote_objects:
        if prefix and not obj.key.startswith(prefix):
            continue
        if obj.key in current_keys:
            continue
        rel = obj.key[len(prefix) :]
        match = ANDROID_VERSION_KEY_RE.match(rel)
        if match:
            ver = match.group("version")
            versioned_apks.setdefault(ver, []).append(obj)

    kept_versions: set[str] = {current_version}
    if retain_versions > 1:
        other_versions: list[tuple[tuple, str]] = []
        for ver in versioned_apks:
            if ver == current_version:
                continue
            key = semver_sort_key(ver)
            if key is not None:
                other_versions.append((key, ver))
        other_versions.sort(key=lambda item: item[0], reverse=True)
        for _, ver in other_versions[: retain_versions - 1]:
            kept_versions.add(ver)

    for ver, objs in sorted(versioned_apks.items()):
        if ver not in kept_versions:
            obsolete.extend(objs)

    return obsolete


def build_android_feed_json(payload: AndroidSyncPayload, public_base_url: str) -> bytes:
    """Build a GitHub-Releases-compatible JSON feed pointing APK assets to Cloudflare R2."""
    base = public_base_url.rstrip("/")
    assets = []
    for apk in payload.apk_files:
        entry: dict[str, Any] = {
            "name": apk.name,
            "size": apk.size,
            "browser_download_url": f"{base}/{quote(payload.tag, safe='')}/{quote(apk.name, safe='')}",
        }
        if apk.sha256:
            entry["sha256"] = apk.sha256
        assets.append(entry)

    feed = [
        {
            "tag_name": payload.tag,
            "draft": False,
            "prerelease": payload.prerelease,
            "published_at": payload.published_at,
            "html_url": payload.html_url,
            "body": payload.body,
            "assets": assets,
        }
    ]
    return (json.dumps(feed, ensure_ascii=False, indent=2) + "\n").encode("utf-8")


class CurlTransport:
    """Thin curl wrapper using 0600 temp config files so secrets never appear in argv."""

    def __init__(self, secrets_to_redact: tuple[str, ...] = ()) -> None:
        self._secrets = tuple(s for s in secrets_to_redact if s)

    def request(
        self,
        method: str,
        url: str,
        *,
        headers: dict[str, str] | None = None,
        output_path: Path | None = None,
        follow_redirects: bool = False,
        head_only: bool = False,
        max_time: int = 120,
        retries: int = 3,
        retry_delay: float = 3.0,
    ) -> tuple[int, bytes, dict[str, str]]:
        last_error: Exception | None = None
        for attempt in range(1, retries + 1):
            with tempfile.TemporaryDirectory(prefix="sync-r2-curl-") as tmpdir:
                tmp = Path(tmpdir)
                cfg_path = tmp / "curl.cfg"
                body_path = output_path if output_path is not None else (tmp / "response.bin")
                header_path = tmp / "headers.txt"

                cfg_lines = [
                    "silent",
                    "show-error",
                    f"url = {quote_curl_config(url)}",
                    f"dump-header = {quote_curl_config(str(header_path))}",
                    f"output = {quote_curl_config(str(body_path))}",
                    'write-out = "%{http_code}"',
                    "connect-timeout = 30",
                    f"max-time = {max_time}",
                    'user-agent = "KaMusic-R2-Sync/1.0"',
                ]
                if head_only:
                    cfg_lines.append("head")
                else:
                    cfg_lines.append(f"request = {quote_curl_config(method)}")
                if follow_redirects:
                    cfg_lines.append("location")

                for key, val in (headers or {}).items():
                    cfg_lines.append(f"header = {quote_curl_config(f'{key}: {val}')}")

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
                        f"curl failed (exit {proc.returncode}) for {method} {url}: {stderr}"
                    )
                    if attempt < retries:
                        sleep_s = retry_delay * (2 ** (attempt - 1))
                        log(f"Attempt {attempt}/{retries} failed ({last_error}); retrying in {sleep_s:.0f}s...")
                        time.sleep(sleep_s)
                        continue
                    raise last_error

                try:
                    status = int(proc.stdout.strip())
                except ValueError as exc:
                    raise SyncError(
                        f"Unexpected curl HTTP status {proc.stdout!r} for {method} {url}"
                    ) from exc

                parsed_headers: dict[str, str] = {}
                if header_path.exists():
                    for line in header_path.read_text(encoding="utf-8", errors="replace").splitlines():
                        if line.startswith("HTTP/"):
                            parsed_headers = {}
                        elif ":" in line:
                            k, v = line.split(":", 1)
                            parsed_headers[k.strip().lower()] = v.strip()

                data = b"" if (output_path is not None or head_only) else body_path.read_bytes()
                if status in TRANSIENT_HTTP_STATUSES and attempt < retries:
                    sleep_s = retry_delay * (2 ** (attempt - 1))
                    log(
                        f"Transient HTTP {status} for {method} {url}; "
                        f"retrying in {sleep_s:.0f}s (attempt {attempt}/{retries})..."
                    )
                    time.sleep(sleep_s)
                    continue

                return status, data, parsed_headers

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

        status, body, _ = self._http.request("GET", url, headers=self._headers(), retries=3)
        if status != 200:
            raise HttpError(status, url, body.decode("utf-8", errors="replace"))
        return json.loads(body.decode("utf-8"))

    def download_asset(self, asset: dict[str, Any], dest: Path) -> None:
        if self.token and asset.get("url"):
            url = str(asset["url"])
            headers = self._headers(accept="application/octet-stream")
        else:
            url = str(asset["browser_download_url"])
            headers = {}

        status, _, _ = self._http.request(
            "GET",
            url,
            headers=headers,
            output_path=dest,
            follow_redirects=True,
            max_time=300,
            retries=4,
            retry_delay=4.0,
        )
        if status != 200:
            err_body = dest.read_text(encoding="utf-8", errors="replace") if dest.exists() else ""
            if dest.exists():
                dest.unlink()
            raise HttpError(status, url, err_body)


class R2S3Client:
    """Cloudflare R2 S3-compatible client backed by AWS CLI."""

    def __init__(
        self,
        *,
        bucket: str,
        endpoint_url: str,
        access_key_id: str | None = None,
        secret_access_key: str | None = None,
        public_base_url: str | None = None,
    ) -> None:
        self.bucket = bucket
        self.endpoint_url = endpoint_url.rstrip("/")
        self.access_key_id = access_key_id or ""
        self.secret_access_key = secret_access_key or ""
        self.public_base_url = (public_base_url or "").rstrip("/")
        self._secrets = tuple(s for s in (self.access_key_id, self.secret_access_key) if s)
        self._http = CurlTransport(secrets_to_redact=self._secrets)

    def _aws_env(self) -> dict[str, str]:
        if not self.access_key_id or not self.secret_access_key:
            raise SyncError("R2_ACCESS_KEY_ID and R2_SECRET_ACCESS_KEY are required.")
        env = os.environ.copy()
        env["AWS_ACCESS_KEY_ID"] = self.access_key_id
        env["AWS_SECRET_ACCESS_KEY"] = self.secret_access_key
        env["AWS_DEFAULT_REGION"] = "auto"
        env["AWS_EC2_METADATA_DISABLED"] = "true"
        # Compatibility with AWS CLI v2.23+ default CRC32 checksum behavior against R2.
        env["AWS_REQUEST_CHECKSUM_CALCULATION"] = "when_required"
        env["AWS_RESPONSE_CHECKSUM_VALIDATION"] = "when_required"
        return env

    def _run_aws(self, args: list[str], *, retries: int = 3, retry_delay: float = 3.0) -> str:
        cmd = ["aws", *args, "--endpoint-url", self.endpoint_url]
        last_error: Exception | None = None
        for attempt in range(1, retries + 1):
            proc = subprocess.run(
                cmd,
                env=self._aws_env(),
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
            )
            if proc.returncode == 0:
                return proc.stdout
            stderr = redact_secrets(proc.stderr.strip(), self._secrets)
            last_error = SyncError(f"aws {' '.join(args[:2])} failed (exit {proc.returncode}): {stderr}")
            if attempt < retries:
                sleep_s = retry_delay * (2 ** (attempt - 1))
                log(f"Attempt {attempt}/{retries} failed ({last_error}); retrying in {sleep_s:.0f}s...")
                time.sleep(sleep_s)
                continue
            raise last_error
        assert last_error is not None
        raise last_error

    def list_objects(self, prefix: str) -> list[RemoteObject]:
        objects: list[RemoteObject] = []
        continuation_token: str | None = None
        page = 0

        while True:
            args = [
                "s3api",
                "list-objects-v2",
                "--bucket",
                self.bucket,
                "--max-keys",
                "1000",
                "--output",
                "json",
            ]
            if prefix:
                args.extend(["--prefix", prefix])
            if continuation_token:
                args.extend(["--continuation-token", continuation_token])

            raw = self._run_aws(args, retries=3)
            parsed = json.loads(raw) if raw.strip() else {}
            for item in parsed.get("Contents", []) or []:
                objects.append(
                    RemoteObject(
                        key=str(item["Key"]),
                        size=int(item.get("Size", 0)),
                    )
                )

            if not parsed.get("IsTruncated"):
                break
            continuation_token = parsed.get("NextContinuationToken")
            if not continuation_token:
                break
            page += 1
            if page > 50:
                raise SyncError("Aborting R2 pagination after 50 pages")

        return objects

    def upload_file(
        self,
        key: str,
        file_path: Path,
        *,
        content_type: str,
        cache_control: str,
    ) -> None:
        self._run_aws(
            [
                "s3",
                "cp",
                str(file_path),
                f"s3://{self.bucket}/{key}",
                "--content-type",
                content_type,
                "--cache-control",
                cache_control,
                "--no-progress",
            ],
            retries=4,
            retry_delay=4.0,
        )

    def delete_object(self, key: str) -> None:
        self._run_aws(
            [
                "s3api",
                "delete-object",
                "--bucket",
                self.bucket,
                "--key",
                key,
            ],
            retries=3,
        )

    def fetch_public_url(self, url: str) -> bytes:
        status, body, _ = self._http.request(
            "GET",
            url,
            follow_redirects=True,
            max_time=60,
            retries=3,
        )
        if status != 200:
            raise HttpError(status, url, body.decode("utf-8", errors="replace"))
        return body

    def head_public_url(self, url: str) -> tuple[int, dict[str, str]]:
        status, _, headers = self._http.request(
            "HEAD",
            url,
            follow_redirects=True,
            head_only=True,
            max_time=60,
            retries=3,
        )
        return status, headers

    def fetch_public_file(self, filename: str) -> bytes:
        if not self.public_base_url:
            raise SyncError("public_base_url is empty")
        return self.fetch_public_url(f"{self.public_base_url}/{quote(filename, safe='')}")

    def head_public_file(self, filename: str) -> tuple[int, dict[str, str]]:
        if not self.public_base_url:
            raise SyncError("public_base_url is empty")
        return self.head_public_url(f"{self.public_base_url}/{quote(filename, safe='')}")


def prepare_payload_from_local_dir(
    local_dir: Path,
    *,
    tag: str | None,
    version: str | None,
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

    return SyncPayload(
        tag=resolved_tag,
        version=resolved_version,
        source_url=None,
        index_files=tuple(index_files),
        package_files=tuple(package_files),
    )


def prepare_android_payload_from_local_dir(
    local_dir: Path,
    *,
    tag: str,
    version: str,
    github_repo: str = DEFAULT_GITHUB_REPO,
) -> AndroidSyncPayload | None:
    apk_paths = sorted(p for p in local_dir.glob("*.apk") if p.is_file())
    if not apk_paths:
        return None

    apk_files: list[SyncFile] = []
    for path in apk_paths:
        validate_filename(path.name)
        apk_files.append(
            SyncFile(
                name=path.name,
                size=path.stat().st_size,
                path=path,
                sha256=sha256_file(path),
            )
        )

    return AndroidSyncPayload(
        tag=tag,
        version=version,
        published_at="",
        html_url=f"https://github.com/{github_repo}/releases/tag/{tag}",
        body="",
        prerelease="-" in version,
        apk_files=tuple(apk_files),
    )


def validate_github_release(release: dict[str, Any], *, allow_prerelease: bool) -> str:
    release_tag = str(release.get("tag_name", "")).strip()
    if not release_tag:
        raise SyncError("GitHub Release response is missing tag_name")
    if release.get("draft"):
        raise SyncError(f"Refusing to sync draft GitHub Release: {release_tag}")
    if release.get("prerelease") and not allow_prerelease:
        raise SyncError(
            f"Refusing to sync prerelease {release_tag} to stable R2 feed "
            "(pass --allow-prerelease to override)"
        )
    if not release_tag.startswith("v"):
        raise SyncError(f"Refusing to sync non-desktop release tag: {release_tag}")
    return release_tag


def prepare_payload_from_release(
    gh_client: GitHubReleaseClient,
    release: dict[str, Any],
    staging_dir: Path,
    *,
    allow_prerelease: bool,
    download_packages: bool,
) -> SyncPayload:
    release_tag = validate_github_release(release, allow_prerelease=allow_prerelease)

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

    return SyncPayload(
        tag=release_tag,
        version=resolved_version,
        source_url=release.get("html_url"),
        index_files=tuple(index_files),
        package_files=tuple(package_files),
    )


def prepare_android_payload_from_release(
    gh_client: GitHubReleaseClient,
    release: dict[str, Any],
    staging_dir: Path,
    *,
    allow_prerelease: bool,
    download_packages: bool,
) -> AndroidSyncPayload | None:
    release_tag = validate_github_release(release, allow_prerelease=allow_prerelease)
    version = release_tag[1:]

    apk_assets: list[dict[str, Any]] = []
    for asset in release.get("assets", []):
        name = str(asset.get("name", "")).strip()
        if name.lower().endswith(".apk"):
            validate_filename(name)
            apk_assets.append(asset)

    if not apk_assets:
        return None

    apk_assets.sort(key=lambda item: str(item.get("name", "")))
    apk_files: list[SyncFile] = []
    for asset in apk_assets:
        name = str(asset["name"]).strip()
        remote_size = int(asset.get("size", 0))
        if remote_size <= 0:
            raise SyncError(f"GitHub Android asset {name} has invalid size: {remote_size}")

        if download_packages:
            dest = staging_dir / name
            log(f"Downloading {name} ({format_mb(remote_size)}) from GitHub Release {release_tag}...")
            gh_client.download_asset(asset, dest)
            actual_size = dest.stat().st_size
            if actual_size != remote_size:
                raise SyncError(
                    f"Downloaded size mismatch for {name}: {actual_size} != {remote_size}"
                )
            actual_sha = sha256_file(dest)
            apk_files.append(
                SyncFile(name=name, size=actual_size, path=dest, sha256=actual_sha)
            )
        else:
            apk_files.append(SyncFile(name=name, size=remote_size, path=None, sha256=None))

    html_url = str(release.get("html_url") or f"https://github.com/{gh_client.repo}/releases/tag/{release_tag}")
    return AndroidSyncPayload(
        tag=release_tag,
        version=version,
        published_at=str(release.get("published_at") or ""),
        html_url=html_url,
        body=str(release.get("body") or ""),
        prerelease=bool(release.get("prerelease")),
        apk_files=tuple(apk_files),
    )


def prepare_payload_from_github(
    gh_client: GitHubReleaseClient,
    staging_dir: Path,
    *,
    tag: str | None,
    allow_prerelease: bool,
    download_packages: bool,
) -> SyncPayload:
    release = gh_client.get_release(tag)
    return prepare_payload_from_release(
        gh_client,
        release,
        staging_dir,
        allow_prerelease=allow_prerelease,
        download_packages=download_packages,
    )


def sync_to_r2(
    r2: R2S3Client,
    payload: SyncPayload,
    *,
    prefix: str = DEFAULT_PREFIX,
    retain_versions: int = DEFAULT_RETAIN_VERSIONS,
    verify_public: bool = True,
    dry_run: bool = False,
) -> None:
    norm_prefix = normalize_prefix(prefix)
    log(
        f"Prepared desktop payload for {payload.tag} (version={payload.version}): "
        f"{len(payload.package_files)} packages + {len(payload.index_files)} indexes, "
        f"total {format_mb(payload.total_bytes)}, target prefix={norm_prefix or '<root>'}"
    )

    existing_objects: list[RemoteObject] = []
    if not dry_run or (r2.access_key_id and r2.secret_access_key):
        existing_objects = r2.list_objects(norm_prefix)
        log(
            f"Found {len(existing_objects)} existing desktop objects under {norm_prefix or '<root>'} "
            f"({format_mb(sum(o.size for o in existing_objects))})"
        )

    current_filenames = set(payload.expected_sizes)
    to_prune = select_keys_to_prune(
        existing_objects,
        prefix=norm_prefix,
        current_version=payload.version,
        current_filenames=current_filenames,
        retain_versions=retain_versions,
    )

    if dry_run:
        log("=== DRY RUN PLAN (Desktop - no changes sent to Cloudflare R2) ===")
        for item in payload.package_files:
            log(f"  [PUT package] {norm_prefix}{item.name} ({format_mb(item.size)}, Cache-Control: {PACKAGE_CACHE_CONTROL})")
        for item in payload.index_files:
            log(f"  [PUT index]   {norm_prefix}{item.name} ({item.size} B, Cache-Control: {INDEX_CACHE_CONTROL})")
        if to_prune:
            for obj in to_prune:
                log(f"  [DELETE old]  {obj.key} ({format_mb(obj.size)})")
        else:
            log(f"  [PRUNE]       No obsolete desktop packages to delete (retain_versions={retain_versions})")
        return

    # Phase A: Upload all new .nupkg packages before updating any releases.*.json index.
    for pkg in payload.package_files:
        assert pkg.path is not None
        key = f"{norm_prefix}{pkg.name}"
        log(f"Uploading package {key} ({format_mb(pkg.size)})...")
        r2.upload_file(
            key,
            pkg.path,
            content_type="application/octet-stream",
            cache_control=PACKAGE_CACHE_CONTROL,
        )

    # Phase B: Atomically overwrite all 9 releases.*.json index files with no-cache headers.
    for idx in payload.index_files:
        assert idx.path is not None
        key = f"{norm_prefix}{idx.name}"
        log(f"Uploading index {key} ({idx.size} B)...")
        r2.upload_file(
            key,
            idx.path,
            content_type="application/json; charset=utf-8",
            cache_control=INDEX_CACHE_CONTROL,
        )

    # Phase C: Re-list and verify all 15 current objects exist with exact sizes, then prune old versions.
    current_objects = r2.list_objects(norm_prefix)
    current_by_key = {obj.key: obj for obj in current_objects}
    problems: list[str] = []
    for name, expected_size in sorted(payload.expected_sizes.items()):
        key = f"{norm_prefix}{name}"
        obj = current_by_key.get(key)
        if obj is None:
            problems.append(f"missing {key}")
        elif obj.size != expected_size:
            problems.append(f"{key}: expected {expected_size} B, found {obj.size} B")
    if problems:
        raise SyncError("Post-upload desktop R2 verification failed: " + "; ".join(problems))

    obsolete = select_keys_to_prune(
        current_objects,
        prefix=norm_prefix,
        current_version=payload.version,
        current_filenames=current_filenames,
        retain_versions=retain_versions,
    )
    for obj in obsolete:
        log(f"Deleting obsolete desktop package {obj.key} ({format_mb(obj.size)})...")
        r2.delete_object(obj.key)

    # Phase D: Probe the public custom domain to verify end-to-end HTTPS serving.
    if verify_public and r2.public_base_url:
        probe_index = REQUIRED_INDEX_FILES[0]
        probe_versions: set[str] = set()
        probe_pkg_name: str | None = None
        probe_pkg_size: int | None = None

        for attempt in range(1, 4):
            try:
                raw = r2.fetch_public_file(probe_index)
                parsed = json.loads(raw.decode("utf-8"))
                assets = parsed.get("Assets", [])
                probe_versions = {str(a.get("Version", "")) for a in assets}
                if payload.version in probe_versions and assets:
                    probe_pkg_name = str(assets[0].get("FileName", ""))
                    probe_pkg_size = int(assets[0].get("Size", 0))
                    break
            except Exception as exc:
                if attempt == 3:
                    raise SyncError(f"Public desktop index probe failed for {probe_index}: {exc}") from exc
            if attempt < 3:
                log(f"Public desktop probe attempt {attempt}/3 did not see {payload.version} yet; retrying...")
                time.sleep(2.0)

        if payload.version not in probe_versions or not probe_pkg_name:
            raise SyncError(
                f"Public desktop index {probe_index} returned versions {probe_versions}, expected {payload.version}"
            )

        status, headers = r2.head_public_file(probe_pkg_name)
        if status != 200:
            raise SyncError(f"Public HEAD probe for {probe_pkg_name} returned HTTP {status}")
        cl = headers.get("content-length")
        if cl is not None and probe_pkg_size is not None and int(cl) != probe_pkg_size:
            raise SyncError(
                f"Public HEAD Content-Length mismatch for {probe_pkg_name}: {cl} != {probe_pkg_size}"
            )
        log(
            f"Public desktop probe verified: {r2.public_base_url}/{probe_index} == {payload.version}, "
            f"HEAD {probe_pkg_name} == HTTP 200 ({format_mb(probe_pkg_size or 0)})"
        )

    final_count = len(current_objects) - len(obsolete)
    log(
        f"Desktop sync complete! {len(payload.all_files)} current files verified on R2 "
        f"(total objects under {norm_prefix or '<root>'}: {final_count}, pruned: {len(obsolete)})."
    )


def sync_android_to_r2(
    r2: R2S3Client,
    payload: AndroidSyncPayload,
    *,
    prefix: str = DEFAULT_ANDROID_PREFIX,
    public_base_url: str = DEFAULT_ANDROID_PUBLIC_BASE_URL,
    retain_versions: int = DEFAULT_RETAIN_VERSIONS,
    verify_public: bool = True,
    dry_run: bool = False,
) -> None:
    norm_prefix = normalize_prefix(prefix)
    clean_public_base = public_base_url.rstrip("/")
    feed_bytes = build_android_feed_json(payload, clean_public_base)
    feed_key = f"{norm_prefix}{ANDROID_FEED_FILENAME}"
    expected_sizes: dict[str, int] = {
        f"{norm_prefix}{payload.tag}/{apk.name}": apk.size for apk in payload.apk_files
    }
    expected_sizes[feed_key] = len(feed_bytes)

    log(
        f"Prepared Android payload for {payload.tag} (version={payload.version}): "
        f"{len(payload.apk_files)} APKs + {ANDROID_FEED_FILENAME}, "
        f"total {format_mb(payload.total_bytes)}, target prefix={norm_prefix or '<root>'}"
    )

    existing_objects: list[RemoteObject] = []
    if not dry_run or (r2.access_key_id and r2.secret_access_key):
        existing_objects = r2.list_objects(norm_prefix)
        log(
            f"Found {len(existing_objects)} existing Android objects under {norm_prefix or '<root>'} "
            f"({format_mb(sum(o.size for o in existing_objects))})"
        )

    current_keys = set(expected_sizes)
    to_prune = select_android_keys_to_prune(
        existing_objects,
        prefix=norm_prefix,
        current_version=payload.version,
        current_keys=current_keys,
        retain_versions=retain_versions,
    )

    if dry_run:
        log("=== DRY RUN PLAN (Android - no changes sent to Cloudflare R2) ===")
        for apk in payload.apk_files:
            log(
                f"  [PUT apk]     {norm_prefix}{payload.tag}/{apk.name} "
                f"({format_mb(apk.size)}, Cache-Control: {PACKAGE_CACHE_CONTROL})"
            )
        log(
            f"  [PUT feed]    {feed_key} ({len(feed_bytes)} B, Cache-Control: {INDEX_CACHE_CONTROL})"
        )
        if to_prune:
            for obj in to_prune:
                log(f"  [DELETE old]  {obj.key} ({format_mb(obj.size)})")
        else:
            log(f"  [PRUNE]       No obsolete Android APKs to delete (retain_versions={retain_versions})")
        return

    # Phase A: Upload all versioned Android APKs before publishing android/releases.json.
    for apk in payload.apk_files:
        assert apk.path is not None
        key = f"{norm_prefix}{payload.tag}/{apk.name}"
        log(f"Uploading Android APK {key} ({format_mb(apk.size)})...")
        r2.upload_file(
            key,
            apk.path,
            content_type=APK_CONTENT_TYPE,
            cache_control=PACKAGE_CACHE_CONTROL,
        )

    # Phase B: Atomically overwrite android/releases.json with no-cache headers.
    with tempfile.TemporaryDirectory(prefix="sync-r2-android-feed-") as tmpdir:
        feed_path = Path(tmpdir) / ANDROID_FEED_FILENAME
        feed_path.write_bytes(feed_bytes)
        log(f"Uploading Android feed {feed_key} ({len(feed_bytes)} B)...")
        r2.upload_file(
            feed_key,
            feed_path,
            content_type="application/json; charset=utf-8",
            cache_control=INDEX_CACHE_CONTROL,
        )

    # Phase C: Verify all uploaded Android keys exist with exact sizes, then prune obsolete versions.
    current_objects = r2.list_objects(norm_prefix)
    current_by_key = {obj.key: obj for obj in current_objects}
    problems: list[str] = []
    for key, expected_size in sorted(expected_sizes.items()):
        obj = current_by_key.get(key)
        if obj is None:
            problems.append(f"missing {key}")
        elif obj.size != expected_size:
            problems.append(f"{key}: expected {expected_size} B, found {obj.size} B")
    if problems:
        raise SyncError("Post-upload Android R2 verification failed: " + "; ".join(problems))

    obsolete = select_android_keys_to_prune(
        current_objects,
        prefix=norm_prefix,
        current_version=payload.version,
        current_keys=current_keys,
        retain_versions=retain_versions,
    )
    for obj in obsolete:
        log(f"Deleting obsolete Android APK {obj.key} ({format_mb(obj.size)})...")
        r2.delete_object(obj.key)

    # Phase D: Probe public custom domain android/releases.json and first APK HEAD.
    if verify_public and clean_public_base:
        feed_url = f"{clean_public_base}/{ANDROID_FEED_FILENAME}"
        probe_apk_url: str | None = None
        probe_apk_size: int | None = None

        for attempt in range(1, 4):
            try:
                raw = r2.fetch_public_url(feed_url)
                parsed = json.loads(raw.decode("utf-8"))
                if isinstance(parsed, list) and parsed:
                    first = parsed[0]
                    if first.get("tag_name") == payload.tag and first.get("assets"):
                        probe_apk_url = str(first["assets"][0]["browser_download_url"])
                        probe_apk_size = int(first["assets"][0]["size"])
                        break
            except Exception as exc:
                if attempt == 3:
                    raise SyncError(f"Public Android feed probe failed for {feed_url}: {exc}") from exc
            if attempt < 3:
                log(f"Public Android probe attempt {attempt}/3 did not see {payload.tag} yet; retrying...")
                time.sleep(2.0)

        if not probe_apk_url:
            raise SyncError(f"Public Android feed {feed_url} did not return tag {payload.tag}")

        status, headers = r2.head_public_url(probe_apk_url)
        if status != 200:
            raise SyncError(f"Public HEAD probe for {probe_apk_url} returned HTTP {status}")
        cl = headers.get("content-length")
        if cl is not None and probe_apk_size is not None and int(cl) != probe_apk_size:
            raise SyncError(
                f"Public HEAD Content-Length mismatch for {probe_apk_url}: {cl} != {probe_apk_size}"
            )
        log(
            f"Public Android probe verified: {feed_url} == {payload.tag}, "
            f"HEAD {probe_apk_url} == HTTP 200 ({format_mb(probe_apk_size or 0)})"
        )

    final_count = len(current_objects) - len(obsolete)
    log(
        f"Android sync complete! {len(expected_sizes)} current files verified on R2 "
        f"(total objects under {norm_prefix or '<root>'}: {final_count}, pruned: {len(obsolete)})."
    )


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Sync Velopack desktop and Android APK update files from GitHub Release (or local dir) to Cloudflare R2."
    )
    parser.add_argument(
        "--github-repo",
        default=os.environ.get("GITHUB_REPOSITORY", DEFAULT_GITHUB_REPO),
        help=f"Source GitHub repository in owner/name format (default: {DEFAULT_GITHUB_REPO})",
    )
    parser.add_argument(
        "--tag",
        default="",
        help="Source GitHub Release tag (e.g. v5.1.8). Omit to use the latest stable GitHub Release.",
    )
    parser.add_argument(
        "--local-dir",
        default="",
        help="Optional local directory containing releases.*.json, *.nupkg, and optional *.apk instead of downloading from GitHub.",
    )
    parser.add_argument(
        "--version",
        default="",
        help="Optional version override when using --local-dir (e.g. 5.1.8).",
    )
    parser.add_argument(
        "--account-id",
        default=os.environ.get("R2_ACCOUNT_ID", ""),
        help="Cloudflare R2 Account ID (used to construct default S3 endpoint URL).",
    )
    parser.add_argument(
        "--endpoint-url",
        default=os.environ.get("R2_ENDPOINT_URL", ""),
        help="Optional full R2 S3 endpoint URL (overrides https://<account-id>.r2.cloudflarestorage.com).",
    )
    parser.add_argument(
        "--bucket",
        default=os.environ.get("R2_BUCKET", ""),
        help="Target Cloudflare R2 bucket name.",
    )
    parser.add_argument(
        "--prefix",
        default=os.environ.get("R2_PREFIX", DEFAULT_PREFIX),
        help=f"Desktop object key prefix inside the bucket (default: {DEFAULT_PREFIX}).",
    )
    parser.add_argument(
        "--public-base-url",
        default=os.environ.get("R2_PUBLIC_BASE_URL", DEFAULT_PUBLIC_BASE_URL),
        help=f"Public custom domain base URL for desktop verification (default: {DEFAULT_PUBLIC_BASE_URL}).",
    )
    parser.add_argument(
        "--android-prefix",
        default=os.environ.get("R2_ANDROID_PREFIX", DEFAULT_ANDROID_PREFIX),
        help=f"Android object key prefix inside the bucket (default: {DEFAULT_ANDROID_PREFIX}).",
    )
    parser.add_argument(
        "--android-public-base-url",
        default=os.environ.get("R2_ANDROID_PUBLIC_BASE_URL", DEFAULT_ANDROID_PUBLIC_BASE_URL),
        help=f"Public custom domain base URL for Android feed/APK URLs (default: {DEFAULT_ANDROID_PUBLIC_BASE_URL}).",
    )
    parser.add_argument(
        "--skip-android",
        action="store_true",
        help="Sync desktop Velopack files only and skip Android APKs.",
    )
    parser.add_argument(
        "--retain-versions",
        type=int,
        default=DEFAULT_RETAIN_VERSIONS,
        help="Number of recent versions' packages/APKs to keep in R2 (default: 2).",
    )
    parser.add_argument(
        "--allow-prerelease",
        action="store_true",
        help="Allow syncing a GitHub prerelease to R2 (disabled by default).",
    )
    parser.add_argument(
        "--skip-public-probe",
        action="store_true",
        help="Skip HTTP verification against the public custom domain after upload.",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Validate manifest and print sync plan without modifying R2.",
    )
    parser.add_argument(
        "--verify-downloads",
        action="store_true",
        help="Also download and SHA256-verify packages during --dry-run.",
    )
    return parser.parse_args(argv)


def main(argv: list[str]) -> int:
    args = parse_args(argv)
    github_token = os.environ.get("GITHUB_TOKEN", "").strip()
    access_key = os.environ.get("R2_ACCESS_KEY_ID", "").strip()
    secret_key = os.environ.get("R2_SECRET_ACCESS_KEY", "").strip()
    account_id = args.account_id.strip()
    bucket = args.bucket.strip()
    endpoint_url = args.endpoint_url.strip() or (
        f"https://{account_id}.r2.cloudflarestorage.com" if account_id else ""
    )

    if not args.dry_run:
        missing = [
            name
            for name, val in (
                ("R2_BUCKET", bucket),
                ("R2_ACCOUNT_ID / R2_ENDPOINT_URL", endpoint_url),
                ("R2_ACCESS_KEY_ID", access_key),
                ("R2_SECRET_ACCESS_KEY", secret_key),
            )
            if not val
        ]
        if missing:
            log(f"ERROR: Missing required R2 configuration: {', '.join(missing)}")
            return 1

    r2 = R2S3Client(
        bucket=bucket or "dry-run-bucket",
        endpoint_url=endpoint_url or "https://example.r2.cloudflarestorage.com",
        access_key_id=access_key or None,
        secret_access_key=secret_key or None,
        public_base_url=args.public_base_url.strip() or None,
    )

    download_packages = (not args.dry_run) or args.verify_downloads
    android_payload: AndroidSyncPayload | None = None

    with tempfile.TemporaryDirectory(prefix="sync-r2-stage-") as staging_root:
        staging_dir = Path(staging_root)
        if args.local_dir:
            local_dir = Path(args.local_dir).resolve()
            desktop_payload = prepare_payload_from_local_dir(
                local_dir,
                tag=args.tag or None,
                version=args.version or None,
            )
            if not args.skip_android and args.android_prefix.strip():
                android_payload = prepare_android_payload_from_local_dir(
                    local_dir,
                    tag=desktop_payload.tag,
                    version=desktop_payload.version,
                    github_repo=args.github_repo,
                )
        else:
            gh = GitHubReleaseClient(args.github_repo, token=github_token or None)
            release = gh.get_release(args.tag.strip() or None)
            desktop_payload = prepare_payload_from_release(
                gh,
                release,
                staging_dir,
                allow_prerelease=args.allow_prerelease,
                download_packages=download_packages,
            )
            if not args.skip_android and args.android_prefix.strip():
                android_payload = prepare_android_payload_from_release(
                    gh,
                    release,
                    staging_dir,
                    allow_prerelease=args.allow_prerelease,
                    download_packages=download_packages,
                )

        sync_to_r2(
            r2,
            desktop_payload,
            prefix=args.prefix,
            retain_versions=args.retain_versions,
            verify_public=not args.skip_public_probe,
            dry_run=args.dry_run,
        )

        if not args.skip_android and args.android_prefix.strip():
            if android_payload is None:
                log(f"No Android APK assets in {desktop_payload.tag}; skipping Android R2 sync.")
            else:
                sync_android_to_r2(
                    r2,
                    android_payload,
                    prefix=args.android_prefix,
                    public_base_url=args.android_public_base_url,
                    retain_versions=args.retain_versions,
                    verify_public=not args.skip_public_probe,
                    dry_run=args.dry_run,
                )

    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main(sys.argv[1:]))
    except SyncError as exc:
        log(f"ERROR: {exc}")
        raise SystemExit(1)
