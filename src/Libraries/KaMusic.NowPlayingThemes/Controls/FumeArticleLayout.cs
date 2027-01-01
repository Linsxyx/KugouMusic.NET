using System;
using System.Collections.Generic;
using System.Globalization;
using ZLinq;
using System.Linq;
using System.Text;
using AvaloniaLyrics;
using AvaloniaSilkEffects;
using SkiaSharp;

namespace KugouAvaloniaPlayer.Controls;

internal sealed class FumeArticleLayout
{
    public required double Width { get; init; }
    public required double Height { get; init; }
    public required double ViewportHeight { get; init; }
    public required FumePaperBounds PaperBounds { get; init; }
    public required IReadOnlyList<FumeArticleBlock> Blocks { get; init; }
    public required IReadOnlyList<FumeArticleBlock> ChronologicalBlocks { get; init; }
    public required IReadOnlyDictionary<int, FumeArticleBlock> BlocksBySourceIndex { get; init; }

    public double FirstStartSeconds =>
        ChronologicalBlocks.Count == 0
            ? double.PositiveInfinity
            : ChronologicalBlocks[0].Line.Start.TotalSeconds;

    public double LastEndSeconds =>
        ChronologicalBlocks.Count == 0
            ? double.NegativeInfinity
            : ChronologicalBlocks[^1].Line.Start.TotalSeconds +
              ChronologicalBlocks[^1].Line.Duration.TotalSeconds;
}

internal readonly record struct FumePaperBounds(
    double Left,
    double Top,
    double Right,
    double Bottom);

internal sealed class FumeArticleBlock
{
    public required int SourceLineIndex { get; init; }
    public required LyricLine Line { get; init; }
    public required bool IsHero { get; init; }
    public required double X { get; init; }
    public required double Y { get; init; }
    public required double Width { get; init; }
    public required double Height { get; init; }
    public required double FontSize { get; init; }
    public required string TypefaceFamily { get; init; }
    public required double LineHeight { get; init; }
    public required IReadOnlyList<string> Graphemes { get; init; }
    public required IReadOnlyList<double> GlyphOffsets { get; init; }
    public required IReadOnlyList<int> WordRangeByGlyph { get; init; }
    public required IReadOnlyList<FumeWordRange> WordRanges { get; init; }
    public required IReadOnlyList<FumeRenderLine> RenderLines { get; init; }
}

internal readonly record struct FumeWordRange(
    int Start,
    int End,
    double StartSeconds,
    double EndSeconds);

internal sealed class FumeRenderLine
{
    public required int Start { get; init; }
    public required int End { get; init; }
    public required string Text { get; init; }
    public required double Top { get; init; }
    public required double Width { get; init; }
}

internal static class FumeArticleLayoutEngine
{
    private const double TargetHeightRatio = 2.45;

    public static FumeArticleLayout? Build(
        IReadOnlyList<LyricLine> lines,
        double viewportWidth,
        double viewportHeight,
        string fontFamily,
        double lyricsFontScale,
        double heroScale)
    {
        var article = BuildCore(lines, viewportWidth, viewportHeight, fontFamily,
            lyricsFontScale, heroScale, false, out var needsExactSearch);
        // Dispose the approximation's native resources before retrying a non-linear font.
        return needsExactSearch
            ? BuildCore(lines, viewportWidth, viewportHeight, fontFamily,
                lyricsFontScale, heroScale, true, out _)
            : article;
    }

