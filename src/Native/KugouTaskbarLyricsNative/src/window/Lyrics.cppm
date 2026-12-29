module;

#include <d2d1.h>
#include <dwrite.h>
#include <wrl/client.h>
#include <algorithm>
#include <cstdint>
#include <string>
#include <utility>
#include <vector>

export module window.Lyrics;

import plugin.Config;

export class Lyrics {
private:
    struct TextFormatKey {
        std::wstring fontFamily;
        DWRITE_FONT_WEIGHT weight = DWRITE_FONT_WEIGHT_NORMAL;
        DWRITE_FONT_STYLE style = DWRITE_FONT_STYLE_NORMAL;
        DWRITE_TEXT_ALIGNMENT alignment = DWRITE_TEXT_ALIGNMENT_LEADING;
        float fontSize = 0.0f;

        auto operator==(const TextFormatKey &) const -> bool = default;
    };

    struct TextLayoutKey {
        std::wstring text;
        TextFormatKey formatKey;
        float maxWidth = 0.0f;
        float maxHeight = 0.0f;

        auto operator==(const TextLayoutKey &) const -> bool = default;
    };

    struct CachedWordSpan {
        double startMs = 0.0;
        double durationMs = 1.0;
        float startWidth = 0.0f;
        float endWidth = 0.0f;
    };

    ID2D1RenderTarget *renderTarget = nullptr;
    IDWriteFactory *writeFactory = nullptr;

    ID2D1RenderTarget *cachedBrushTarget = nullptr;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> cachedUnplayedBrush{};
    unsigned int cachedUnplayedColor = 0;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> cachedPlayedBrush{};
    unsigned int cachedPlayedColor = 0;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> cachedSecondaryBrush{};
    unsigned int cachedSecondaryColor = 0;

    IDWriteFactory *cachedFactory = nullptr;
    TextFormatKey cachedPrimaryFormatKey{};
    Microsoft::WRL::ComPtr<IDWriteTextFormat> cachedPrimaryFormat{};
    TextFormatKey cachedSecondaryFormatKey{};
    Microsoft::WRL::ComPtr<IDWriteTextFormat> cachedSecondaryFormat{};

    TextLayoutKey cachedPrimaryLayoutKey{};
    Microsoft::WRL::ComPtr<IDWriteTextLayout> cachedPrimaryLayout{};
    float cachedPrimaryTextWidth = 0.0f;

    TextLayoutKey cachedSecondaryLayoutKey{};
    Microsoft::WRL::ComPtr<IDWriteTextLayout> cachedSecondaryLayout{};

    std::vector<CachedWordSpan> cachedWordSpans{};
    std::uint64_t cachedWordsRevision = 0;
    size_t cachedWordsCount = 0;
    bool hasCachedWords = false;

    static auto toColor(const unsigned int argb) -> D2D1_COLOR_F {
        return D2D1::ColorF(
            static_cast<float>((argb >> 16) & 0xFF) / 255.0f,
            static_cast<float>((argb >> 8) & 0xFF) / 255.0f,
            static_cast<float>(argb & 0xFF) / 255.0f,
            static_cast<float>((argb >> 24) & 0xFF) / 255.0f);
    }

    auto resetFactoryResources() -> void {
        cachedPrimaryFormat.Reset();
        cachedSecondaryFormat.Reset();
        cachedPrimaryLayout.Reset();
        cachedSecondaryLayout.Reset();
        cachedPrimaryFormatKey = {};
        cachedSecondaryFormatKey = {};
        cachedPrimaryLayoutKey = {};
        cachedSecondaryLayoutKey = {};
        cachedPrimaryTextWidth = 0.0f;
        cachedWordSpans.clear();
        cachedWordsRevision = 0;
        cachedWordsCount = 0;
        hasCachedWords = false;
        cachedFactory = nullptr;
    }

    auto ensureTextFormat(
        IDWriteFactory *factory,
        const TextFormatKey &key,
        TextFormatKey &cachedKey,
        Microsoft::WRL::ComPtr<IDWriteTextFormat> &cachedFormat) -> IDWriteTextFormat * {
        if (cachedFormat && cachedKey == key) {
            return cachedFormat.Get();
        }

        Microsoft::WRL::ComPtr<IDWriteTextFormat> format;
        if (FAILED(factory->CreateTextFormat(
                key.fontFamily.c_str(),
                nullptr,
                key.weight,
                key.style,
                DWRITE_FONT_STRETCH_NORMAL,
                key.fontSize,
                L"zh-cn",
                &format)) || !format) {
            cachedFormat.Reset();
            return nullptr;
        }

        format->SetTextAlignment(key.alignment);
        format->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
        format->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
        cachedFormat = std::move(format);
        cachedKey = key;
        return cachedFormat.Get();
    }

