using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZZsnap.Models;

namespace ZZsnap.Services;

/// <summary>
/// 垂直滚动长截图拼接引擎（纯算法，不依赖 WPF Dispatcher / Win32，输出完全确定）。
/// 帧坐标约定：输入均为 top-down、32bpp BGRA；页面向下滚动时新帧内容整体上移，
/// 因而上一帧 [activeTop + dy .. activeBottom) 与新帧 [activeTop .. activeBottom - dy) 应逐像素重合。
/// 固定栏策略：吸顶栏只在长图最顶端保留一次；吸底栏延迟到 BuildFinalBitmap 才附着于最底端，
/// 流式阶段只追加真正新露出的 dy 行，避免吸顶/吸底栏重复。
/// </summary>
public sealed class VerticalImageStitcher
{
    // ── 判定阈值（与产品规格逐项对齐） ───────────────────────────────────────
    private const double UnchangedMadThreshold = 1.5;
    private const double UnchangedChangedRatioThreshold = 0.008;
    private const int ChangedPixelChannelThreshold = 8;
    private const double RowStickyMadThreshold = 2.0;
    private const double StickyBandMaxFrameRatio = 0.7;
    private const int MaxStickyHeight = 240;
    private const int CoarseBinCount = 32;
    private const int CoarseTopCandidates = 8;
    private const int CoarseMaxSampleRows = 48;
    private const int MinDy = 2;
    private const double MatchAcceptThreshold = 14.0;
    private const double MinOverlapTextureStdDev = 1.0;
    private const double DefaultDpi = 96.0;
    private const int MinEdgeOverlap = 8;
    private const int ScrollbarMinThumbRows = 12;
    private const int ScrollbarMinStripWidth = 2;
    private const double ScrollbarMinTrackRatio = 0.5;
    private const int ScrollbarThumbColorTolerance = 12;
    private const int ScrollbarThumbAlignmentTolerance = 4;
    private const int ScrollbarIndependenceTolerancePx = 4;
    private const int ScrollbarMinTrackThumbColorDistance = 16;

    private sealed class BodySegment
    {
        public byte[] Buffer = Array.Empty<byte>();
        public int RowCount;
    }

    private readonly record struct ScrollbarDetection(
        int XStart,
        int XEnd,
        int TrackColor,
        int ThumbColor,
        int ThumbTop,
        int ThumbBottom)
    {
        public int Width => XEnd - XStart;
    }

    private readonly int _maxHeight;
    private readonly List<BodySegment> _bodySegments = new();
    private byte[]? _footerRows;
    private byte[]? _prevFramePixels;
    private byte[]? _lastNoMatchFramePixels;
    private ScrollbarDetection? _prevScrollbarDetection;
    private ScrollbarDetection? _lastNoMatchScrollbarDetection;
    private int _width;
    private int _height;
    private int _rowStride;
    private int _marginX;
    private int _compareWidth;
    private int _coarseBins;
    private int _bodyHeight;
    private int _footerHeight;
    private int _maxStickyTop;
    private int _maxStickyBottom;
    private int _stickyTop;
    private int _stickyBottom;
    private bool _stickyInitialized;
    private int _frameCount;
    private bool _isMaxHeightReached;
    // 行指纹双缓冲：同一轮匹配中 prevFp / curFp 必须指向不同数组，跨轮复用避免每帧分配。
    private readonly byte[][] _rowFingerprintBuffers = new byte[2][];
    private int _nextRowFingerprintBuffer;
    private int[]? _fingerprintBinStarts;
    private int[]? _fingerprintBinCounts;
    private int _fingerprintBinCacheWidth;
    private int _fingerprintBinCacheBins;