    internal static FumeArticleLayout? BuildCore(
        IReadOnlyList<LyricLine> lines,
        double viewportWidth,
        double viewportHeight,
        string fontFamily,
        double lyricsFontScale,
        double heroScale,
        bool exactSearch,
        out bool needsExactSearch)
    {
        needsExactSearch = false;
        if (lines.Count == 0 || viewportWidth <= 1 || viewportHeight <= 1)
            return null;

        var entries = lines
            .AsValueEnumerable()
            .Select((line, index) => new SourceEntry(line, index))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Line.Text))
            .ToArray();
        if (entries.Length == 0)
            return null;

        var paperWidth = Clamp(Math.Max(viewportWidth * 1.95, viewportWidth + 520), 920, 2400);
        var safeViewportHeight = Math.Max(viewportHeight, 240);
        var maxColumns = paperWidth >= 1120 ? 4 : paperWidth >= 760 ? 3 : paperWidth >= 500 ? 2 : 1;
        var targetHeight = safeViewportHeight * TargetHeightRatio;
        var layoutSeed = BuildLayoutSeed(entries);

        var bodyTypeface = EffectTextMetrics.GetTypeface(fontFamily, 400);
        var heroTypeface = EffectTextMetrics.GetTypeface(fontFamily, 600);
        using var paint = new SKPaint { IsAntialias = true };
        using var measurements = new BuildMeasurements(entries, paint, exactSearch);

        AttemptOptions? best = null;
        var bestScore = double.PositiveInfinity;
        for (var columns = maxColumns; columns >= 1; columns--)
        {
            var low = 0.82;
            var high = 1.42;
            var gap = Clamp(
                Math.Round(paperWidth * (columns >= 4 ? 0.0065 : columns == 3 ? 0.0085 : 0.0115)),
                6,
                14);

            for (var iteration = 0; iteration < 8; iteration++)
            {
                var density = (low + high) * 0.5;
                var options = new AttemptOptions(
                    paperWidth,
                    safeViewportHeight,
                    columns,
                    gap,
                    density,
                    $"{layoutSeed}:{columns}:{Math.Round(paperWidth)}");
                var metrics = BuildAttempt(
                    entries,
                    viewportWidth,
                    viewportHeight,
                    fontFamily,
                    lyricsFontScale,
                    heroScale,
                    bodyTypeface,
                    heroTypeface,
                    paint,
                    measurements,
                    options,
                    false);
                if (metrics == null)
                    continue;

                var coveragePenalty = Math.Abs(metrics.Height - targetHeight);
                var overflowPenalty = metrics.Height < targetHeight ? 0 : (metrics.Height - targetHeight) * 0.14;
                var score = coveragePenalty + overflowPenalty;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = options;
                }

                if (metrics.Height < targetHeight)
                    low = density;
                else
                    high = density;
            }
        }

        var result = best == null
            ? null
            : BuildAttempt(
                entries,
                viewportWidth,
                viewportHeight,
                fontFamily,
                lyricsFontScale,
                heroScale,
                bodyTypeface,
                heroTypeface,
                paint,
                measurements,
                best.Value,
                true);
        needsExactSearch = !exactSearch && measurements.NeedsExactSearch;
        return result;
    }

    private static FumeArticleLayout? BuildAttempt(
        IReadOnlyList<SourceEntry> entries,
        double viewportWidth,
        double viewportHeight,
        string fontFamily,
        double lyricsFontScale,
        double heroScale,
        SKTypeface bodyTypeface,
        SKTypeface heroTypeface,
        SKPaint paint,
        BuildMeasurements measurements,
        AttemptOptions options,
        bool includeDetails)
    {
        var arranged = measurements.Arrange(entries, options);
        var horizontalMargin = Math.Max(viewportWidth * 0.86, 280);
        var verticalMargin = Math.Max(viewportHeight * 0.82, 220);
        var columnWidth = (options.PaperWidth - options.Gap * (options.Columns - 1)) / options.Columns;
        Span<double> columnHeights = stackalloc double[options.Columns];
        columnHeights.Fill(verticalMargin);
        Span<int> candidates = stackalloc int[options.Columns];
        var blocks = includeDetails ? new List<FumeArticleBlock>(arranged.Length) : null;
        var bodyTieCursor = 0;
        var heroTieCursor = 0;

        for (var blockIndex = 0; blockIndex < arranged.Length; blockIndex++)
        {
            var item = arranged[blockIndex];
            var entry = item.Entry;
            var isHero = item.IsHero;
            var spanColumns = isHero ? Math.Min(options.Columns, options.Columns <= 1 ? 1 : 2) : 1;
            var spanWidth = columnWidth * spanColumns + options.Gap * (spanColumns - 1);
            var availableWidth = isHero
                ? spanColumns == 1
                    ? options.PaperWidth
                    : options.Columns == 2
                        ? columnWidth * 1.5 + options.Gap * 0.5
                        : spanWidth
                : columnWidth;
            var blockWidth = Math.Max(availableWidth * item.WidthFactor, 120);
            var typeface = isHero ? heroTypeface : bodyTypeface;
            var prepared = PrepareText(
                entry.Line,
                blockWidth,
                isHero,
                lyricsFontScale,
                options.DensityScale,
                heroScale,
                typeface,
                paint,
                measurements,
                includeDetails);
            var lineHeight = prepared.FontSize * (isHero ? 1.02 : 1.06);
            var blockHeight = prepared.LineCount * lineHeight;
            var blockGap = isHero
                ? Math.Max(Math.Round(lineHeight * item.GapFactor), 7)
                : Math.Max(Math.Round(lineHeight * item.GapFactor), 3);

            double x;
            double y;
            if (isHero)
            {
                if (spanColumns == 1)
                {
                    var maxH = columnHeights[0];
                    for (var c = 1; c < columnHeights.Length; c++)
                        if (columnHeights[c] > maxH) maxH = columnHeights[c];
                    y = maxH;
                    var freeWidth = availableWidth - blockWidth;
                    x = horizontalMargin + (freeWidth <= 0.001 ? 0 : freeWidth * item.InlineFactor);
                    columnHeights[0] = y + blockHeight + blockGap;
                }
                else
                {
                    var bestHeight = double.PositiveInfinity;
                    var candidateCount = 0;
                    for (var start = 0; start <= options.Columns - spanColumns; start++)
                    {
                        var coveredHeight = 0d;
                        for (var column = start; column < start + spanColumns; column++)
                            coveredHeight = Math.Max(coveredHeight, columnHeights[column]);

                        if (coveredHeight < bestHeight - 0.001)
                        {
                            bestHeight = coveredHeight;
                            candidateCount = 0;
                            candidates[candidateCount++] = start;
                        }
                        else if (Math.Abs(coveredHeight - bestHeight) < 0.001)
                        {
                            candidates[candidateCount++] = start;
                        }
                    }

                    var targetStart = candidateCount == 0
                        ? 0
                        : candidates[heroTieCursor++ % candidateCount];
                    y = bestHeight;
                    var freeWidth = spanWidth - blockWidth;
                    x = horizontalMargin + targetStart * (columnWidth + options.Gap) +
                        (freeWidth <= 0.001 ? 0 : freeWidth * item.InlineFactor);
                    for (var column = targetStart; column < targetStart + spanColumns; column++)
                        columnHeights[column] = y + blockHeight + blockGap;
                }
            }
            else
            {
                var minHeight = columnHeights[0];
                for (var c = 1; c < columnHeights.Length; c++)
                    if (columnHeights[c] < minHeight) minHeight = columnHeights[c];
                var candidateCount = 0;
                for (var c = 0; c < columnHeights.Length; c++)
                    if (Math.Abs(columnHeights[c] - minHeight) < 0.001)
                        candidates[candidateCount++] = c;
                var targetColumn = candidates[bodyTieCursor++ % candidateCount];
                var freeWidth = columnWidth - blockWidth;
                x = horizontalMargin + targetColumn * (columnWidth + options.Gap) +
                    (freeWidth <= 0.001 ? 0 : freeWidth * item.InlineFactor);
                y = columnHeights[targetColumn];
                columnHeights[targetColumn] = y + blockHeight + blockGap;
            }

            if (blocks != null)
            {
                blocks.Add(new FumeArticleBlock
                {
                    SourceLineIndex = entry.Index,
                    Line = entry.Line,
                    IsHero = isHero,
                    X = x,
                    Y = y,
                    Width = blockWidth,
                    Height = blockHeight,
                    FontSize = prepared.FontSize,
                    TypefaceFamily = prepared.TypefaceFamily,
                    LineHeight = lineHeight,
                    Graphemes = prepared.Graphemes,
                    GlyphOffsets = prepared.GlyphOffsets,
                    WordRangeByGlyph = prepared.WordRangeByGlyph,
                    WordRanges = prepared.WordRanges,
                    RenderLines = prepared.RenderLines
                });
            }
        }

        var maxColumnHeight = columnHeights[0];
        for (var c = 1; c < columnHeights.Length; c++)
            if (columnHeights[c] > maxColumnHeight) maxColumnHeight = columnHeights[c];
        var articleHeight = maxColumnHeight + verticalMargin;
        var paperBounds = new FumePaperBounds(
            horizontalMargin,
            verticalMargin,
            horizontalMargin + options.PaperWidth,
            Math.Max(articleHeight - verticalMargin, verticalMargin));
        if (blocks == null)
        {
            return new FumeArticleLayout
            {
                Width = options.PaperWidth + horizontalMargin * 2,
                Height = articleHeight,
                ViewportHeight = options.ViewportHeight,
                PaperBounds = paperBounds,
                Blocks = [],
                ChronologicalBlocks = [],
                BlocksBySourceIndex = new Dictionary<int, FumeArticleBlock>()
            };
        }

        var chronological = blocks.AsValueEnumerable().OrderBy(block => block.SourceLineIndex).ToArray();
        var bySourceIndex = new Dictionary<int, FumeArticleBlock>(chronological.Length);
        foreach (var block in chronological)
            bySourceIndex[block.SourceLineIndex] = block;
        return new FumeArticleLayout
        {
            Width = options.PaperWidth + horizontalMargin * 2,
            Height = articleHeight,
            ViewportHeight = options.ViewportHeight,
            PaperBounds = paperBounds,
            Blocks = blocks,
            ChronologicalBlocks = chronological,
            BlocksBySourceIndex = bySourceIndex
        };
    }

    private static PreparedBlock PrepareText(
        LyricLine line,
        double width,
        bool isHero,
        double lyricsFontScale,
        double densityScale,
        double heroScale,
        SKTypeface typeface,
        SKPaint paint,
        BuildMeasurements measurements,
        bool includeDetails)
    {
        var measurement = measurements.Get(line, typeface);
        var graphemes = measurement.Graphemes;
        var effectiveTypeface = measurement.Typeface;
        var low = isHero ? 18d : 10d;
        var high = isHero ? 58d : 30d;
        var bestSize = low * lyricsFontScale * densityScale * (isHero ? heroScale : 1);
        var needsFont = includeDetails || measurements.ExactSearch || measurement.RequiresExactMeasurement;
        var reusableFont = needsFont ? measurements.GetFont(effectiveTypeface) : null;

        for (var iteration = 0; iteration < 8; iteration++)
        {
            var rawCandidate = (low + high) * 0.5;
            var candidate = rawCandidate * lyricsFontScale * densityScale * (isHero ? heroScale : 1);
            // Keep the original discrete size search, but measure only the winning layout.
            var measured = measurement.Width * (float)candidate / TextMeasurement.ReferenceSize;
            if (needsFont)
            {
                reusableFont!.Size = (float)candidate;
                measured = reusableFont.MeasureText(line.Text.AsSpan(), paint);
            }
            if (measured <= width)
            {
                bestSize = candidate;
                low = rawCandidate;
            }
            else
            {
                high = rawCandidate;
            }
        }

        if (!needsFont)
        {
            var fastScale = (float)bestSize / TextMeasurement.ReferenceSize;
            return new PreparedBlock(bestSize, string.Empty, [], [], [], [], [],
                CountRenderLinesScaled(measurement.Offsets, fastScale, width));
        }

        var offsetCount = graphemes.Count + 1;
        var glyphOffsets = includeDetails
            ? new double[offsetCount]
            : measurements.GetScratchOffsets(offsetCount);
        glyphOffsets[0] = 0;
        reusableFont!.Size = (float)bestSize;
        for (var index = 0; index < graphemes.Count; index++)
            glyphOffsets[index + 1] = glyphOffsets[index] + reusableFont.MeasureText(graphemes[index].AsSpan(), paint);

        if (!includeDetails)
            return new PreparedBlock(bestSize, string.Empty, [], [], [], [], [],
                CountRenderLines(glyphOffsets, offsetCount, width));

        // Detect scale/rounding errors at the selected size and retry with exact metrics.
        if (!measurements.ExactSearch && !measurement.RequiresExactMeasurement)
        {
            var scale = (float)bestSize / TextMeasurement.ReferenceSize;
            var actualWidth = reusableFont.MeasureText(line.Text.AsSpan(), paint);
            if (Math.Abs(actualWidth - measurement.Width * scale) > 0.01)
            {
                measurements.NeedsExactSearch = true;
            }
            else
            {
                for (var index = 1; index < glyphOffsets.Length; index++)
                {
                    if (Math.Abs(glyphOffsets[index] - measurement.Offsets[index] * scale) > 0.01)
                    {
                        measurements.NeedsExactSearch = true;
                        break;
                    }
                }
            }
        }

        var renderLines = BuildRenderLines(graphemes, glyphOffsets, width);
        var wordRanges = BuildWordRanges(line, graphemes);
        var rangeByGlyph = new int[graphemes.Count];
        Array.Fill(rangeByGlyph, -1);
        for (var rangeIndex = 0; rangeIndex < wordRanges.Count; rangeIndex++)
        {
            var range = wordRanges[rangeIndex];
            for (var glyph = range.Start; glyph < range.End && glyph < rangeByGlyph.Length; glyph++)
                rangeByGlyph[glyph] = rangeIndex;
        }

        var prepared = new PreparedBlock(
            bestSize,
            measurement.FamilyName,
            graphemes,
            glyphOffsets,
            renderLines,
            wordRanges,
            rangeByGlyph,
            renderLines.Count);
        return prepared;
    }

    // Measure passes need only row counts, not strings, timing maps or render objects.
    private static int CountRenderLines(double[] offsets, int length, double width)
    {
        var count = 0;
        var start = 0;
        var lastIndex = length - 1;
        while (start < lastIndex)
        {
            var end = start + 1;
            while (end < length && offsets[end] - offsets[start] <= width)
                end++;
            start = Math.Max(start + 1, end - 1);
            count++;
        }
        return Math.Max(count, 1);
    }

    private static int CountRenderLinesScaled(double[] referenceOffsets, float scale, double width)
    {
        var count = 0;
        var start = 0;
        var lastIndex = referenceOffsets.Length - 1;
        while (start < lastIndex)
        {
            var startOffset = referenceOffsets[start] * scale;
            var end = start + 1;
            while (end < referenceOffsets.Length && referenceOffsets[end] * scale - startOffset <= width)
                end++;
            start = Math.Max(start + 1, end - 1);
            count++;
        }
        return Math.Max(count, 1);
    }

    // Native typefaces and measurements live only for this Build; no cross-song cache.
    private sealed class BuildMeasurements : IDisposable
    {
        private readonly SKPaint _paint;
        private readonly Dictionary<(string, SKTypeface), TextMeasurement> _items = new();
        private readonly Dictionary<int, ArrangedBlockInfo[]> _arrangements = new();
        private readonly Dictionary<string, (IReadOnlyList<string> Graphemes, int NonWhitespace)> _graphemes;
        private readonly Dictionary<(SKTypeface, int), SKTypeface?> _fallbackCache = new();
        private readonly Dictionary<SKTypeface, SKFont> _fonts = new();
        private readonly Dictionary<SKTypeface, string> _familyNames = new();
        private double[] _scratchOffsets = new double[64];
        public bool ExactSearch { get; }

        public SKFont GetFont(SKTypeface typeface)
        {
            if (!_fonts.TryGetValue(typeface, out var font))
            {
                font = new SKFont(typeface, TextMeasurement.ReferenceSize);
                _fonts.Add(typeface, font);
            }
            return font;
        }

        public string GetFamilyName(SKTypeface typeface)
        {
            if (!_familyNames.TryGetValue(typeface, out var name))
            {
                name = typeface.FamilyName;
                _familyNames.Add(typeface, name);
            }
            return name;
        }

        public double[] GetScratchOffsets(int requiredLength)
        {
            if (_scratchOffsets.Length < requiredLength)
                _scratchOffsets = new double[Math.Max(requiredLength, _scratchOffsets.Length * 2)];
            return _scratchOffsets;
        }

        public BuildMeasurements(IReadOnlyList<SourceEntry> entries, SKPaint paint, bool exactSearch)
        {
            _paint = paint;
            ExactSearch = exactSearch;
            _graphemes = new Dictionary<string, (IReadOnlyList<string>, int)>(entries.Count, StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                var text = entry.Line.Text;
                if (_graphemes.ContainsKey(text))
                    continue;
                var list = SplitGraphemes(text);
                var nonWhitespace = 0;
                for (var i = 0; i < list.Count; i++)
                    if (!string.IsNullOrWhiteSpace(list[i]))
                        nonWhitespace++;
                _graphemes[text] = (list, nonWhitespace);
            }
        }

        public ArrangedBlockInfo[] Arrange(
            IReadOnlyList<SourceEntry> entries, AttemptOptions options)
        {
            // Density changes only sizes; order, hero flags, width/gap/inline factors are fixed per column count.
            if (!_arrangements.TryGetValue(options.Columns, out var arranged))
            {
                var ordered = entries.AsValueEnumerable()
                    .OrderBy(entry => StableUnit($"{options.SeedKey}:{entry.Index}:{entry.Line.Text}"))
                    .ToArray();
                var forcedHero = ChooseFallbackHero(ordered, _graphemes);
                arranged = new ArrangedBlockInfo[ordered.Length];
                for (var i = 0; i < ordered.Length; i++)
                {
                    var entry = ordered[i];
                    var nonWhitespace = _graphemes[entry.Line.Text].NonWhitespace;
                    var isHero = i == forcedHero ||
                                 ChooseNaturalHero(entry.Line, nonWhitespace, i, ordered.Length);
                    var widthNoise = StableUnit($"{options.SeedKey}:width:{entry.Index}:{entry.Line.Text}");
                    var widthFactor = isHero
                        ? Mix(0.82, 0.98, widthNoise)
                        : Mix(0.74, 0.98, widthNoise);
                    var gapNoise = StableUnit($"{options.SeedKey}:gap:{entry.Index}:{entry.Line.Text}");
                    var gapFactor = isHero
                        ? Mix(0.28, 0.68, gapNoise)
                        : Mix(0.12, 0.44, gapNoise);
                    var alignment = StableUnit($"{options.SeedKey}:align:{entry.Index}:{entry.Line.Text}");
                    var anchor = alignment < 0.32 ? 0 : alignment > 0.68 ? 1 : 0.5;
                    var fineOffset = (StableUnit($"{options.SeedKey}:fine:{entry.Index}") - 0.5) * 0.16;
                    var inlineFactor = Clamp(anchor + fineOffset, 0, 1);
                    arranged[i] = new ArrangedBlockInfo(entry, isHero, widthFactor, gapFactor, inlineFactor);
                }
                _arrangements.Add(options.Columns, arranged);
            }
            return arranged;
        }

        public bool NeedsExactSearch { get; set; }

        public TextMeasurement Get(LyricLine line, SKTypeface typeface)
        {
            var key = (line.Text, typeface);
            if (!_items.TryGetValue(key, out var value))
            {
                var graphemes = _graphemes.TryGetValue(line.Text, out var cached)
                    ? cached.Graphemes
                    : SplitGraphemes(line.Text);
                var resolved = ResolveTypeface(line.Text, typeface);
                value = new TextMeasurement(line.Text, graphemes, resolved, GetFamilyName(resolved), GetFont(resolved), _paint);
                _items.Add(key, value);
            }
            return value;
        }

        private SKTypeface ResolveTypeface(string text, SKTypeface typeface)
        {
            foreach (var rune in text.EnumerateRunes())
            {
                if (typeface.ContainsGlyph(rune.Value))
                    continue;
                var cacheKey = (typeface, rune.Value);
                if (!_fallbackCache.TryGetValue(cacheKey, out var fallback))
                {
                    fallback = OperatingSystem.IsAndroid()
                        ? SKFontManager.Default.MatchCharacter(null, typeface.FontStyle,
                            EffectTextMetrics.IsKana(rune) ? ["ja"] : ["zh-Hans"], rune.Value)
                        : SKFontManager.Default.MatchCharacter(rune.Value);
                    _fallbackCache[cacheKey] = fallback;
                }
                return fallback ?? typeface;
            }
            return typeface;
        }

        public void Dispose()
        {
            foreach (var font in _fonts.Values)
                font.Dispose();
            _fonts.Clear();
            foreach (var fallback in _fallbackCache.Values)
                fallback?.Dispose();
            _fallbackCache.Clear();
        }
    }

    private sealed class TextMeasurement
    {
        public const float ReferenceSize = 64;
        public SKTypeface Typeface { get; }
        public string FamilyName { get; }
        public IReadOnlyList<string> Graphemes { get; }
        public double Width { get; }
        public double[] Offsets { get; }
        public bool RequiresExactMeasurement { get; }

        public TextMeasurement(string text, IReadOnlyList<string> graphemes, SKTypeface typeface, string familyName, SKFont font, SKPaint paint)
        {
            Graphemes = graphemes;
            Typeface = typeface;
            FamilyName = familyName;
            font.Size = ReferenceSize;
            Width = font.MeasureText(text.AsSpan(), paint);
            Offsets = new double[Graphemes.Count + 1];
            for (var index = 0; index < Graphemes.Count; index++)
                Offsets[index + 1] = Offsets[index] + font.MeasureText(Graphemes[index].AsSpan(), paint);

            // Bitmap/color fonts may choose discrete strikes instead of scaling linearly.
            font.Size = 23.5f;
            var scale = 23.5 / ReferenceSize;
            RequiresExactMeasurement = Math.Abs(font.MeasureText(text.AsSpan(), paint) - Width * scale) > 0.01;
            var offset = 0d;
            for (var index = 0; index < Graphemes.Count && !RequiresExactMeasurement; index++)
            {
                offset += font.MeasureText(Graphemes[index].AsSpan(), paint);
                RequiresExactMeasurement = Math.Abs(offset - Offsets[index + 1] * scale) > 0.01;
            }
        }
    }

    private static IReadOnlyList<FumeRenderLine> BuildRenderLines(
        IReadOnlyList<string> graphemes,
        IReadOnlyList<double> glyphOffsets,
        double maxWidth)
    {
        if (glyphOffsets.Count <= 1)
            return [new FumeRenderLine { Start = 0, End = 0, Text = string.Empty, Top = 0, Width = 0 }];

        var result = new List<FumeRenderLine>();
        var start = 0;
        while (start < glyphOffsets.Count - 1)
        {
            var end = start + 1;
            while (end < glyphOffsets.Count &&
                   glyphOffsets[end] - glyphOffsets[start] <= maxWidth)
            {
                end++;
            }

            end = Math.Max(start + 1, end - 1);
            result.Add(new FumeRenderLine
            {
                Start = start,
                End = end,
                Text = string.Concat(graphemes.Skip(start).Take(end - start)),
                Top = result.Count,
                Width = glyphOffsets[end] - glyphOffsets[start]
            });
            start = end;
        }

        return result;
    }

    private static IReadOnlyList<FumeWordRange> BuildWordRanges(
        LyricLine line,
        IReadOnlyList<string> graphemes)
    {
        var result = new List<FumeWordRange>();
        var cursor = 0;
        foreach (var word in line.Words)
        {
            var count = SplitGraphemes(word.Text).Count;
            if (count == 0)
                continue;

            var start = Math.Clamp(cursor, 0, graphemes.Count);
            var end = Math.Clamp(start + count, start, graphemes.Count);
            while (end < graphemes.Count && string.IsNullOrWhiteSpace(graphemes[end]))
                end++;

            result.Add(new FumeWordRange(
                start,
                end,
                word.Start.TotalSeconds,
                word.Start.TotalSeconds + Math.Max(word.Duration.TotalSeconds, 0)));
            cursor = end;
        }

        return result;
    }

    internal static IReadOnlyList<string> SplitGraphemes(string text) =>
        EffectTextMetrics.SplitGraphemes(text);

    private static bool ChooseNaturalHero(LyricLine line, int nonWhitespaceCount, int index, int total)
    {
        if (nonWhitespaceCount is < 4 or > 28)
            return false;

        var centered = Math.Abs(index - total / 2d) / Math.Max(total, 1);
        return centered < 0.72 &&
               ((index + 1) % 6 == 0 || StableUnit($"{line.Text}:{index}") > 0.965);
    }

    private static string BuildLayoutSeed(IReadOnlyList<SourceEntry> entries)
    {
        var builder = new StringBuilder(entries.Count * 16);
        foreach (var entry in entries)
            builder.Append(entry.Index).Append(':').Append(entry.Line.Text).Append('|');
        return StableHash(builder.ToString()).ToString("X8", CultureInfo.InvariantCulture);
    }

    private static int ChooseFallbackHero(
        IReadOnlyList<SourceEntry> entries,
        Dictionary<string, (IReadOnlyList<string> Graphemes, int NonWhitespace)> graphemeCounts)
    {
        if (entries.Count == 0)
            return -1;
        for (var index = 0; index < entries.Count; index++)
        {
            var count = graphemeCounts[entries[index].Line.Text].NonWhitespace;
            if (ChooseNaturalHero(entries[index].Line, count, index, entries.Count))
                return -1;
        }

        var bestIndex = -1;
        var bestScore = double.NegativeInfinity;
        for (var index = 0; index < entries.Count; index++)
        {
            var count = graphemeCounts[entries[index].Line.Text].NonWhitespace;
            if (count is 0 or > 36)
                continue;

            var centered = Math.Abs(index - entries.Count / 2d) / Math.Max(entries.Count, 1);
            var lengthScore = count is >= 6 and <= 22 ? 1 : count <= 28 ? 0.72 : 0.36;
            var score = (1 - centered) * 0.62 + lengthScore * 0.34 +
                        StableUnit($"{entries[index].Line.Text}:{index}:hero") * 0.04;
            if (score <= bestScore)
                continue;
            bestScore = score;
            bestIndex = index;
        }

        if (bestIndex >= 0)
            return bestIndex;

        var shortestIndex = 0;
        var shortestCount = graphemeCounts[entries[0].Line.Text].Graphemes.Count;
        for (var index = 1; index < entries.Count; index++)
        {
            var total = graphemeCounts[entries[index].Line.Text].Graphemes.Count;
            if (total < shortestCount)
            {
                shortestCount = total;
                shortestIndex = index;
            }
        }
        return shortestIndex;
    }

    private static double StableUnit(string value)
    {
        return StableHash(value) % 10000 / 10000d;
    }

    private static uint StableHash(string value)
    {
        var hash = 2166136261u;
        foreach (var character in value)
        {
            hash ^= character;
            hash *= 16777619;
        }

        return hash;
    }

    private static double Mix(double from, double to, double amount) =>
        from + (to - from) * amount;

    private static double Clamp(double value, double min, double max) =>
        Math.Max(min, Math.Min(max, value));

    private readonly record struct SourceEntry(LyricLine Line, int Index);

    private readonly record struct ArrangedBlockInfo(
        SourceEntry Entry,
        bool IsHero,
        double WidthFactor,
        double GapFactor,
        double InlineFactor);

    private readonly record struct AttemptOptions(
        double PaperWidth,
        double ViewportHeight,
        int Columns,
        double Gap,
        double DensityScale,
        string SeedKey);

    private readonly record struct PreparedBlock(
        double FontSize,
        string TypefaceFamily,
        IReadOnlyList<string> Graphemes,
        IReadOnlyList<double> GlyphOffsets,
        IReadOnlyList<FumeRenderLine> RenderLines,
        IReadOnlyList<FumeWordRange> WordRanges,
        IReadOnlyList<int> WordRangeByGlyph,
        int LineCount);
}