    static auto ensureBrush(
        ID2D1RenderTarget *target,
        Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> &brush,
        unsigned int &cachedColor,
        const unsigned int color) -> ID2D1SolidColorBrush * {
        if (!brush) {
            if (FAILED(target->CreateSolidColorBrush(toColor(color), &brush)) || !brush) {
                return nullptr;
            }
            cachedColor = color;
        } else if (cachedColor != color) {
            brush->SetColor(toColor(color));
            cachedColor = color;
        }
        return brush.Get();
    }

    auto ensurePrimaryLayout(
        IDWriteFactory *factory,
        const std::wstring &text,
        const TextFormatKey &formatKey,
        IDWriteTextFormat *format,
        const float maxWidth,
        const float maxHeight,
        bool &rebuilt) -> IDWriteTextLayout * {
        rebuilt = false;
        if (cachedPrimaryLayout &&
            cachedPrimaryLayoutKey.text == text &&
            cachedPrimaryLayoutKey.formatKey == formatKey &&
            cachedPrimaryLayoutKey.maxWidth == maxWidth &&
            cachedPrimaryLayoutKey.maxHeight == maxHeight) {
            return cachedPrimaryLayout.Get();
        }

        Microsoft::WRL::ComPtr<IDWriteTextLayout> layout;
        if (FAILED(factory->CreateTextLayout(
                text.c_str(),
                static_cast<UINT32>(text.size()),
                format,
                maxWidth,
                maxHeight,
                &layout)) || !layout) {
            cachedPrimaryLayout.Reset();
            cachedPrimaryTextWidth = 0.0f;
            return nullptr;
        }

        DWRITE_TEXT_METRICS metrics{};
        if (SUCCEEDED(layout->GetMetrics(&metrics))) {
            cachedPrimaryTextWidth = metrics.widthIncludingTrailingWhitespace;
        } else {
            cachedPrimaryTextWidth = 0.0f;
        }

        cachedPrimaryLayout = std::move(layout);
        cachedPrimaryLayoutKey = TextLayoutKey{text, formatKey, maxWidth, maxHeight};
        rebuilt = true;
        return cachedPrimaryLayout.Get();
    }

    auto ensureSecondaryLayout(
        IDWriteFactory *factory,
        const std::wstring &text,
        const TextFormatKey &formatKey,
        IDWriteTextFormat *format,
        const float maxWidth,
        const float maxHeight) -> IDWriteTextLayout * {
        if (cachedSecondaryLayout &&
            cachedSecondaryLayoutKey.text == text &&
            cachedSecondaryLayoutKey.formatKey == formatKey &&
            cachedSecondaryLayoutKey.maxWidth == maxWidth &&
            cachedSecondaryLayoutKey.maxHeight == maxHeight) {
            return cachedSecondaryLayout.Get();
        }

        Microsoft::WRL::ComPtr<IDWriteTextLayout> layout;
        if (FAILED(factory->CreateTextLayout(
                text.c_str(),
                static_cast<UINT32>(text.size()),
                format,
                maxWidth,
                maxHeight,
                &layout)) || !layout) {
            cachedSecondaryLayout.Reset();
            return nullptr;
        }

        cachedSecondaryLayout = std::move(layout);
        cachedSecondaryLayoutKey = TextLayoutKey{text, formatKey, maxWidth, maxHeight};
        return cachedSecondaryLayout.Get();
    }