    public VerticalImageStitcher(int maxHeight = 30000)
    {
        if (maxHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxHeight), "最大拼接高度必须大于 0。");
        _maxHeight = maxHeight;
    }

    /// <summary>帧宽度（物理像素）；尚未初始化时为 0。</summary>
    public int Width => _width;

    /// <summary>当前已拼接长图总高度（含延迟附着的吸底栏）；尚未初始化时为 0。</summary>
    public int TotalHeight => _bodyHeight + _footerHeight;

    public int FrameCount => _frameCount;

    public bool IsMaxHeightReached => _isMaxHeightReached;

    public int DetectedStickyTop => _stickyTop;

    public int DetectedStickyBottom => _stickyBottom;

    /// <summary>清空全部拼接状态与配置无关的运行时数据，保留 maxHeight 配置以便复用。</summary>
    public void Reset()
    {
        _bodySegments.Clear();
        _footerRows = null;
        _prevFramePixels = null;
        _lastNoMatchFramePixels = null;
        _prevScrollbarDetection = null;
        _lastNoMatchScrollbarDetection = null;
        _width = 0;
        _height = 0;
        _rowStride = 0;
        _marginX = 0;
        _compareWidth = 0;
        _coarseBins = 0;
        _bodyHeight = 0;
        _footerHeight = 0;
        _maxStickyTop = 0;
        _maxStickyBottom = 0;
        _stickyTop = 0;
        _stickyBottom = 0;
        _stickyInitialized = false;
        _frameCount = 0;
        _isMaxHeightReached = false;
    }

    /// <summary>追加一帧视口截图并返回拼接结果；Unchanged / NoMatch 不会污染已提交画布与固定栏状态。</summary>
    public StitchFrameResult AppendFrame(CapturedFramePixels frame)
    {
        ValidateFrame(frame);
        if (_frameCount == 0)
            return Initialize(frame);

        if (frame.Width != _width || frame.Height != _height)
        {
            throw new ArgumentException(
                $"帧尺寸与首帧不一致：期望 {_width}×{_height}，实际 {frame.Width}×{frame.Height}。",
                nameof(frame));
        }

        if (_isMaxHeightReached)
            return BuildResult(StitchFrameStatus.MaxHeightReached, 0, 0.0);

        byte[] prev = _prevFramePixels!;
        int prevStride = _rowStride;
        byte[] cur = frame.BgraPixels;
        int curStride = frame.Stride;

        ComputeUnchangedMetrics(prev, prevStride, cur, curStride, out double frameMad, out double changedRatio);
        if (frameMad < UnchangedMadThreshold && changedRatio < UnchangedChangedRatioThreshold)
        {
            double textureStdDev = ComputeActiveTextureStdDev(cur, curStride);
            bool lowTexture = textureStdDev < MinOverlapTextureStdDev;
            // 画面回到最后已提交帧：清除失效的 NoMatch 重同步锚点，避免后续误用陈旧帧。
            _lastNoMatchFramePixels = null;
            _lastNoMatchScrollbarDetection = null;
            return BuildResult(StitchFrameStatus.Unchanged, 0, frameMad, lowTexture);
        }

        DetectStickyBands(prev, prevStride, cur, curStride, out int candTop, out int candBottom, out bool stickyValid);
        int tentativeTop = _stickyTop;
        int tentativeBottom = _stickyBottom;
        if (stickyValid)
        {
            if (_stickyInitialized)
            {
                tentativeTop = Math.Min(_stickyTop, candTop);
                tentativeBottom = Math.Min(_stickyBottom, candBottom);
            }
            else
            {
                tentativeTop = candTop;
                tentativeBottom = candBottom;
            }
        }

        int activeTop = tentativeTop;
        int activeBottom = _height - tentativeBottom;
        int activeHeight = activeBottom - activeTop;
        int minOverlap = Math.Max(24, Math.Min(80, activeHeight / 5));
        int maxDy = activeHeight - minOverlap;
        if (activeHeight < minOverlap + MinDy || maxDy < MinDy)
        {
            StoreNoMatchAnchor(cur, curStride);
            _lastNoMatchScrollbarDetection = null;
            return BuildResult(StitchFrameStatus.NoMatch, 0, double.PositiveInfinity);
        }

        ScrollbarDetection? curScrollbar = DetectScrollbar(cur, curStride, activeTop, activeBottom);

        if (!FindBestMatch(
                prev, prevStride, cur, curStride, activeTop, activeBottom, MinDy, maxDy,
                out int bestDy, out double bestError))
        {
            // 与最后成功提交帧失配：若已有上一帧 NoMatch 锚点，且当前帧与锚点连续重叠，
            // 说明页面已滑过坏帧/大步跳帧，将锚点主体与当前帧增量衔接，避免永久失配。
            byte[]? anchor = _lastNoMatchFramePixels;
            if (anchor is not null &&
                FindBestMatch(
                    anchor, _rowStride, cur, curStride, activeTop, activeBottom, MinDy, maxDy,
                    out int anchorDy, out double anchorError))
            {
                int anchorStartRow = activeTop;
                int anchorNewRows = activeHeight;
                int edgeMaxDy = activeHeight - MinEdgeOverlap;
                if (edgeMaxDy >= MinDy &&
                    FindBestMatch(
                        prev, prevStride, anchor, _rowStride, activeTop, activeBottom,
                        MinDy, edgeMaxDy, out int stepDy, out _))
                {
                    // 锚点与已提交帧仍有可验证重叠（含最小重叠不足的“大跨步”）：
                    // 只补锚点相对 prev 新露出的行，避免把锚点整帧重复写入。
                    anchorNewRows = stepDy;
                    anchorStartRow = activeBottom - stepDy;
                }

                bool confirmedScrollbar = curScrollbar.HasValue &&
                    _lastNoMatchScrollbarDetection.HasValue &&
                    IsSameScrollbarCandidate(_lastNoMatchScrollbarDetection.Value, curScrollbar.Value) &&
                    IsScrollbarIndependent(_lastNoMatchScrollbarDetection.Value, curScrollbar.Value, anchorDy);

                StitchFrameResult resyncResult = CommitResync(
                    prev, prevStride, anchor, activeTop, activeBottom, anchorStartRow, anchorNewRows,
                    cur, curStride, anchorDy, tentativeTop, tentativeBottom, stickyValid,
                    confirmedScrollbar ? curScrollbar : null, anchorNewRows + anchorDy, anchorError);
                _prevScrollbarDetection = curScrollbar;
                _lastNoMatchFramePixels = null;
                _lastNoMatchScrollbarDetection = null;
                return resyncResult;
            }

            StoreNoMatchAnchor(cur, curStride);
            _lastNoMatchScrollbarDetection = curScrollbar;
            return BuildResult(StitchFrameStatus.NoMatch, 0, bestError);
        }

        bool confirmed = curScrollbar.HasValue &&
            _prevScrollbarDetection.HasValue &&
            IsSameScrollbarCandidate(_prevScrollbarDetection.Value, curScrollbar.Value) &&
            IsScrollbarIndependent(_prevScrollbarDetection.Value, curScrollbar.Value, bestDy);

        // 通过匹配后再提交状态：先按 tentativeBottom 调整主体尾部（含首帧吸底拆分、吸底收缩回收）。
        int oldFooterHeight = _footerHeight;
        if (tentativeBottom > oldFooterHeight)
        {
            TrimBodyTail(tentativeBottom - oldFooterHeight);
        }
        else if (oldFooterHeight > tentativeBottom)
        {
            int reclaimStartRow = _height - oldFooterHeight;
            int reclaimRows = oldFooterHeight - tentativeBottom;
            AppendRowsFrom(prev, prevStride, reclaimStartRow, reclaimRows);
        }

        int baseTotal = _bodyHeight + tentativeBottom;
        int quota = _maxHeight - baseTotal;
        int take = Math.Max(0, Math.Min(bestDy, quota));
        int appendStartRow = activeBottom - bestDy;
        if (take > 0)
            AppendRowsFrom(cur, curStride, appendStartRow, take);

        if (tentativeBottom > 0)
        {
            byte[] footer = new byte[checked(tentativeBottom * _rowStride)];
            CopyRows(cur, curStride, _height - tentativeBottom, footer, 0, tentativeBottom);
            _footerRows = footer;
            _footerHeight = tentativeBottom;
        }
        else
        {
            _footerRows = null;
            _footerHeight = 0;
        }

        _stickyTop = tentativeTop;
        _stickyBottom = tentativeBottom;
        if (stickyValid)
            _stickyInitialized = true;

        _frameCount++;
        CopyFrameIntoCompact(cur, curStride, prev);
        _prevScrollbarDetection = curScrollbar;
        _lastNoMatchFramePixels = null;
        _lastNoMatchScrollbarDetection = null;
        if (confirmed)
            ScrubBodyScrollbarRows(curScrollbar!.Value);

        bool truncated = take < bestDy;
        bool reachedMax = _bodyHeight + _footerHeight >= _maxHeight;
        _isMaxHeightReached = reachedMax;
        StitchFrameStatus status = truncated || reachedMax
            ? StitchFrameStatus.MaxHeightReached
            : StitchFrameStatus.Appended;
        return BuildResult(status, bestDy, bestError);
    }

    /// <summary>一次性合并增量行块并生成冻结的 Bgra32 最终长图；吸底栏仅在此时附着一次。</summary>
    public BitmapSource BuildFinalBitmap()
    {
        if (_frameCount == 0 || _width <= 0)
            throw new InvalidOperationException("尚未追加任何帧，无法生成最终长图。");

        int totalHeight = TotalHeight;
        if (totalHeight <= 0)
            throw new InvalidOperationException("拼接结果高度无效，无法生成最终长图。");

        long byteCount = (long)totalHeight * _rowStride;
        if (byteCount > int.MaxValue)
            throw new InvalidOperationException("拼接结果过大，无法一次性构造位图。");

        byte[] merged = new byte[(int)byteCount];
        int offset = 0;
        foreach (BodySegment segment in _bodySegments)
        {
            int byteLength = checked(segment.RowCount * _rowStride);
            if (byteLength <= 0)
                continue;
            Buffer.BlockCopy(segment.Buffer, 0, merged, offset, byteLength);
            offset += byteLength;
        }

        if (_footerRows is not null && _footerHeight > 0)
        {
            Buffer.BlockCopy(_footerRows, 0, merged, offset, checked(_footerHeight * _rowStride));
            offset += _footerHeight * _rowStride;
        }

        if (offset != merged.Length)
            throw new InvalidOperationException("内部拼接高度与像素缓冲区不一致。");

        BitmapSource bitmap = BitmapSource.Create(
            _width, totalHeight, DefaultDpi, DefaultDpi, PixelFormats.Bgra32, null, merged, _rowStride);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>
    /// 快速生成当前已拼接长图尾部（底部）的等比缩略图：先按最大宽度等比缩放，
    /// 若总高度超出 maxThumbHeight 则只取缩放结果的底部 maxThumbHeight 行。
    /// </summary>
    public BitmapSource BuildPreviewThumbnail(int maxThumbWidth = 180, int maxThumbHeight = 360)
    {
        if (maxThumbWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxThumbWidth), "缩略图最大宽度必须大于 0。");
        if (maxThumbHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxThumbHeight), "缩略图最大高度必须大于 0。");

        int totalHeight = TotalHeight;
        if (_frameCount == 0 || _width <= 0 || totalHeight <= 0)
            throw new InvalidOperationException("尚未追加任何帧，无法生成预览缩略图。");

        int thumbWidth = Math.Min(maxThumbWidth, _width);
        if (thumbWidth < 1)
            thumbWidth = 1;

        double scale = thumbWidth / (double)_width;
        int fullThumbHeight = (int)Math.Round(totalHeight * scale, MidpointRounding.AwayFromZero);
        if (fullThumbHeight < 1)
            fullThumbHeight = 1;
        int thumbHeight = Math.Min(fullThumbHeight, maxThumbHeight);

        int thumbStride = checked(thumbWidth * 4);
        byte[] pixels = new byte[checked(thumbStride * thumbHeight)];

        int[] sourceX = new int[thumbWidth];
        for (int tx = 0; tx < thumbWidth; tx++)
        {
            int sx = (int)((tx + 0.5) * _width / thumbWidth);
            if (sx < 0) sx = 0;
            if (sx >= _width) sx = _width - 1;
            sourceX[tx] = sx;
        }

        int firstFullRow = fullThumbHeight - thumbHeight;
        for (int ty = 0; ty < thumbHeight; ty++)
        {
            int fullRow = firstFullRow + ty;
            int sy = (int)((fullRow + 0.5) * totalHeight / fullThumbHeight);
            if (sy < 0) sy = 0;
            if (sy >= totalHeight) sy = totalHeight - 1;

            if (!TryGetLogicalRow(sy, out byte[] rowBuffer, out int rowOffset))
                rowBuffer = Array.Empty<byte>();
            int destRow = ty * thumbStride;
            for (int tx = 0; tx < thumbWidth; tx++)
            {
                int dest = destRow + tx * 4;
                if (rowBuffer.Length == 0)
                {
                    pixels[dest + 3] = 0xFF;
                    continue;
                }
                int src = rowOffset + sourceX[tx] * 4;
                pixels[dest] = rowBuffer[src];
                pixels[dest + 1] = rowBuffer[src + 1];
                pixels[dest + 2] = rowBuffer[src + 2];
                pixels[dest + 3] = rowBuffer[src + 3];
            }
        }

        BitmapSource bitmap = BitmapSource.Create(
            thumbWidth, thumbHeight, DefaultDpi, DefaultDpi, PixelFormats.Bgra32, null, pixels, thumbStride);
        bitmap.Freeze();
        return bitmap;
    }

    // ── 初始化与结果构造 ─────────────────────────────────────────────────────

    private StitchFrameResult Initialize(CapturedFramePixels frame)
    {
        _width = frame.Width;
        _height = frame.Height;
        _rowStride = checked(frame.Width * 4);
        _marginX = Math.Min(20, Math.Max(0, _width / 10));
        if (_width - 2 * _marginX < Math.Max(8, _width / 2))
            _marginX = 0;
        _compareWidth = _width - 2 * _marginX;
        _coarseBins = Math.Max(1, Math.Min(CoarseBinCount, _compareWidth));
        _maxStickyTop = Math.Min((int)(_height * 0.35), MaxStickyHeight);
        _maxStickyBottom = _maxStickyTop;
        _stickyTop = 0;
        _stickyBottom = 0;
        _stickyInitialized = false;
        _prevScrollbarDetection = null;
        _lastNoMatchScrollbarDetection = null;

        _prevFramePixels = new byte[checked(_rowStride * _height)];
        CopyFrameIntoCompact(frame.BgraPixels, frame.Stride, _prevFramePixels);
        _prevScrollbarDetection = DetectScrollbar(frame.BgraPixels, frame.Stride, 0, _height);

        int storedRows = Math.Min(_height, _maxHeight);
        AppendRowsFrom(frame.BgraPixels, frame.Stride, 0, storedRows);
        _frameCount = 1;
        _isMaxHeightReached = storedRows >= _maxHeight;
        StitchFrameStatus status = storedRows < _height
            ? StitchFrameStatus.MaxHeightReached
            : StitchFrameStatus.Initialized;
        return BuildResult(status, 0, 0.0);
    }

    private StitchFrameResult BuildResult(
        StitchFrameStatus status, int deltaY, double matchError, bool isLowTexture = false) =>
        new(status, deltaY, matchError, _width, TotalHeight, _frameCount, _stickyTop, _stickyBottom, isLowTexture);

    private void StoreNoMatchAnchor(byte[] cur, int curStride)
    {
        byte[] anchor = _lastNoMatchFramePixels ??= new byte[checked(_rowStride * _height)];
        CopyFrameIntoCompact(cur, curStride, anchor);
    }

    private StitchFrameResult CommitResync(
        byte[] prev, int prevStride, byte[] anchor, int activeTop, int activeBottom,
        int anchorStartRow, int anchorNewRows, byte[] cur, int curStride, int curDy,
        int tentativeTop, int tentativeBottom, bool stickyValid, ScrollbarDetection? scrollbar,
        int reportedDeltaY, double matchError)
    {
        int oldFooterHeight = _footerHeight;
        if (tentativeBottom > oldFooterHeight)
        {
            TrimBodyTail(tentativeBottom - oldFooterHeight);
        }
        else if (oldFooterHeight > tentativeBottom)
        {
            int reclaimStartRow = _height - oldFooterHeight;
            int reclaimRows = oldFooterHeight - tentativeBottom;
            AppendRowsFrom(prev, prevStride, reclaimStartRow, reclaimRows);
        }

        int baseTotal = _bodyHeight + tentativeBottom;
        int quota = Math.Max(0, _maxHeight - baseTotal);
        int takeAnchor = Math.Max(0, Math.Min(anchorNewRows, quota));
        if (takeAnchor > 0)
            AppendRowsFrom(anchor, _rowStride, anchorStartRow, takeAnchor);
        quota -= takeAnchor;

        int takeCur = Math.Max(0, Math.Min(curDy, quota));
        int curStartRow = activeBottom - curDy;
        if (takeCur > 0)
            AppendRowsFrom(cur, curStride, curStartRow, takeCur);

        if (tentativeBottom > 0)
        {
            byte[] footer = new byte[checked(tentativeBottom * _rowStride)];
            CopyRows(cur, curStride, _height - tentativeBottom, footer, 0, tentativeBottom);
            _footerRows = footer;
            _footerHeight = tentativeBottom;
        }
        else
        {
            _footerRows = null;
            _footerHeight = 0;
        }

        _stickyTop = tentativeTop;
        _stickyBottom = tentativeBottom;
        if (stickyValid)
            _stickyInitialized = true;

        _frameCount++;
        CopyFrameIntoCompact(cur, curStride, prev);
        if (scrollbar.HasValue)
            ScrubBodyScrollbarRows(scrollbar.Value);

        bool truncated = takeAnchor < anchorNewRows || takeCur < curDy;
        bool reachedMax = _bodyHeight + _footerHeight >= _maxHeight;
        _isMaxHeightReached = reachedMax;
        StitchFrameStatus status = truncated || reachedMax
            ? StitchFrameStatus.MaxHeightReached
            : StitchFrameStatus.Appended;
        return BuildResult(status, reportedDeltaY, matchError);
    }

    private static void ValidateFrame(CapturedFramePixels frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width <= 0 || frame.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(frame), "帧宽高必须大于 0。");
        if (frame.BgraPixels is null)
            throw new ArgumentException("帧像素缓冲区不能为空。", nameof(frame));
        if (frame.Stride < (long)frame.Width * 4)
            throw new ArgumentException("帧 Stride 小于 Width × 4。", nameof(frame));

        long requiredBytes = (long)frame.Stride * (frame.Height - 1) + (long)frame.Width * 4;
        if (frame.BgraPixels.LongLength < requiredBytes)
            throw new ArgumentException("帧像素缓冲区长度不足以覆盖 Width × Height。", nameof(frame));
    }

    // ── 帧间无变化 / 固定栏检测 ─────────────────────────────────────────────

    private void ComputeUnchangedMetrics(
        byte[] prev, int prevStride, byte[] cur, int curStride, out double mad, out double changedRatio)
    {
        int startByte = _marginX * 4;
        int validRowBytes = _compareWidth * 4;
        long diffSum = 0;
        long changedPixels = 0;

        unsafe
        {
            fixed (byte* prevBase = prev)
            fixed (byte* curBase = cur)
            {
                for (int y = 0; y < _height; y++)
                {
                    byte* prevPixel = prevBase + (long)y * prevStride + startByte;
                    byte* curPixel = curBase + (long)y * curStride + startByte;
                    for (int x = 0; x < _compareWidth; x++, prevPixel += 4, curPixel += 4)
                    {
                        int db = curPixel[0] - prevPixel[0];
                        int dg = curPixel[1] - prevPixel[1];
                        int dr = curPixel[2] - prevPixel[2];
                        if (db < 0) db = -db;
                        if (dg < 0) dg = -dg;
                        if (dr < 0) dr = -dr;
                        diffSum += db + dg + dr;
                        if (db > ChangedPixelChannelThreshold ||
                            dg > ChangedPixelChannelThreshold ||
                            dr > ChangedPixelChannelThreshold)
                        {
                            changedPixels++;
                        }
                    }
                }
            }
        }

        long pixelCount = (long)_compareWidth * _height;
        mad = diffSum / (double)(pixelCount * 3);
        changedRatio = changedPixels / (double)pixelCount;
    }

    private double ComputeActiveTextureStdDev(byte[] pixels, int stride)
    {
        int top = _stickyTop;
        int bottom = _height - _stickyBottom;
        if (bottom - top < 4)
        {
            top = 0;
            bottom = _height;
        }

        int stepX = 2;
        int cols = _compareWidth / stepX;
        if (cols < 1)
        {
            stepX = 1;
            cols = _compareWidth;
        }
        int stepY = bottom - top > 120 ? 2 : 1;
        int startByte = _marginX * 4;
        long lumaSum = 0;
        long lumaSquareSum = 0;
        long sampleCount = 0;
        for (int y = top; y < bottom; y += stepY)
        {
            int index = y * stride + startByte;
            for (int c = 0; c < cols; c++, index += stepX * 4)
            {
                int luma = (pixels[index + 2] * 77 + pixels[index + 1] * 150 + pixels[index] * 29) >> 8;
                lumaSum += luma;
                lumaSquareSum += (long)luma * luma;
                sampleCount++;
            }
        }

        if (sampleCount <= 0)
            return 0;
        double meanLuma = lumaSum / (double)sampleCount;
        double variance = lumaSquareSum / (double)sampleCount - meanLuma * meanLuma;
        return variance > 0 ? Math.Sqrt(variance) : 0;
    }

    // ── 右侧滚动条滑块检测与净化 ─────────────────────────────────────────────

    private ScrollbarDetection? DetectScrollbar(byte[] pixels, int stride, int activeTop, int activeBottom)
    {
        if (_marginX < ScrollbarMinStripWidth || activeBottom - activeTop < ScrollbarMinThumbRows * 2)
            return null;

        int rows = activeBottom - activeTop;
        int minTrackCount = (int)Math.Ceiling(rows * ScrollbarMinTrackRatio);
        var candidates = new List<(int X, int TrackColor, int ThumbColor, int ThumbTop, int ThumbBottom)>();
        int marginStart = _width - _marginX;

        for (int x = marginStart; x < _width; x++)
        {
            var counts = new Dictionary<int, int>();
            int trackColor = 0;
            int trackCount = 0;
            for (int y = activeTop; y < activeBottom; y++)
            {
                int index = y * stride + x * 4;
                int color = pixels[index] | (pixels[index + 1] << 8) | (pixels[index + 2] << 16);
                counts.TryGetValue(color, out int count);
                count++;
                counts[color] = count;
                if (count > trackCount)
                {
                    trackCount = count;
                    trackColor = color;
                }
            }

            if (trackCount < minTrackCount)
                continue;

            int bestRunStart = -1;
            int bestRunLength = 0;
            int bestRunColor = 0;
            int row = activeTop;
            while (row < activeBottom)
            {
                int color = ReadPixelColor(pixels, row, x, stride);
                if (color == trackColor)
                {
                    row++;
                    continue;
                }

                int runStart = row;
                int baseColor = color;
                int end = row + 1;
                while (end < activeBottom)
                {
                    int nextColor = ReadPixelColor(pixels, end, x, stride);
                    if (nextColor == trackColor || ColorDistance(nextColor, baseColor) > ScrollbarThumbColorTolerance)
                        break;
                    end++;
                }
                int runLength = end - runStart;
                if (runLength > bestRunLength)
                {
                    bestRunLength = runLength;
                    bestRunStart = runStart;
                    bestRunColor = baseColor;
                }
                row = end;
            }

            if (bestRunStart < 0 || bestRunLength < ScrollbarMinThumbRows)
                continue;
            if (ColorDistance(trackColor, bestRunColor) < ScrollbarMinTrackThumbColorDistance)
                continue;

            candidates.Add((x, trackColor, bestRunColor, bestRunStart, bestRunStart + bestRunLength));
        }

        if (candidates.Count < ScrollbarMinStripWidth)
            return null;

        ScrollbarDetection? best = null;
        int groupStartIndex = 0;
        while (groupStartIndex < candidates.Count)
        {
            var first = candidates[groupStartIndex];
            int groupEndIndex = groupStartIndex;
            int thumbTopMin = first.ThumbTop;
            int thumbTopMax = first.ThumbTop;
            int thumbBottomMin = first.ThumbBottom;
            int thumbBottomMax = first.ThumbBottom;
            while (groupEndIndex + 1 < candidates.Count)
            {
                var next = candidates[groupEndIndex + 1];
                if (next.X != candidates[groupEndIndex].X + 1 ||
                    next.TrackColor != first.TrackColor ||
                    Math.Abs(next.ThumbTop - first.ThumbTop) > ScrollbarThumbAlignmentTolerance ||
                    Math.Abs(next.ThumbBottom - first.ThumbBottom) > ScrollbarThumbAlignmentTolerance)
                {
                    break;
                }
                groupEndIndex++;
                if (next.ThumbTop < thumbTopMin) thumbTopMin = next.ThumbTop;
                if (next.ThumbTop > thumbTopMax) thumbTopMax = next.ThumbTop;
                if (next.ThumbBottom < thumbBottomMin) thumbBottomMin = next.ThumbBottom;
                if (next.ThumbBottom > thumbBottomMax) thumbBottomMax = next.ThumbBottom;
            }

            int groupWidth = groupEndIndex - groupStartIndex + 1;
            if (groupWidth >= ScrollbarMinStripWidth)
            {
                var candidate = new ScrollbarDetection(
                    first.X,
                    candidates[groupEndIndex].X + 1,
                    first.TrackColor,
                    first.ThumbColor,
                    thumbTopMin,
                    thumbBottomMax);
                if (best is null || candidate.Width > best.Value.Width)
                    best = candidate;
            }
            groupStartIndex = groupEndIndex + 1;
        }

        return best;
    }

    private static int ReadPixelColor(byte[] pixels, int row, int x, int stride)
    {
        int index = row * stride + x * 4;
        return pixels[index] | (pixels[index + 1] << 8) | (pixels[index + 2] << 16);
    }

    private static int ColorDistance(int a, int b)
    {
        int db = Math.Abs((a & 0xFF) - (b & 0xFF));
        int dg = Math.Abs(((a >> 8) & 0xFF) - ((b >> 8) & 0xFF));
        int dr = Math.Abs(((a >> 16) & 0xFF) - ((b >> 16) & 0xFF));
        return db + dg + dr;
    }

    private static bool IsSameScrollbarCandidate(ScrollbarDetection a, ScrollbarDetection b) =>
        a.XStart == b.XStart && a.XEnd == b.XEnd && a.TrackColor == b.TrackColor;

    private static bool IsScrollbarIndependent(ScrollbarDetection prev, ScrollbarDetection cur, int contentDy)
    {
        int expectedThumbTop = prev.ThumbTop - contentDy;
        return Math.Abs(cur.ThumbTop - expectedThumbTop) > ScrollbarIndependenceTolerancePx;
    }

    private void ScrubBodyScrollbarRows(ScrollbarDetection detection)
    {
        byte blue = (byte)(detection.TrackColor & 0xFF);
        byte green = (byte)((detection.TrackColor >> 8) & 0xFF);
        byte red = (byte)((detection.TrackColor >> 16) & 0xFF);
        int xStart = detection.XStart;
        int width = detection.Width;
        int globalRow = 0;
        foreach (BodySegment segment in _bodySegments)
        {
            int firstLocal = Math.Max(0, _stickyTop - globalRow);
            for (int local = firstLocal; local < segment.RowCount; local++)
            {
                int offset = local * _rowStride + xStart * 4;
                for (int k = 0; k < width; k++, offset += 4)
                {
                    segment.Buffer[offset] = blue;
                    segment.Buffer[offset + 1] = green;
                    segment.Buffer[offset + 2] = red;
                    segment.Buffer[offset + 3] = 0xFF;
                }
            }
            globalRow += segment.RowCount;
        }
    }

    private void DetectStickyBands(
        byte[] prev, int prevStride, byte[] cur, int curStride, out int candTop, out int candBottom, out bool valid)
    {
        int top = 0;
        while (top < _maxStickyTop && RowMad(prev, prevStride, cur, curStride, top, top) < RowStickyMadThreshold)
            top++;
        candTop = top;

        int bottom = 0;
        while (bottom < _maxStickyBottom &&
               RowMad(prev, prevStride, cur, curStride, _height - 1 - bottom, _height - 1 - bottom) < RowStickyMadThreshold)
        {
            bottom++;
        }
        candBottom = bottom;

        // 至少存在一条静止带，且静止带之和小于整帧 70%，其余区域必须真正在滚动。
        valid = (candTop > 0 || candBottom > 0) &&
                candTop + candBottom < _height * StickyBandMaxFrameRatio &&
                candTop + candBottom < _height;
    }

    private double RowMad(byte[] prev, int prevStride, byte[] cur, int curStride, int prevRow, int curRow)
    {
        long sum = 0;
        int startByte = _marginX * 4;
        unsafe
        {
            fixed (byte* prevBase = prev)
            fixed (byte* curBase = cur)
            {
                byte* prevPixel = prevBase + (long)prevRow * prevStride + startByte;
                byte* curPixel = curBase + (long)curRow * curStride + startByte;
                for (int x = 0; x < _compareWidth; x++, prevPixel += 4, curPixel += 4)
                {
                    int db = curPixel[0] - prevPixel[0];
                    int dg = curPixel[1] - prevPixel[1];
                    int dr = curPixel[2] - prevPixel[2];
                    if (db < 0) db = -db;
                    if (dg < 0) dg = -dg;
                    if (dr < 0) dr = -dr;
                    sum += db + dg + dr;
                }
            }
        }
        return sum / (double)(_compareWidth * 3);
    }

    // ── 两阶段垂直位移匹配 ───────────────────────────────────────────────────

    private bool FindBestMatch(
        byte[] prev, int prevStride, byte[] cur, int curStride,
        int activeTop, int activeBottom, int minDy, int maxDy,
        out int bestDy, out double bestError)
    {
        bestDy = -1;
        bestError = double.PositiveInfinity;
        if (maxDy < minDy)
            return false;

        int fingerprintBytes = checked(_height * _coarseBins * 3);
        byte[] prevFp = AcquireRowFingerprintBuffer(fingerprintBytes);
        byte[] curFp = AcquireRowFingerprintBuffer(fingerprintBytes);
        BuildRowFingerprints(prev, prevStride, prevFp);
        BuildRowFingerprints(cur, curStride, curFp);

        // 第一阶段：行指纹（32 个水平分箱 RGB 均值）粗搜，保留误差最小的 8 个候选。
        int[] topDy = new int[CoarseTopCandidates];
        double[] topScore = new double[CoarseTopCandidates];
        int topCount = 0;
        for (int dy = minDy; dy <= maxDy; dy++)
        {
            double score = ComputeCoarseScore(prevFp, curFp, activeTop, activeBottom, dy);
            if (topCount < CoarseTopCandidates)
            {
                int pos = topCount;
                topDy[pos] = dy;
                topScore[pos] = score;
                topCount++;
                while (pos > 0 && topScore[pos] < topScore[pos - 1])
                {
                    (topScore[pos], topScore[pos - 1]) = (topScore[pos - 1], topScore[pos]);
                    (topDy[pos], topDy[pos - 1]) = (topDy[pos - 1], topDy[pos]);
                    pos--;
                }
            }
            else if (score < topScore[CoarseTopCandidates - 1])
            {
                int pos = CoarseTopCandidates - 1;
                topDy[pos] = dy;
                topScore[pos] = score;
                while (pos > 0 && topScore[pos] < topScore[pos - 1])
                {
                    (topScore[pos], topScore[pos - 1]) = (topScore[pos - 1], topScore[pos]);
                    (topDy[pos], topDy[pos - 1]) = (topDy[pos - 1], topDy[pos]);
                    pos--;
                }
            }
        }

        if (topCount == 0)
            return false;

        // 第二阶段：对 Top-8 及 ±1 邻域在真实重叠带上做精确 RGB MAD + 纹理校验。
        var evaluated = new HashSet<int>();
        double bestMad = double.PositiveInfinity;
        double bestAnyMad = double.PositiveInfinity;
        int bestTexturedDy = -1;
        ReadOnlySpan<int> neighborOffsets = stackalloc int[] { 0, -1, 1 };
        for (int i = 0; i < topCount; i++)
        {
            foreach (int offset in neighborOffsets)
            {
                int dy = topDy[i] + offset;
                if (dy < minDy || dy > maxDy || !evaluated.Add(dy))
                    continue;

                double abortAbove = bestTexturedDy >= 0 ? bestMad : double.PositiveInfinity;
                double mad = ComputeFineMad(
                    prev, prevStride, cur, curStride, activeTop, activeBottom, dy, abortAbove,
                    out double textureStdDev, out bool aborted);
                if (aborted)
                    continue;

                if (mad < bestAnyMad)
                    bestAnyMad = mad;

                if (textureStdDev < MinOverlapTextureStdDev)
                    continue;

                if (mad < bestMad - 1e-9 ||
                    (Math.Abs(mad - bestMad) <= 1e-9 && bestTexturedDy >= 0 && dy < bestTexturedDy))
                {
                    bestMad = mad;
                    bestTexturedDy = dy;
                }
            }
        }

        if (bestTexturedDy < 0)
        {
            bestError = bestAnyMad;
            return false;
        }

        bestDy = bestTexturedDy;
        bestError = bestMad;
        return bestMad <= MatchAcceptThreshold;
    }

    private byte[] AcquireRowFingerprintBuffer(int requiredLength)
    {
        int slot = _nextRowFingerprintBuffer;
        _nextRowFingerprintBuffer = slot ^ 1;
        byte[]? buffer = _rowFingerprintBuffers[slot];
        if (buffer is null || buffer.Length < requiredLength)
        {
            buffer = new byte[requiredLength];
            _rowFingerprintBuffers[slot] = buffer;
        }
        return buffer;
    }

    private void EnsureFingerprintBins()
    {
        int bins = _coarseBins;
        if (_fingerprintBinStarts is not null &&
            _fingerprintBinCounts is not null &&
            _fingerprintBinCacheWidth == _compareWidth &&
            _fingerprintBinCacheBins == bins)
            return;

        int[] starts = new int[bins];
        int[] counts = new int[bins];
        for (int b = 0; b < bins; b++)
        {
            int bx0 = (int)((long)b * _compareWidth / bins);
            int bx1 = (int)((long)(b + 1) * _compareWidth / bins);
            if (bx1 <= bx0)
                bx1 = bx0 + 1;
            if (bx1 > _compareWidth)
                bx1 = _compareWidth;
            starts[b] = bx0;
            counts[b] = bx1 - bx0;
        }
        _fingerprintBinStarts = starts;
        _fingerprintBinCounts = counts;
        _fingerprintBinCacheWidth = _compareWidth;
        _fingerprintBinCacheBins = bins;
    }

    private void BuildRowFingerprints(byte[] pixels, int stride, byte[] fingerprints)
    {
        int bins = _coarseBins;
        int rowFpBytes = bins * 3;
        EnsureFingerprintBins();
        int xStart = _marginX;
        int[] binStarts = _fingerprintBinStarts!;
        int[] binCounts = _fingerprintBinCounts!;
        unsafe
        {
            fixed (byte* pixelsBase = pixels)
            fixed (byte* fpBasePtr = fingerprints)
            {
                for (int y = 0; y < _height; y++)
                {
                    byte* rowBase = pixelsBase + (long)y * stride + xStart * 4;
                    byte* fpRow = fpBasePtr + (long)y * rowFpBytes;
                    for (int b = 0; b < bins; b++)
                    {
                        int count = binCounts[b];
                        byte* pixel = rowBase + binStarts[b] * 4;
                        long sumB = 0;
                        long sumG = 0;
                        long sumR = 0;
                        for (int k = 0; k < count; k++, pixel += 4)
                        {
                            sumB += pixel[0];
                            sumG += pixel[1];
                            sumR += pixel[2];
                        }
                        int half = count / 2;
                        fpRow[b * 3] = (byte)((sumB + half) / count);
                        fpRow[b * 3 + 1] = (byte)((sumG + half) / count);
                        fpRow[b * 3 + 2] = (byte)((sumR + half) / count);
                    }
                }
            }
        }
    }

    private double ComputeCoarseScore(byte[] prevFp, byte[] curFp, int activeTop, int activeBottom, int dy)
    {
        int overlap = activeBottom - activeTop - dy;
        if (overlap <= 0)
            return double.PositiveInfinity;

        int rowFpBytes = _coarseBins * 3;
        int rowStep = Math.Max(1, overlap / CoarseMaxSampleRows);
        long sum = 0;
        long count = 0;
        unsafe
        {
            fixed (byte* prevBasePtr = prevFp)
            fixed (byte* curBasePtr = curFp)
            {
                if (Avx2.IsSupported)
                {
                    Vector256<uint> accumulator256 = Vector256<uint>.Zero;
                    Vector128<uint> accumulator128 = Vector128<uint>.Zero;
                    long scalarSum = 0;
                    for (int k = 0; k < overlap; k += rowStep)
                    {
                        byte* prevRow = prevBasePtr + (long)(activeTop + dy + k) * rowFpBytes;
                        byte* curRow = curBasePtr + (long)(activeTop + k) * rowFpBytes;
                        int j = 0;
                        for (; j <= rowFpBytes - 32; j += 32)
                        {
                            Vector256<byte> a = Avx.LoadVector256(curRow + j);
                            Vector256<byte> b = Avx.LoadVector256(prevRow + j);
                            Vector256<ushort> sad = Avx2.SumAbsoluteDifferences(a, b);
                            var (lower, upper) = Vector256.Widen(sad);
                            accumulator256 += lower + upper;
                        }
                        if (j <= rowFpBytes - 16)
                        {
                            Vector128<byte> a = Sse2.LoadVector128(curRow + j);
                            Vector128<byte> b = Sse2.LoadVector128(prevRow + j);
                            Vector128<ushort> sad = Sse2.SumAbsoluteDifferences(a, b);
                            var (lower, upper) = Vector128.Widen(sad);
                            accumulator128 += lower + upper;
                            j += 16;
                        }
                        for (; j < rowFpBytes; j++)
                        {
                            int diff = curRow[j] - prevRow[j];
                            scalarSum += diff < 0 ? -diff : diff;
                        }
                        count += rowFpBytes;
                    }

                    Vector128<uint> combined = accumulator256.GetLower() + accumulator256.GetUpper() + accumulator128;
                    ulong vectorSum = combined.GetElement(0);
                    vectorSum += combined.GetElement(1);
                    vectorSum += combined.GetElement(2);
                    vectorSum += combined.GetElement(3);
                    sum = scalarSum + (long)vectorSum;
                }
                else if (Sse2.IsSupported)
                {
                    Vector128<uint> accumulator128 = Vector128<uint>.Zero;
                    long scalarSum = 0;
                    for (int k = 0; k < overlap; k += rowStep)
                    {
                        byte* prevRow = prevBasePtr + (long)(activeTop + dy + k) * rowFpBytes;
                        byte* curRow = curBasePtr + (long)(activeTop + k) * rowFpBytes;
                        int j = 0;
                        for (; j <= rowFpBytes - 16; j += 16)
                        {
                            Vector128<byte> a = Sse2.LoadVector128(curRow + j);
                            Vector128<byte> b = Sse2.LoadVector128(prevRow + j);
                            Vector128<ushort> sad = Sse2.SumAbsoluteDifferences(a, b);
                            var (lower, upper) = Vector128.Widen(sad);
                            accumulator128 += lower + upper;
                        }
                        for (; j < rowFpBytes; j++)
                        {
                            int diff = curRow[j] - prevRow[j];
                            scalarSum += diff < 0 ? -diff : diff;
                        }
                        count += rowFpBytes;
                    }

                    ulong vectorSum = accumulator128.GetElement(0);
                    vectorSum += accumulator128.GetElement(1);
                    vectorSum += accumulator128.GetElement(2);
                    vectorSum += accumulator128.GetElement(3);
                    sum = scalarSum + (long)vectorSum;
                }
                else
                {
                    for (int k = 0; k < overlap; k += rowStep)
                    {
                        byte* prevRow = prevBasePtr + (long)(activeTop + dy + k) * rowFpBytes;
                        byte* curRow = curBasePtr + (long)(activeTop + k) * rowFpBytes;
                        for (int j = 0; j < rowFpBytes; j++)
                        {
                            int diff = curRow[j] - prevRow[j];
                            sum += diff < 0 ? -diff : diff;
                        }
                        count += rowFpBytes;
                    }
                }
            }
        }
        return count > 0 ? sum / (double)count : double.PositiveInfinity;
    }

    private double ComputeFineMad(
        byte[] prev, int prevStride, byte[] cur, int curStride,
        int activeTop, int activeBottom, int dy, double abortAbove,
        out double textureStdDev, out bool aborted)
    {
        aborted = false;
        textureStdDev = 0;
        int overlap = activeBottom - activeTop - dy;
        if (overlap <= 0)
            return double.PositiveInfinity;

        const int stepX = 2;
        int stepY = overlap > 120 ? 2 : 1;
        int cols = (_compareWidth + stepX - 1) / stepX;
        int rows = (overlap + stepY - 1) / stepY;
        long totalSamples = (long)rows * cols;
        if (totalSamples <= 0)
            return double.PositiveInfinity;
        long totalComponents = totalSamples * 3;
        int startByte = _marginX * 4;
        bool canAbort = !double.IsInfinity(abortAbove) && abortAbove < double.MaxValue / 2;

        long diffSum = 0;
        long lumaSum = 0;
        long lumaSquareSum = 0;
        int advance = stepX * 4;
        unsafe
        {
            fixed (byte* prevBase = prev)
            fixed (byte* curBase = cur)
            {
                for (int r = 0; r < rows; r++)
                {
                    int k = r * stepY;
                    byte* prevPixel = prevBase + (long)(activeTop + dy + k) * prevStride + startByte;
                    byte* curPixel = curBase + (long)(activeTop + k) * curStride + startByte;
                    for (int c = 0; c < cols; c++, prevPixel += advance, curPixel += advance)
                    {
                        int db = curPixel[0] - prevPixel[0];
                        int dg = curPixel[1] - prevPixel[1];
                        int dr = curPixel[2] - prevPixel[2];
                        if (db < 0) db = -db;
                        if (dg < 0) dg = -dg;
                        if (dr < 0) dr = -dr;
                        diffSum += db + dg + dr;

                        int luma = (curPixel[2] * 77 + curPixel[1] * 150 + curPixel[0] * 29) >> 8;
                        lumaSum += luma;
                        lumaSquareSum += (long)luma * luma;
                    }

                    if (canAbort && diffSum > abortAbove * totalComponents)
                    {
                        aborted = true;
                        return double.PositiveInfinity;
                    }
                }
            }
        }

        double meanLuma = lumaSum / (double)totalSamples;
        double variance = lumaSquareSum / (double)totalSamples - meanLuma * meanLuma;
        textureStdDev = variance > 0 ? Math.Sqrt(variance) : 0;
        return diffSum / (double)totalComponents;
    }

    // ── 分块流式存储与合并 ───────────────────────────────────────────────────

    private void AppendRowsFrom(byte[] source, int sourceStride, int startRow, int rowCount)
    {
        if (rowCount <= 0)
            return;
        byte[] chunk = new byte[checked(rowCount * _rowStride)];
        CopyRows(source, sourceStride, startRow, chunk, 0, rowCount);
        _bodySegments.Add(new BodySegment { Buffer = chunk, RowCount = rowCount });
        _bodyHeight += rowCount;
    }

    private void TrimBodyTail(int rows)
    {
        if (rows <= 0)
            return;
        if (rows > _bodyHeight)
            throw new InvalidOperationException("内部状态异常：待裁剪行数超过主体高度。");

        int remaining = rows;
        while (remaining > 0 && _bodySegments.Count > 0)
        {
            int lastIndex = _bodySegments.Count - 1;
            BodySegment last = _bodySegments[lastIndex];
            if (last.RowCount <= remaining)
            {
                remaining -= last.RowCount;
                _bodySegments.RemoveAt(lastIndex);
            }
            else
            {
                last.RowCount -= remaining;
                remaining = 0;
            }
        }
        _bodyHeight -= rows;
    }

    private void CopyRows(byte[] source, int sourceStride, int startRow, byte[] destination, int destinationOffset, int rowCount)
    {
        if (rowCount <= 0)
            return;
        if (sourceStride == _rowStride)
        {
            Buffer.BlockCopy(source, checked(startRow * _rowStride), destination, destinationOffset,
                checked(rowCount * _rowStride));
            return;
        }
        for (int r = 0; r < rowCount; r++)
        {
            Buffer.BlockCopy(
                source, checked((startRow + r) * sourceStride),
                destination, checked(destinationOffset + r * _rowStride),
                _rowStride);
        }
    }

    private void CopyFrameIntoCompact(byte[] source, int sourceStride, byte[] destination)
    {
        if (sourceStride == _rowStride)
        {
            Buffer.BlockCopy(source, 0, destination, 0, checked(_rowStride * _height));
            return;
        }
        for (int r = 0; r < _height; r++)
            Buffer.BlockCopy(source, r * sourceStride, destination, r * _rowStride, _rowStride);
    }

    private bool TryGetLogicalRow(int logicalRow, out byte[] buffer, out int rowOffset)
    {
        if (logicalRow >= 0 && logicalRow < _bodyHeight)
        {
            int offsetRows = 0;
            foreach (BodySegment segment in _bodySegments)
            {
                if (logicalRow < offsetRows + segment.RowCount)
                {
                    buffer = segment.Buffer;
                    rowOffset = (logicalRow - offsetRows) * _rowStride;
                    return true;
                }
                offsetRows += segment.RowCount;
            }
        }
        else if (logicalRow >= _bodyHeight && logicalRow < _bodyHeight + _footerHeight && _footerRows is not null)
        {
            buffer = _footerRows;
            rowOffset = (logicalRow - _bodyHeight) * _rowStride;
            return true;
        }

        buffer = Array.Empty<byte>();
        rowOffset = 0;
        return false;
    }
}
