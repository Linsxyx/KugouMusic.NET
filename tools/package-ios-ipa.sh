#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
if [[ $# -gt 1 ]]; then
    echo "Usage: BUILD_VERSION=v1.2.3 $0 [output.ipa|directory]" >&2
    exit 2
fi
output="${1:-$root/artifacts/ios}"
if [[ "$output" != *.ipa ]]; then output="${output%/}/KaMusic-ios-arm64-unsigned.ipa"; fi
mkdir -p "$(dirname "$output")"
output="$(cd "$(dirname "$output")" && pwd)/$(basename "$output")"
cd "$root"
./tools/fetch-bass-ios.sh --check

project=src/Apps/KaMusic.iOS/KaMusic.iOS.csproj
args=(-p:EnableCodeSigning=false -p:BuildIpa=false -p:ArchiveOnBuild=false)
if [[ -n "${BUILD_VERSION:-}" ]]; then args+=("-p:BUILD_VERSION=$BUILD_VERSION"); fi
if [[ -n "${GITHUB_RUN_NUMBER:-}" ]]; then args+=("-p:ApplicationVersion=$GITHUB_RUN_NUMBER"); fi
# This SDK checks the exact Xcode minor. Limit the exception to the tested pair.
if [[ "$(xcodebuild -version | awk 'NR==1 {print $2}')" == 27.3 &&
      "$(dotnet msbuild "$project" -getProperty:RecommendedXcodeVersion -p:RuntimeIdentifier=ios-arm64)" == 27.2 ]]; then
    echo "Using Xcode 27.3 with the .NET iOS 27.2 workload."
    args+=(-p:ValidateXcodeVersion=false)
fi
dotnet publish "$project" -c Release -r ios-arm64 "${args[@]}"

work="$(mktemp -d "$(dirname "$output")/.ipa.XXXXXXXX")"
trap 'rm -rf "$work"' EXIT
bundle=Payload/KaMusic.iOS.app
mkdir "$work/Payload"
cp -R src/Apps/KaMusic.iOS/bin/Release/net10.0-ios/ios-arm64/KaMusic.iOS.app "$work/$bundle"
cd "$work"
if [[ -e "$bundle/embedded.mobileprovision" || -e "$bundle/_CodeSignature" ]]; then
    echo "Unexpected signed app bundle. Clean the Release output and retry." >&2
    exit 1
fi
# un4seen archives may omit the executable bit on framework binaries.
libraries=(bass bass_fx bassloud bassflac bassape bassdsd basswebm)
for lib in "${libraries[@]}"; do
    chmod +x "$bundle/Frameworks/$lib.framework/$lib"
done
zip -qry app.ipa Payload
unzip -Z1 app.ipa > entries.txt
verify() {
    if ! grep -Fxq "$1" entries.txt || [[ ! -s "$1" ]]; then
        echo "Missing IPA binary: $1" >&2
        exit 1
    fi
    if [[ "$(lipo -archs "$1")" != arm64 ]]; then
        echo "Expected only arm64: $1" >&2
        exit 1
    fi
    xcrun vtool -show-build "$1" | grep -Eq 'platform IOS$|cmd LC_VERSION_MIN_IPHONEOS$'
}
verify "$bundle/KaMusic.iOS"
for lib in "${libraries[@]}"; do
    verify "$bundle/Frameworks/$lib.framework/$lib"
done
mv app.ipa "$output"
echo "Verified unsigned IPA: $output"
wc -c "$output"
shasum -a 256 "$output"