    auto rebuildWordSpans(
        IDWriteFactory *factory,
        const Config &state,
        IDWriteTextFormat *primaryFormat,
        IDWriteTextLayout *primaryLayout,
        const float maxWidth,
        const float maxHeight) -> void {
        cachedWordSpans.clear();
        cachedWordsRevision = state.words_revision;
        cachedWordsCount = state.words.size();
        hasCachedWords = true;

        if (state.words.empty() || !primaryLayout) {
            return;
        }

        std::wstring combinedWords;
        combinedWords.reserve(state.lyric_primary.size());
        for (const auto &word : state.words) {
            combinedWords += word.text;
        }

        if (combinedWords.empty()) {
            return;
        }

        Microsoft::WRL::ComPtr<IDWriteTextLayout> fallbackLayout;
        IDWriteTextLayout *measureLayout = primaryLayout;
        if (combinedWords != state.lyric_primary) {
            if (FAILED(factory->CreateTextLayout(
                    combinedWords.c_str(),
                    static_cast<UINT32>(combinedWords.size()),
                    primaryFormat,
                    maxWidth,
                    maxHeight,
                    &fallbackLayout)) || !fallbackLayout) {
                return;
            }
            measureLayout = fallbackLayout.Get();
        }

        FLOAT originX = 0.0f;
        FLOAT originY = 0.0f;
        DWRITE_HIT_TEST_METRICS originMetrics{};
        if (FAILED(measureLayout->HitTestTextPosition(0, FALSE, &originX, &originY, &originMetrics))) {
            DWRITE_TEXT_METRICS textMetrics{};
            if (SUCCEEDED(measureLayout->GetMetrics(&textMetrics))) {
                originX = textMetrics.left;
            }
        }

        cachedWordSpans.reserve(state.words.size());
        UINT32 charOffset = 0;
        float cursorWidth = 0.0f;
        for (const auto &word : state.words) {
            CachedWordSpan span{};
            span.startMs = word.start_ms;
            span.durationMs = std::max(1.0, word.duration_ms);
            const auto wordLen = static_cast<UINT32>(word.text.size());
            if (wordLen == 0) {
                span.startWidth = cursorWidth;
                span.endWidth = cursorWidth;
            } else {
                FLOAT x0 = originX;
                FLOAT y0 = 0.0f;
                DWRITE_HIT_TEST_METRICS htm0{};
                FLOAT x1 = originX;
                FLOAT y1 = 0.0f;
                DWRITE_HIT_TEST_METRICS htm1{};
                const HRESULT hr0 = measureLayout->HitTestTextPosition(charOffset, FALSE, &x0, &y0, &htm0);
                const HRESULT hr1 = measureLayout->HitTestTextPosition(charOffset + wordLen - 1, TRUE, &x1, &y1, &htm1);
                if (SUCCEEDED(hr0) && SUCCEEDED(hr1)) {
                    const float relStart = std::max(0.0f, x0 - originX);
                    const float relEnd = std::max(relStart, x1 - originX);
                    span.startWidth = relStart;
                    span.endWidth = relEnd;
                    cursorWidth = std::max(cursorWidth, relEnd);
                } else {
                    span.startWidth = cursorWidth;
                    span.endWidth = cursorWidth;
                }
                charOffset += wordLen;
            }
            cachedWordSpans.push_back(span);
        }
    }

    auto calculatePlayedWidth(const Config &state) const -> float {
        if (state.lyric_primary.empty()) return 0.0f;
        const auto positionMs = effectivePlaybackPositionMs(state);
        if (state.words.empty()) {
            const auto duration = std::max(1.0, state.line_duration_ms);
            const auto progress = std::clamp(
                (positionMs - state.line_start_ms) / duration, 0.0, 1.0);
            return cachedPrimaryTextWidth * static_cast<float>(progress);
        }

        float playedWidth = 0.0f;
        for (const auto &span : cachedWordSpans) {
            if (positionMs >= span.startMs + span.durationMs) {
                playedWidth = span.endWidth;
                continue;
            }
            if (positionMs > span.startMs) {
                const auto progress = std::clamp(
                    (positionMs - span.startMs) / span.durationMs,
                    0.0,
                    1.0);
                playedWidth = span.startWidth
                    + (span.endWidth - span.startWidth) * static_cast<float>(progress);
            }
            break;
        }
        return playedWidth;
    }

public:
    Lyrics() = default;

    Lyrics(ID2D1RenderTarget *target, IDWriteFactory *factory)
        : renderTarget(target), writeFactory(factory) {}

    auto resetDeviceResources() -> void {
        cachedUnplayedBrush.Reset();
        cachedPlayedBrush.Reset();
        cachedSecondaryBrush.Reset();
        cachedBrushTarget = nullptr;
    }

    auto onDraw() -> void {
        onDraw(renderTarget, writeFactory);
    }

