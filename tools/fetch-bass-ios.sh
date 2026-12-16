#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dest="$root/src/Libraries/SimpleAudio/runtimes/ios"
libraries=(bass bass_fx bassloud bassflac bassape bassdsd basswebm)

check() {
    local library bundle slice framework
    for library in "${libraries[@]}"; do
        bundle="$1/$library.xcframework"
        plutil -lint -s "$bundle/Info.plist"
        for slice in ios-arm64_armv7_armv7s ios-arm64_i386_x86_64-simulator; do
            framework="$bundle/$slice/$library.framework"
            plutil -lint -s "$framework/Info.plist"
            lipo "$framework/$library" -verify_arch arm64
            if [[ "$slice" == *-simulator ]]; then
                xcrun vtool -arch arm64 -show-build "$framework/$library" | grep -Eq 'platform IOSSIMULATOR$'
            else
                xcrun vtool -arch arm64 -show-build "$framework/$library" | grep -Eq 'platform IOS$|cmd LC_VERSION_MIN_IPHONEOS$'
            fi
        done
    done
    echo "Verified all 7 iOS BASS frameworks (device and simulator)."
}

if [[ $# -eq 1 && $1 == --check ]]; then
    check "$dest"
    exit
elif [[ $# -ne 0 ]]; then
    echo "Usage: $0 [--check]" >&2
    exit 2
fi

mkdir -p "$dest"
work="$(mktemp -d "$dest/.fetch.XXXXXXXX")"
trap 'rm -rf "$work"' EXIT
for library in "${libraries[@]}"; do
    base=https://www.un4seen.com/files
    if [[ $library == bass_fx ]]; then base="$base/z/0"; fi
    archive="${library}24-ios.zip"
    echo "Fetching $archive"
    curl -fsSL --retry 3 --connect-timeout 15 --max-time 120 "$base/$archive" -o "$work/$archive"
    unzip -q "$work/$archive" "$library.xcframework/*" -d "$work"
done
check "$work"
for library in "${libraries[@]}"; do
    rm -rf "$dest/$library.xcframework"
    mv "$work/$library.xcframework" "$dest/"
done
