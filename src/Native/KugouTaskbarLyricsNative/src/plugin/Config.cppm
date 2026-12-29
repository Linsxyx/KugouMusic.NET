module;

#include <Windows.h>
#include <dwrite.h>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <mutex>
#include <sstream>
#include <string>
#include <vector>

export module plugin.Config;

constexpr auto hexNibble(const char ch) -> int {
    if (ch >= '0' && ch <= '9') return ch - '0';
    if (ch >= 'A' && ch <= 'F') return ch - 'A' + 10;
    if (ch >= 'a' && ch <= 'f') return ch - 'a' + 10;
    return -1;
}

auto stringToWString(const std::string &value) -> std::wstring {
    if (value.empty()) return {};
    const auto length = MultiByteToWideChar(
        CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), static_cast<int>(value.size()), nullptr, 0);
    if (length <= 0) return {};
    std::wstring result(static_cast<size_t>(length), L'\0');
    MultiByteToWideChar(
        CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), static_cast<int>(value.size()), result.data(), length);
    return result;
}

auto hexToString(const std::string &value) -> std::string {
    if (value.size() % 2 != 0) return {};
    std::string result;
    result.reserve(value.size() / 2);
    for (size_t index = 0; index < value.size(); index += 2) {
        const auto hi = hexNibble(value[index]);
        const auto lo = hexNibble(value[index + 1]);
        if (hi < 0 || lo < 0) return {};
        result.push_back(static_cast<char>((hi << 4) | lo));
    }
    return result;
}

export enum TASKBAR_WINDOW_ALIGNMENT {
    TASKBAR_WINDOW_ALIGNMENT_AUTO,
    TASKBAR_WINDOW_ALIGNMENT_LEFT,
    TASKBAR_WINDOW_ALIGNMENT_CENTER,
    TASKBAR_WINDOW_ALIGNMENT_RIGHT
};

export struct TimedWord {
    double start_ms = 0;
    double duration_ms = 0;
    std::wstring text;

    auto operator==(const TimedWord &) const -> bool = default;
};

export struct Config {
    std::wstring lyric_primary = L" ";
    std::wstring lyric_secondary = L" ";
    std::wstring font_family = L"Microsoft YaHei UI";
    std::vector<TimedWord> words;
    std::uint64_t words_revision = 0;
    double playback_position_ms = 0;
    double line_start_ms = 0;
    double line_duration_ms = 0;
    bool is_playing = false;
    double playback_speed = 1.0;
    std::chrono::steady_clock::time_point position_anchor_time{};
    bool has_position_anchor = false;
    int margin_left = 0;
    int margin_right = 0;
    int horizontal_offset = 0;
    int line_spacing = 2;
    TASKBAR_WINDOW_ALIGNMENT window_alignment = TASKBAR_WINDOW_ALIGNMENT_AUTO;
    unsigned int color_primary = 0xFF2E2E2E;
    unsigned int color_played = 0xFF268EEB;
    int size_primary = 17;
    int size_primary_single = 20;
    bool underline_primary = false;
    bool strikethrough_primary = false;
    DWRITE_FONT_WEIGHT weight_primary = DWRITE_FONT_WEIGHT_MEDIUM;
    DWRITE_FONT_STYLE slope_primary = DWRITE_FONT_STYLE_NORMAL;
    DWRITE_TEXT_ALIGNMENT align_primary = DWRITE_TEXT_ALIGNMENT_LEADING;
    unsigned int color_secondary = 0xFF2E2E2E;
    int size_secondary = 12;
    bool underline_secondary = false;
    bool strikethrough_secondary = false;
    DWRITE_FONT_WEIGHT weight_secondary = DWRITE_FONT_WEIGHT_NORMAL;
    DWRITE_FONT_STYLE slope_secondary = DWRITE_FONT_STYLE_NORMAL;
    DWRITE_TEXT_ALIGNMENT align_secondary = DWRITE_TEXT_ALIGNMENT_LEADING;
};

export Config config;
std::mutex config_mutex;
bool has_cached_primary_hex = false;
std::string last_primary_hex;
bool has_cached_secondary_hex = false;
std::string last_secondary_hex;
bool has_cached_word_timings_raw = false;
std::string last_word_timings_raw;
bool has_cached_font_family_hex = false;
std::string last_font_family_hex;

auto parseWords(const std::string &value) -> std::vector<TimedWord> {
    std::vector<TimedWord> words;
    if (value.empty()) return words;
    std::stringstream entries(value);
    std::string entry;
    while (std::getline(entries, entry, ';')) {
        const auto first = entry.find(',');
        const auto second = first == std::string::npos ? std::string::npos : entry.find(',', first + 1);
        if (first == std::string::npos || second == std::string::npos) continue;
        try {
            TimedWord word;
            word.start_ms = std::stod(entry.substr(0, first));
            word.duration_ms = std::max(1.0, std::stod(entry.substr(first + 1, second - first - 1)));
            word.text = stringToWString(hexToString(entry.substr(second + 1)));
            words.emplace_back(std::move(word));
        } catch (...) {
        }
    }
    return words;
}