    auto onDraw(ID2D1RenderTarget *target, IDWriteFactory *factory) -> void {
        if (!target || !factory) return;

        if (cachedBrushTarget != target) {
            resetDeviceResources();
            cachedBrushTarget = target;
        }
        if (cachedFactory != factory) {
            resetFactoryResources();
            cachedFactory = factory;
        }

        const auto state = snapshotConfig();
        if (state.lyric_primary.empty() || state.lyric_primary == L" ") return;

        const auto size = target->GetSize();
        if (size.width <= 0.0f || size.height <= 0.0f) return;

        const auto hasSecondary = !state.lyric_secondary.empty() && state.lyric_secondary != L" ";
        const auto primaryFontSize = static_cast<float>(
            hasSecondary ? state.size_primary : state.size_primary_single);
        const TextFormatKey primaryFormatKey{
            state.font_family,
            state.weight_primary,
            state.slope_primary,
            state.align_primary,
            primaryFontSize
        };
        auto *primaryFormat = ensureTextFormat(
            factory,
            primaryFormatKey,
            cachedPrimaryFormatKey,
            cachedPrimaryFormat);
        if (!primaryFormat) return;

        const auto primaryLayoutHeight = primaryFontSize * 1.45f;
        const auto secondaryLayoutHeight = static_cast<float>(state.size_secondary) * 1.45f;
        const auto totalHeight = hasSecondary
            ? primaryLayoutHeight + static_cast<float>(state.line_spacing) + secondaryLayoutHeight
            : primaryLayoutHeight;
        const auto primaryY = std::max(0.0f, (size.height - totalHeight) / 2.0f);

        bool primaryLayoutRebuilt = false;
        auto *layout = ensurePrimaryLayout(
            factory,
            state.lyric_primary,
            primaryFormatKey,
            primaryFormat,
            size.width,
            primaryLayoutHeight,
            primaryLayoutRebuilt);
        if (!layout) return;

        if (primaryLayoutRebuilt ||
            !hasCachedWords ||
            cachedWordsRevision != state.words_revision ||
            cachedWordsCount != state.words.size()) {
            rebuildWordSpans(factory, state, primaryFormat, layout, size.width, primaryLayoutHeight);
        }

        auto *unplayedBrush = ensureBrush(target, cachedUnplayedBrush, cachedUnplayedColor, state.color_primary);
        auto *playedBrush = ensureBrush(target, cachedPlayedBrush, cachedPlayedColor, state.color_played);
        if (!unplayedBrush || !playedBrush) return;

        const auto origin = D2D1::Point2F(0, primaryY);
        target->DrawTextLayout(origin, layout, unplayedBrush, D2D1_DRAW_TEXT_OPTIONS_CLIP);

        const auto playedWidth = std::clamp(
            calculatePlayedWidth(state),
            0.0f,
            size.width);
        if (playedWidth > 0.0f) {
            auto textStartX = 0.0f;
            if (state.align_primary == DWRITE_TEXT_ALIGNMENT_TRAILING) {
                textStartX = std::max(0.0f, size.width - cachedPrimaryTextWidth);
            } else if (state.align_primary == DWRITE_TEXT_ALIGNMENT_CENTER) {
                textStartX = std::max(0.0f, (size.width - cachedPrimaryTextWidth) / 2.0f);
            }
            target->PushAxisAlignedClip(
                D2D1::RectF(
                    textStartX,
                    primaryY,
                    std::min(size.width, textStartX + playedWidth),
                    primaryY + primaryLayoutHeight),
                D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
            target->DrawTextLayout(origin, layout, playedBrush, D2D1_DRAW_TEXT_OPTIONS_CLIP);
            target->PopAxisAlignedClip();
        }

        if (hasSecondary) {
            const TextFormatKey secondaryFormatKey{
                state.font_family,
                state.weight_secondary,
                state.slope_secondary,
                state.align_secondary,
                static_cast<float>(state.size_secondary)
            };
            auto *secondaryFormat = ensureTextFormat(
                factory,
                secondaryFormatKey,
                cachedSecondaryFormatKey,
                cachedSecondaryFormat);
            if (!secondaryFormat) return;

            auto *secondaryLayout = ensureSecondaryLayout(
                factory,
                state.lyric_secondary,
                secondaryFormatKey,
                secondaryFormat,
                size.width,
                secondaryLayoutHeight);
            if (!secondaryLayout) return;

            auto *secondaryBrush = ensureBrush(target, cachedSecondaryBrush, cachedSecondaryColor, state.color_secondary);
            if (!secondaryBrush) return;

            const auto secondaryY = primaryY + primaryLayoutHeight + static_cast<float>(state.line_spacing);
            target->DrawTextLayout(
                D2D1::Point2F(0, secondaryY),
                secondaryLayout,
                secondaryBrush,
                D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }
    }
};
