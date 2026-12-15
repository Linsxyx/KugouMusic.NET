#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
runtimes="$root/src/Libraries/SimpleAudio/runtimes"
libraries=(bass bass_fx bassloud bassflac bassape bassdsd basswebm)
abis=(arm64-v8a armeabi-v7a x86_64)
rids=(android-arm64 android-arm android-x64)

check() {
    local index library path missing=0
    for index in "${!rids[@]}"; do
        for library in "${libraries[@]}"; do
            path="$runtimes/${rids[index]}/native/lib$library.so"
            if [[ ! -s "$path" ]]; then
                echo "Missing $path" >&2
                missing=1
            fi
        done
    done
    if (( missing )); then return 1; fi
    echo "All Android BASS libraries present (7 libraries × 3 ABIs)."
}

if [[ $# -eq 1 && $1 == --check ]]; then
    check
    exit
elif [[ $# -ne 0 ]]; then
    echo "Usage: $0 [--check]" >&2
    exit 2
fi

work="$(mktemp -d "$runtimes/.bass-android.XXXXXXXX")"
trap 'rm -rf "$work"' EXIT
failed=0
for library in "${libraries[@]}"; do
    archive="${library}24-android.zip"
    # BASS FX is distributed from the add-on directory on un4seen.
    url="https://www.un4seen.com/files/$archive"
    if [[ $library == bass_fx ]]; then
        url="https://www.un4seen.com/files/z/0/$archive"
    fi
    echo "Fetching $archive"
    if ! curl --fail --silent --show-error --location --retry 2 --connect-timeout 15 --max-time 120 \
        "$url" -o "$work/$archive"; then
        failed=1
        continue
    fi
    for index in "${!abis[@]}"; do
        file="lib$library.so"
        entry="libs/${abis[index]}/$file"
        if ! unzip -p "$work/$archive" "$entry" > "$work/$file" || [[ ! -s "$work/$file" ]]; then
            echo "Failed to extract $entry from $archive" >&2
            failed=1
            continue
        fi
        dest="$runtimes/${rids[index]}/native"
        mkdir -p "$dest"
        mv "$work/$file" "$dest/$file"
        echo "Installed ${rids[index]}/native/$file"
    done
done

check
exit "$failed"