export constexpr double MAX_PLAYBACK_EXTRAPOLATION_MS = 2500.0;

export auto effectivePlaybackPositionMs(
    const Config &state,
    const std::chrono::steady_clock::time_point now) -> double {
    if (!state.is_playing || !state.has_position_anchor) {
        return state.playback_position_ms;
    }

    const auto elapsedMs = std::chrono::duration<double, std::milli>(now - state.position_anchor_time).count();
    if (!(elapsedMs > 0.0) || !std::isfinite(elapsedMs)) {
        return state.playback_position_ms;
    }

    const auto clampedElapsedMs = std::min(elapsedMs, MAX_PLAYBACK_EXTRAPOLATION_MS);
    const auto speed = std::isfinite(state.playback_speed)
        ? std::clamp(state.playback_speed, 0.25, 4.0)
        : 1.0;
    return state.playback_position_ms + clampedElapsedMs * speed;
}

export auto effectivePlaybackPositionMs(const Config &state) -> double {
    return effectivePlaybackPositionMs(state, std::chrono::steady_clock::now());
}

export auto lineEndPositionMs(const Config &state) -> double {
    if (!state.words.empty()) {
        double endMs = state.line_start_ms;
        for (const auto &word : state.words) {
            endMs = std::max(endMs, word.start_ms + std::max(1.0, word.duration_ms));
        }
        return endMs;
    }

    return state.line_start_ms + std::max(0.0, state.line_duration_ms);
}

export auto shouldAnimatePlayback(
    const Config &state,
    const std::chrono::steady_clock::time_point now) -> bool {
    if (!state.is_playing || !state.has_position_anchor) {
        return false;
    }

    if (state.lyric_primary.empty() || state.lyric_primary == L" ") {
        return false;
    }

    const auto elapsedMs = std::chrono::duration<double, std::milli>(now - state.position_anchor_time).count();
    if (!std::isfinite(elapsedMs) || elapsedMs >= MAX_PLAYBACK_EXTRAPOLATION_MS) {
        return false;
    }

    const auto endMs = lineEndPositionMs(state);
    if (!(endMs > 0.0)) {
        return false;
    }

    return effectivePlaybackPositionMs(state, now) < endMs;
}

export auto shouldAnimatePlayback(const Config &state) -> bool {
    return shouldAnimatePlayback(state, std::chrono::steady_clock::now());
}

export auto snapshotConfig() -> Config {
    std::lock_guard lock(config_mutex);
    return config;
}

export auto applyPipeUpdate(const std::vector<std::string> &fields) -> bool {
    if (fields.size() < 15 || fields[0] != "U") return false;

    const auto now = std::chrono::steady_clock::now();
    std::lock_guard lock(config_mutex);
    bool layoutChanged = false;

    try {
        const auto parsedPosition = std::stod(fields[1]);
        if (std::isfinite(parsedPosition)) {
            config.playback_position_ms = parsedPosition;
            config.position_anchor_time = now;
            config.has_position_anchor = true;
        }
    } catch (...) {}

    config.is_playing = (fields[2] == "1");

    try {
        const auto parsedSpeed = std::stod(fields[3]);
        if (std::isfinite(parsedSpeed)) {
            config.playback_speed = std::clamp(parsedSpeed, 0.25, 4.0);
        }
    } catch (...) {}

    try { config.line_start_ms = std::stod(fields[4]); } catch (...) {}
    try { config.line_duration_ms = std::stod(fields[5]); } catch (...) {}

    if (!has_cached_primary_hex || fields[6] != last_primary_hex) {
        last_primary_hex = fields[6];
        has_cached_primary_hex = true;
        config.lyric_primary = stringToWString(hexToString(fields[6]));
    }

    if (!has_cached_secondary_hex || fields[7] != last_secondary_hex) {
        last_secondary_hex = fields[7];
        has_cached_secondary_hex = true;
        config.lyric_secondary = stringToWString(hexToString(fields[7]));
    }

    if (!has_cached_word_timings_raw || fields[8] != last_word_timings_raw) {
        last_word_timings_raw = fields[8];
        has_cached_word_timings_raw = true;
        config.words = parseWords(fields[8]);
        ++config.words_revision;
    }

    try {
        const auto alignment = std::stoi(fields[9]) == 1
            ? DWRITE_TEXT_ALIGNMENT_TRAILING
            : DWRITE_TEXT_ALIGNMENT_LEADING;
        config.align_primary = alignment;
        config.align_secondary = alignment;
    } catch (...) {}

    const auto nextWindowAlignment = fields[9] == "1"
        ? TASKBAR_WINDOW_ALIGNMENT_RIGHT
        : TASKBAR_WINDOW_ALIGNMENT_LEFT;
    if (nextWindowAlignment != config.window_alignment) {
        config.window_alignment = nextWindowAlignment;
        layoutChanged = true;
    }

    if (!has_cached_font_family_hex || fields[10] != last_font_family_hex) {
        last_font_family_hex = fields[10];
        has_cached_font_family_hex = true;
        config.font_family = stringToWString(hexToString(fields[10]));
    }

    try {
        config.size_primary = std::clamp(std::stoi(fields[11]), 12, 24);
        config.size_primary_single = config.size_primary + 3;
        config.size_secondary = std::max(10, config.size_primary - 5);
    } catch (...) {}

    try {
        const auto color = std::stoul(fields[12], nullptr, 0);
        config.color_primary = color;
        config.color_secondary = color;
    } catch (...) {}

    try {
        config.color_played = std::stoul(fields[13], nullptr, 0);
    } catch (...) {}

    try {
        const auto offset = std::clamp(std::stoi(fields[14]), -200, 200);
        if (offset != config.horizontal_offset) {
            config.horizontal_offset = offset;
            layoutChanged = true;
        }
    } catch (...) {}

    return layoutChanged;
}

export auto setConfig(const std::string &key, const std::string &value) -> bool {
    std::lock_guard lock(config_mutex);
    try {
        if (key == "lyric_primary") {
            has_cached_primary_hex = false;
            auto next = stringToWString(value);
            if (next == config.lyric_primary) return false;
            config.lyric_primary = std::move(next);
        } else if (key == "lyric_secondary") {
            has_cached_secondary_hex = false;
            auto next = stringToWString(value);
            if (next == config.lyric_secondary) return false;
            config.lyric_secondary = std::move(next);
        } else if (key == "playback_position_ms") {
            const auto parsedPosition = std::stod(value);
            if (std::isfinite(parsedPosition)) {
                config.playback_position_ms = parsedPosition;
                config.position_anchor_time = std::chrono::steady_clock::now();
                config.has_position_anchor = true;
            }
        } else if (key == "line_start_ms") {
            config.line_start_ms = std::stod(value);
        } else if (key == "line_duration_ms") {
            config.line_duration_ms = std::stod(value);
        } else if (key == "word_timings") {
            if (has_cached_word_timings_raw && value == last_word_timings_raw) return false;
            last_word_timings_raw = value;
            has_cached_word_timings_raw = true;
            config.words = parseWords(value);
            ++config.words_revision;
        } else if (key == "text_alignment") {
            const auto alignment = std::stoi(value) == 1
                ? DWRITE_TEXT_ALIGNMENT_TRAILING
                : DWRITE_TEXT_ALIGNMENT_LEADING;
            config.align_primary = alignment;
            config.align_secondary = alignment;
        } else if (key == "font_family") {
            has_cached_font_family_hex = false;
            auto next = stringToWString(value);
            if (next == config.font_family) return false;
            config.font_family = std::move(next);
        } else if (key == "margin_left") {
            config.margin_left = std::stoi(value);
        } else if (key == "margin_right") {
            config.margin_right = std::stoi(value);
        } else if (key == "horizontal_offset") {
            const auto offset = std::clamp(std::stoi(value), -200, 200);
            if (offset == config.horizontal_offset) return false;
            config.horizontal_offset = offset;
        } else if (key == "line_spacing") {
            config.line_spacing = std::stoi(value);
        } else if (key == "window_alignment") {
            const auto alignment = static_cast<TASKBAR_WINDOW_ALIGNMENT>(std::stoi(value));
            if (alignment == config.window_alignment) return false;
            config.window_alignment = alignment;
        } else if (key == "size_primary") {
            config.size_primary = std::clamp(std::stoi(value), 12, 24);
            config.size_primary_single = config.size_primary + 3;
            config.size_secondary = std::max(10, config.size_primary - 5);
        } else if (key == "color_primary") {
            config.color_primary = std::stoul(value, nullptr, 0);
        } else if (key == "color_played") {
            config.color_played = std::stoul(value, nullptr, 0);
        } else if (key == "size_secondary") {
            config.size_secondary = std::stoi(value);
        } else if (key == "color_secondary") {
            config.color_secondary = std::stoul(value, nullptr, 0);
        } else {
            return false;
        }
        return true;
    } catch (...) {
        return false;
    }
}
