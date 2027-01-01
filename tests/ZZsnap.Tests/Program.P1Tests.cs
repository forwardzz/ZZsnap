using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZZsnap.Models;
using ZZsnap.Rendering;
using ZZsnap.Services;
using ZZsnap.UI;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using FlowDirection = System.Windows.FlowDirection;
using Point = System.Windows.Point;
using WpfButton = System.Windows.Controls.Button;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfSeparator = System.Windows.Controls.Separator;
using WpfWindow = System.Windows.Window;
using Forms = System.Windows.Forms;

namespace ZZsnap.Tests;

internal static partial class Program
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint dwAffinity);

    private static readonly BindingFlags P1PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static BitmapSource P1MakeBitmapFromBgra(byte[] pixels, int width, int height)
    {
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bmp.Freeze();
        return bmp;
    }

    private static byte[] P1MakeTexturePage(int width, int height, int seed)
    {
        byte[] bytes = new byte[width * height * 4];
        uint state = (uint)(seed * 2654435761u + 0x9E3779B9u);
        if (state == 0) state = 0x12345678u;
        for (int i = 0; i < bytes.Length; i += 4)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            bytes[i] = (byte)(state & 0xFF);
            bytes[i + 1] = (byte)((state >> 8) & 0xFF);
            bytes[i + 2] = (byte)((state >> 16) & 0xFF);
            bytes[i + 3] = 0xFF;
        }
        return bytes;
    }

    private static byte[] P1MakeBarPattern(int width, int height, int kind)
    {
        byte[] bytes = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                if (kind == 0)
                {
                    bytes[i] = (byte)(24 + (x % 32) * 3);
                    bytes[i + 1] = (byte)(60 + (y % 11) * 5);
                    bytes[i + 2] = (byte)(120 + (x * 7 + y) % 70);
                }
                else
                {
                    bytes[i] = (byte)(180 - (x % 41) * 2);
                    bytes[i + 1] = (byte)(40 + (y % 17) * 4);
                    bytes[i + 2] = (byte)(90 + (x + y * 3) % 80);
                }
                bytes[i + 3] = 0xFF;
            }
        }
        return bytes;
    }

    private static CapturedFramePixels P1FrameFromPage(byte[] page, int pageWidth, int pageHeight, int top, int frameHeight)
    {
        int stride = pageWidth * 4;
        byte[] frame = new byte[stride * frameHeight];
        Buffer.BlockCopy(page, top * stride, frame, 0, frame.Length);
        return new CapturedFramePixels(pageWidth, frameHeight, stride, frame);
    }

    private static double P1MeanAbsDiff(byte[] actual, byte[] expected, int width, int height, int xFrom, int xTo, int yFrom, int yTo, int expectedYOffset = 0)
    {
        long sum = 0; long count = 0;
        if (xFrom < 0 || xTo > width || xFrom >= xTo || yFrom < 0 || yTo > height || yFrom >= yTo)
            throw new ArgumentOutOfRangeException(nameof(yFrom), $"invalid MAD window x[{xFrom},{xTo}) y[{yFrom},{yTo}) for {width}x{height}");
        int delta = expectedYOffset * width * 4;
        for (int y = yFrom; y < yTo; y++)
        {
            int rowStart = (y * width + xFrom) * 4;
            int rowEnd = (y * width + xTo) * 4;
            for (int i = rowStart; i < rowEnd; i++)
            {
                if ((i & 3) == 3) continue;
                if (i - delta < 0 || i - delta >= expected.Length)
                    throw new ArgumentOutOfRangeException(nameof(expected), $"expected pixel index {i - delta} outside {expected.Length} bytes");
                sum += Math.Abs(actual[i] - expected[i - delta]);
                count++;
            }
        }
        return count == 0 ? 0 : (double)sum / count;
    }

    private static bool P1ByteEqual(byte[] a, byte[] b, int offsetA, int offsetB, int count)
    {
        for (int i = 0; i < count; i++) if (a[offsetA + i] != b[offsetB + i]) return false;
        return true;
    }

    private static BitmapSource P1RenderTextBitmap(int width, int height, params (string Text, double Size, double X, double Y)[] lines)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            var typeface = new Typeface(new FontFamily("Microsoft YaHei"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            foreach (var line in lines)
            {
                var ft = new FormattedText(line.Text, CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight,
                    typeface, line.Size, Brushes.Black, 1.0);
                dc.DrawText(ft, new Point(line.X, line.Y));
            }
        }
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static PhysicalRect P1ApproxRect(PhysicalRect r, int tolerance = 1) =>
        new PhysicalRect(r.X, r.Y, r.Width, r.Height);

    // =====================================================================
    // 1) OCR 文本格式化
    // =====================================================================
    private static void TestOcrTextFormatter()
    {
        Assert(OcrTextFormatter.FormatLine(new[] { "ZZsnap", "测试", "2026" }) == "ZZsnap测试2026", "CJK-adjacent segments must concatenate without spaces");
        Assert(OcrTextFormatter.FormatLine(new[] { "Hello", "world", "2026" }) == "Hello world 2026", "Latin/digit segments must keep exactly one ASCII space");
        Assert(OcrTextFormatter.FormatLine(new[] { "Hello", ",", "world", "!" }) == "Hello, world!", "ASCII punctuation attaches left and preserves a single space afterward");
        Assert(OcrTextFormatter.FormatLine(new[] { "中国", "。", "下一句", "（", "注", "）" }) == "中国。下一句（注）", "Full-width punctuation/opening brackets must not gain spaces around CJK");
        Assert(OcrTextFormatter.FormatLine(new[] { "(", "hello", ")" }) == "(hello)", "opening bracket must attach to following Latin and closing bracket attach to preceding Latin");
        Assert(OcrTextFormatter.FormatLine(new[] { "2026", "年", "10", "月" }) == "2026年10月", "digits adjacent to CJK must not be space-separated");
        Assert(OcrTextFormatter.FormatLine(new[] { "  Hello  ", "", "   ", "  world " }) == "Hello world", "words must be trimmed and blank words skipped");
        Assert(OcrTextFormatter.FormatLine(Array.Empty<string>()) == "" && OcrTextFormatter.FormatLine(null!) == "", "empty/null word list must return empty string");

        var lines = new List<OcrLineInfo?>
        {
            null,
            new OcrLineInfo("  第一行  ", new OcrRect(0, 0, 10, 10), Array.Empty<OcrWordInfo>()),
            new OcrLineInfo("   ", new OcrRect(0, 0, 10, 10), Array.Empty<OcrWordInfo>()),
            new OcrLineInfo("", new OcrRect(0, 0, 10, 10), Array.Empty<OcrWordInfo>()),
            new OcrLineInfo("  Second line  ", new OcrRect(0, 0, 10, 10), Array.Empty<OcrWordInfo>()),
            new OcrLineInfo("末行", new OcrRect(0, 0, 10, 10), Array.Empty<OcrWordInfo>()),
            null
        };
        string doc = OcrTextFormatter.FormatDocument(lines!);
        string expected = string.Join(Environment.NewLine, "第一行", "Second line", "末行");
        Assert(doc == expected, $"document formatting must skip blanks/nulls, trim each line and join with NewLine; got '{doc.Replace("\r", "\\r").Replace("\n", "\\n")}'");
        Assert(OcrTextFormatter.FormatDocument(Array.Empty<OcrLineInfo>()) == "", "empty document must format to empty string");
        Console.WriteLine($"  [INFO] OCR formatter: CJK/Latin punctuation rules + {lines.Count} raw lines -> {doc.Split(Environment.NewLine).Length} trimmed lines");
    }

    // =====================================================================
    // 2) 真实 Windows.Media.Ocr：缩放、取消、COM 零泄漏
    // =====================================================================
    private static void TestWindowsOcrRealScaleAndLeak()
    {
        EnsureOcrLanguagePack("zh-Hans-CN");
        var svc = new WindowsOcrService();
        var languages = svc.GetAvailableLanguages();
        Assert(languages.Count > 0, "GetAvailableLanguages must return a non-empty list");
        Assert(languages.Any(l => string.Equals(l.LanguageTag, "zh-Hans-CN", StringComparison.OrdinalIgnoreCase) || string.Equals(l.LanguageTag, "en-US", StringComparison.OrdinalIgnoreCase)),
            $"OCR languages must include zh-Hans-CN or en-US; got [{string.Join(", ", languages.Select(l => l.LanguageTag))}]");
        Assert(WindowsOcrService.LiveComRefCount == 0, $"after GetAvailableLanguages LiveComRefCount must be 0, got {WindowsOcrService.LiveComRefCount}");
        Console.WriteLine($"  [INFO] OCR languages: {string.Join(", ", languages.Select(l => l.LanguageTag))}; refCount=0");

        BitmapSource normal = P1RenderTextBitmap(1280, 560,
            ("ZZsnap 测试 2026", 74, 48, 42),
            ("Windows OCR offline 2026", 58, 48, 190),
            ("零依赖离线文字识别", 62, 48, 320));
        var result = svc.RecognizeAsync(normal, null, CancellationToken.None).GetAwaiter().GetResult();
        Assert(result.Success, $"real OCR on clear CJK+English image must succeed, error='{result.ErrorMessage}'");
        Assert(!string.IsNullOrWhiteSpace(result.Text), "real OCR must return non-empty text");
        Assert(result.Lines.Count >= 1, $"real OCR must return at least one line, got {result.Lines.Count}");
        Assert(result.Text.Contains("ZZsnap", StringComparison.OrdinalIgnoreCase) && result.Text.Contains("2026"), $"OCR text should contain ZZsnap and 2026, got '{result.Text}'");
        Assert(result.Text.Contains("测试") || result.Text.Contains("离线") || result.Text.Contains("识别"), $"OCR text should recognize some Chinese glyphs, got '{result.Text}'");
        foreach (var line in result.Lines)
        {
            Assert(line.BoundingRect.Width > 0 && line.BoundingRect.Height > 0, $"OCR line rect must have positive size, got {line.BoundingRect.Width}x{line.BoundingRect.Height}");
            Assert(line.Words is { Count: > 0 }, $"OCR line '{line.Text}' must expose at least one word rect");
            foreach (var w in line.Words!)
                Assert(w.BoundingRect.Width > 0 && w.BoundingRect.Height > 0, $"OCR word '{w.Text}' rect must have positive size, got {w.BoundingRect.Width}x{w.BoundingRect.Height}");
        }
        Assert(WindowsOcrService.LiveComRefCount == 0, $"after normal recognition LiveComRefCount must be 0, got {WindowsOcrService.LiveComRefCount}");
        Console.WriteLine($"  [INFO] normal OCR: success={result.Success} lang={result.LanguageTag} lines={result.Lines.Count} chars={result.Text.Length} elapsed={result.Elapsed.TotalMilliseconds:F1}ms text='{result.Text.Replace("\r", "").Replace("\n", " / ")}'");

        BitmapSource large = P1RenderTextBitmap(3000, 700, ("SCALE 2026", 112, 1840, 252));
        var largeResult = svc.RecognizeAsync(large, null, CancellationToken.None).GetAwaiter().GetResult();
        Assert(largeResult.Success, $"3000x700 OCR must auto-downscale and succeed, error='{largeResult.ErrorMessage}'");
        Assert(!string.IsNullOrWhiteSpace(largeResult.Text), "large-image OCR text must be non-empty");
        Assert(largeResult.Lines.Count >= 1, "large-image OCR must return at least one line");
        var scaledLine = largeResult.Lines.FirstOrDefault(l => l.BoundingRect.X > 1500 && l.BoundingRect.Width > 100);
        Assert(scaledLine is not null, $"large-image line rect must be mapped back to original coordinates near x=1840, got [{string.Join(", ", largeResult.Lines.Select(l => $"'{l.Text}'@({l.BoundingRect.X:F1},{l.BoundingRect.Y:F1},{l.BoundingRect.Width:F1}x{l.BoundingRect.Height:F1})"))}]");
        foreach (var line in largeResult.Lines)
        {
            var r = line.BoundingRect;
            Assert(r.Width > 0 && r.Height > 0 && r.X >= -1 && r.Y >= -1 && r.X + r.Width <= 3001 && r.Y + r.Height <= 701,
                $"large-image OCR rect must stay within original 3000x700 bounds, got ({r.X:F1},{r.Y:F1},{r.Width:F1}x{r.Height:F1})");
        }
        Assert(WindowsOcrService.LiveComRefCount == 0, $"after large-image recognition LiveComRefCount must be 0, got {WindowsOcrService.LiveComRefCount}");
        Console.WriteLine($"  [INFO] large OCR 3000x700 -> auto<=2600 -> back-scaled line='{scaledLine!.Text}' rect=({scaledLine.BoundingRect.X:F1},{scaledLine.BoundingRect.Y:F1},{scaledLine.BoundingRect.Width:F1}x{scaledLine.BoundingRect.Height:F1})");

        var canceled = svc.RecognizeAsync(normal, null, new CancellationToken(canceled: true)).GetAwaiter().GetResult();
        Assert(!canceled.Success, "pre-canceled token must safely fail");
        Assert(!string.IsNullOrEmpty(canceled.ErrorMessage) && canceled.ErrorMessage!.Contains("取消"), $"canceled OCR error should mention 取消, got '{canceled.ErrorMessage}'");
        Assert(WindowsOcrService.LiveComRefCount == 0, $"after canceled token LiveComRefCount must be 0, got {WindowsOcrService.LiveComRefCount}");

        var nullImage = svc.RecognizeAsync(null!, null, CancellationToken.None).GetAwaiter().GetResult();
        Assert(!nullImage.Success && !string.IsNullOrEmpty(nullImage.ErrorMessage), "null image must safely return Success=false with an error message");
        Assert(WindowsOcrService.LiveComRefCount == 0, $"after null image LiveComRefCount must be 0, got {WindowsOcrService.LiveComRefCount}");
        Console.WriteLine($"  [INFO] guards: canceled.Success={canceled.Success} ('{canceled.ErrorMessage}'); nullImage.Success={nullImage.Success} ('{nullImage.ErrorMessage}'); LiveComRefCount=0 at every stage");
    }

    // =====================================================================
    // 3) 垂直拼接：多步变步长 MAD、吸顶/吸底、Unchanged/MaxHeight/NoMatch
    // =====================================================================
    private static void TestVerticalImageStitcherCases()
    {
        const int W = 640, H = 420, PAGE_H = 3000, STRIDE = W * 4;
        byte[] page = P1MakeTexturePage(W, PAGE_H, 101);

        // ---- 多步变步长滚动 ----
        var stitcher = new VerticalImageStitcher(30000);
        int[] offsets = { 0, 180, 420, 730, 910, 1150, 1460, 1640, 1880, 2190, 2370, 2580 };
        var statuses = new List<StitchFrameStatus>();
        for (int i = 0; i < offsets.Length; i++)
        {
            var r = stitcher.AppendFrame(P1FrameFromPage(page, W, PAGE_H, offsets[i], H));
            statuses.Add(r.Status);
            if (i == 0) Assert(r.Status == StitchFrameStatus.Initialized && r.TotalHeight == H, $"first frame must be Initialized total={H}, got {r.Status}/{r.TotalHeight}");
            else Assert(r.Status == StitchFrameStatus.Appended, $"frame {i} offset={offsets[i]} must append, got {r.Status} delta={r.DeltaY} total={r.TotalHeight}");
        }
        Assert(stitcher.TotalHeight == 3000, $"multi-step stitched total height must equal 3000, got {stitcher.TotalHeight}");
        Assert(stitcher.FrameCount == offsets.Length, $"FrameCount should be {offsets.Length}, got {stitcher.FrameCount}");
        var unchanged = stitcher.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 2580, H));
        Assert(unchanged.Status == StitchFrameStatus.Unchanged, $"duplicate static frame must return Unchanged, got {unchanged.Status}");
        Assert(stitcher.TotalHeight == 3000 && stitcher.FrameCount == offsets.Length, $"Unchanged must not grow height/frameCount, got total={stitcher.TotalHeight} frames={stitcher.FrameCount}");
        BitmapSource plainFinal = stitcher.BuildFinalBitmap();
        Assert(plainFinal.PixelWidth == W && plainFinal.PixelHeight == 3000, $"final bitmap must be {W}x3000, got {plainFinal.PixelWidth}x{plainFinal.PixelHeight}");
        byte[] plainPixels = ReadBgra(plainFinal);
        double plainMad = P1MeanAbsDiff(plainPixels, page, W, 3000, 0, W, 0, 3000);
        Assert(plainMad < 1.0, $"multi-step stitched image MAD vs ground truth must be <1.0, got {plainMad:F4}");
        Assert(plainPixels.Length == page.Length, $"final pixel byte length must match page, got {plainPixels.Length} vs {page.Length}");
        Console.WriteLine($"  [INFO] plain stitch: {offsets.Length} frames, total={stitcher.TotalHeight}, MAD={plainMad:F4}, Unchanged keeps total/frames={stitcher.TotalHeight}/{stitcher.FrameCount}");

        // ---- 60px 吸顶 + 48px 吸底 + 动态右侧滚动条 ----
        const int TOP = 60, BOTTOM = 48, CONTENT_H = 2400;
        const int HS = 480;
        int viewContentRows = HS - TOP - BOTTOM; // 372
        Assert(viewContentRows == 372, "sticky test viewport content rows must be 372");
        byte[] content = P1MakeTexturePage(W, CONTENT_H, 202);
        byte[] topBar = P1MakeBarPattern(W, TOP, 0);
        byte[] bottomBar = P1MakeBarPattern(W, BOTTOM, 1);
        int[] stickyOffsets = { 0, 180, 420, 710, 890, 1130, 1420, 1600, 1840, 2028 };
        byte[][] BuildStickyFrame(int frameIndex, int offset, int thumbY, bool sameBar = true)
        {
            byte[] f = new byte[STRIDE * HS];
            // 顶栏严格固定在顶部
            for (int r = 0; r < TOP; r++) Buffer.BlockCopy(topBar, r * STRIDE, f, r * STRIDE, STRIDE);
            // 正文取页面 offset..offset+viewContentRows，并画右侧移动滚动条（位于 margin 20 内）
            for (int r = 0; r < viewContentRows; r++)
            {
                int dstRow = TOP + r;
                int srcRow = offset + r;
                Buffer.BlockCopy(content, srcRow * STRIDE, f, dstRow * STRIDE, STRIDE);
                for (int x = W - 14; x < W - 4; x++)
                {
                    int i = dstRow * STRIDE + x * 4;
                    bool isThumb = (dstRow - TOP) >= thumbY && (dstRow - TOP) < thumbY + 90;
                    f[i] = isThumb ? (byte)(240 - (frameIndex * 13) % 90) : (byte)32;
                    f[i + 1] = isThumb ? (byte)(180 + frameIndex * 7 % 50) : (byte)36;
                    f[i + 2] = isThumb ? (byte)(60 + frameIndex * 11 % 80) : (byte)44;
                    f[i + 3] = 0xFF;
                }
            }
            // 底栏严格固定在底部
            for (int r = 0; r < BOTTOM; r++) Buffer.BlockCopy(bottomBar, r * STRIDE, f, (TOP + viewContentRows + r) * STRIDE, STRIDE);
            return new[] { f };
        }
        var stickyStitcher = new VerticalImageStitcher(30000);
        for (int i = 0; i < stickyOffsets.Length; i++)
        {
            byte[] frame = BuildStickyFrame(i, stickyOffsets[i], 10 + i * 22)[0];
            var r = stickyStitcher.AppendFrame(new CapturedFramePixels(W, HS, STRIDE, frame));
            if (i == 0) Assert(r.Status == StitchFrameStatus.Initialized && r.TotalHeight == HS, $"sticky first frame expected Initialized/{HS}, got {r.Status}/{r.TotalHeight}");
            else Assert(r.Status == StitchFrameStatus.Appended, $"sticky frame {i} dy={r.DeltaY} should append, got {r.Status} matchError={r.MatchError:F3} total={r.TotalHeight} stickyTop={r.DetectedStickyTop} stickyBottom={r.DetectedStickyBottom}");
            if (i == 1)
            {
                Assert(r.DetectedStickyTop == TOP && r.DetectedStickyBottom == BOTTOM, $"second frame must detect sticky top={TOP}, bottom={BOTTOM}, got top={r.DetectedStickyTop}, bottom={r.DetectedStickyBottom}");
                Assert(stitcher.DetectedStickyTop == 0 && stitcher.DetectedStickyBottom == 0, "plain non-sticky stitcher should keep sticky props zero");
            }
        }
        Assert(stickyStitcher.TotalHeight == TOP + CONTENT_H + BOTTOM, $"sticky stitched total must equal {TOP}+{CONTENT_H}+{BOTTOM}={TOP + CONTENT_H + BOTTOM}, got {stickyStitcher.TotalHeight}");
        Assert(stickyStitcher.DetectedStickyTop == TOP && stickyStitcher.DetectedStickyBottom == BOTTOM, $"final sticky detection expected {TOP}/{BOTTOM}, got {stickyStitcher.DetectedStickyTop}/{stickyStitcher.DetectedStickyBottom}");
        BitmapSource stickyFinal = stickyStitcher.BuildFinalBitmap();
        Assert(stickyFinal.PixelWidth == W && stickyFinal.PixelHeight == TOP + CONTENT_H + BOTTOM, $"sticky final bitmap must be {W}x{TOP + CONTENT_H + BOTTOM}, got {stickyFinal.PixelWidth}x{stickyFinal.PixelHeight}");
        byte[] stickyPixels = ReadBgra(stickyFinal);
        for (int r = 0; r < TOP; r++)
            Assert(P1ByteEqual(stickyPixels, topBar, r * STRIDE, r * STRIDE, STRIDE), $"top sticky bar row {r} must appear exactly at the top of stitched output");
        for (int r = 0; r < BOTTOM; r++)
            Assert(P1ByteEqual(stickyPixels, bottomBar, (TOP + CONTENT_H + r) * STRIDE, r * STRIDE, STRIDE), $"bottom sticky bar row {r} must appear exactly once at the very bottom of stitched output");
        // 检查吸顶栏模式没有进入正文：正文区域 from x=20..W-20 与真值像素一致
        double stickyMad = P1MeanAbsDiff(stickyPixels, content, W, TOP + CONTENT_H + BOTTOM, 20, W - 20, TOP, TOP + CONTENT_H, expectedYOffset: TOP);
        Assert(stickyMad < 1.0, $"sticky stitched content MAD (excluding fixed bars and right-margin scrollbar) must be <1.0, got {stickyMad:F4}");
        // 全文（除右侧滚动条区）也必须严格等于 顶栏 + 正文 + 底栏，无叠影/重复条
        for (int r = 0; r < CONTENT_H; r++)
        {
            int dst = (TOP + r) * STRIDE;
            int src = r * STRIDE;
            Assert(P1ByteEqual(stickyPixels, content, dst, src, (W - 20) * 4), $"sticky body row {r} differs from ground truth outside scrollbar margin");
        }
        Assert(stickyPixels.Length == W * (TOP + CONTENT_H + BOTTOM) * 4, "sticky final pixel length mismatch");
        Console.WriteLine($"  [INFO] sticky stitch: {stickyOffsets.Length} frames dynamic scrollbar, detected top={stickyStitcher.DetectedStickyTop} bottom={stickyStitcher.DetectedStickyBottom}, total={stickyStitcher.TotalHeight} (bars appear once), body MAD={stickyMad:F6}");

        // ---- Unchanged 连续静止帧 ----
        var staticFrames = new VerticalImageStitcher(30000);
        var sf0 = staticFrames.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 600, H));
        Assert(sf0.Status == StitchFrameStatus.Initialized, $"static first frame expected Initialized, got {sf0.Status}");
        for (int k = 1; k <= 4; k++)
        {
            var sr = staticFrames.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 600, H));
            Assert(sr.Status == StitchFrameStatus.Unchanged && sr.DeltaY == 0, $"static repeat {k} must be Unchanged delta=0, got {sr.Status}/{sr.DeltaY}");
        }
        Assert(staticFrames.TotalHeight == H && staticFrames.FrameCount == 1 && staticFrames.IsMaxHeightReached == false, $"Unchanged must not mutate state, got total={staticFrames.TotalHeight} frames={staticFrames.FrameCount} maxReached={staticFrames.IsMaxHeightReached}");

        // ---- MaxHeight 截断及幂等终态 ----
        var capped = new VerticalImageStitcher(900);
        var c0 = capped.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 0, H));
        Assert(c0.Status == StitchFrameStatus.Initialized && c0.TotalHeight == 420, $"cap init expected Initialized/420, got {c0.Status}/{c0.TotalHeight}");
        var c1 = capped.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 180, H));
        Assert(c1.Status == StitchFrameStatus.Appended && c1.TotalHeight == 600, $"cap +180 expected Appended/600, got {c1.Status}/{c1.TotalHeight}");
        var c2 = capped.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 420, H));
        Assert(c2.Status == StitchFrameStatus.Appended && c2.TotalHeight == 840, $"cap +420 expected Appended/840, got {c2.Status}/{c2.TotalHeight}");
        var c3 = capped.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 730, H));
        Assert(c3.Status == StitchFrameStatus.MaxHeightReached && c3.TotalHeight == 900, $"cap +730 expected MaxHeightReached/900, got {c3.Status}/{c3.TotalHeight}");
        Assert(capped.IsMaxHeightReached, "capped stitcher must expose IsMaxHeightReached=true");
        int framesAtCap = capped.FrameCount;
        for (int k = 0; k < 3; k++)
        {
            var cr = capped.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 1200 + k * 180, H));
            Assert(cr.Status == StitchFrameStatus.MaxHeightReached && cr.DeltaY == 0 && cr.TotalHeight == 900 && capped.TotalHeight == 900,
                $"after MaxHeight sticky terminal must keep returning MaxHeightReached/0/900, got {cr.Status}/{cr.DeltaY}/{cr.TotalHeight}");
        }
        Assert(capped.FrameCount == framesAtCap, $"terminal MaxHeight appends must not add frames, {capped.FrameCount} vs {framesAtCap}");
        BitmapSource cappedBmp = capped.BuildFinalBitmap();
        Assert(cappedBmp.PixelWidth == W && cappedBmp.PixelHeight == 900, $"capped final bitmap must be {W}x900, got {cappedBmp.PixelWidth}x{cappedBmp.PixelHeight}");

        // ---- 完全无重叠突变帧 -> NoMatch 且不污染 ----
        byte[] otherPage = P1MakeTexturePage(W, PAGE_H, 909);
        var mismatch = new VerticalImageStitcher(30000);
        var n0 = mismatch.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 0, H));
        Assert(n0.Status == StitchFrameStatus.Initialized && mismatch.TotalHeight == 420, $"NoMatch setup expected Initialized/420, got {n0.Status}/{mismatch.TotalHeight}");
        var bad = mismatch.AppendFrame(P1FrameFromPage(otherPage, W, PAGE_H, 0, H));
        Assert(bad.Status == StitchFrameStatus.NoMatch, $"unrelated abrupt frame must return NoMatch, got {bad.Status} dy={bad.DeltaY} matchError={bad.MatchError:F3}");
        Assert(mismatch.TotalHeight == 420 && mismatch.FrameCount == 1 && !mismatch.IsMaxHeightReached, $"NoMatch must not pollute state, got total={mismatch.TotalHeight} frames={mismatch.FrameCount} max={mismatch.IsMaxHeightReached}");
        var goodAgain = mismatch.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 180, H));
        Assert(goodAgain.Status == StitchFrameStatus.Appended && mismatch.TotalHeight == 600, $"valid frame after NoMatch must append cleanly to 600, got {goodAgain.Status}/{mismatch.TotalHeight}");
        Console.WriteLine("  [INFO] Unchanged(4 repeats)->unchanged; MaxHeight(900) sticky terminal; NoMatch unrelated frame keeps total/frames=420/1 then valid +180=600");
    }

    // =====================================================================
    // 4) 滚动驱动：可控鼠标/抓帧 transport
    // =====================================================================
    private sealed class P1FakeScrollTransport : IRegionFrameCapture, IScrollWheelInjector
    {
        private readonly object _gate = new object();
        private readonly byte[] _page;
        private readonly int _width, _height, _pageHeight;
        private int _offset;
        private int _wheelCount;
        private int _cursorX, _cursorY;
        private readonly int _step;
        private readonly bool _autoAdvance;
        private readonly bool _moveToUpdatesCursor;
        public readonly List<int> WheelDeltas = new List<int>();

        public P1FakeScrollTransport(int width, int height, int pageHeight, int seed, int step = 180, bool autoAdvance = true, int cursorX = 0, int cursorY = 0, bool moveToUpdatesCursor = true)
        {
            _width = width; _height = height; _pageHeight = pageHeight; _step = step; _autoAdvance = autoAdvance;
            _cursorX = cursorX; _cursorY = cursorY; _moveToUpdatesCursor = moveToUpdatesCursor;
            _page = P1MakeTexturePage(width, pageHeight, seed);
        }

        public int WheelCount { get { lock (_gate) return _wheelCount; } }
        public int Offset { get { lock (_gate) return _offset; } }
        public void SetOffset(int offset) { lock (_gate) _offset = Math.Max(0, Math.Min(_pageHeight - _height, offset)); }
        public void ScrollManuallyBy(int delta) { lock (_gate) _offset = Math.Max(0, Math.Min(_pageHeight - _height, _offset + delta)); }

        public void MoveCursorTo(int virtualPhysX, int virtualPhysY)
        {
            lock (_gate) { if (_moveToUpdatesCursor) { _cursorX = virtualPhysX; _cursorY = virtualPhysY; } }
        }

        public void SendVerticalWheel(int wheelDelta)
        {
            lock (_gate)
            {
                _wheelCount++;
                WheelDeltas.Add(wheelDelta);
                if (_autoAdvance)
                    _offset = Math.Max(0, Math.Min(_pageHeight - _height, _offset + Math.Abs(_step)));
            }
        }

        public (int X, int Y) GetCursorPosition() { lock (_gate) return (_cursorX, _cursorY); }

        public CapturedFramePixels CaptureRegion(PhysicalRect virtualRegion)
        {
            lock (_gate)
            {
                int stride = _width * 4;
                byte[] frame = new byte[stride * _height];
                Buffer.BlockCopy(_page, _offset * stride, frame, 0, frame.Length);
                return new CapturedFramePixels(_width, _height, stride, frame);
            }
        }
    }

    private static void TestScrollCaptureDriver()
    {
        // ---- 自动滚动 -> 触底连续静止自动 Completed ----
        var bounds = new PhysicalRect(100, 100, 640, 420);
        var autoFake = new P1FakeScrollTransport(640, 420, 1300, 303); // maxOffset=880, 5 frames + bottom repeats
        var autoStates = new ConcurrentQueue<ScrollCaptureState>();
        int autoCompleted = 0, autoFaulted = 0; BitmapSource? autoBitmap = null; ScrollCaptureProgress? autoLast = null;
        using (var driver = new ScrollCaptureDriver(autoFake, autoFake))
        {
            driver.ProgressChanged += p => { autoStates.Enqueue(p.State); autoLast = p; };
            driver.Completed += (img, p) => { Interlocked.Increment(ref autoCompleted); autoBitmap = img; autoLast = p; };
            driver.Faulted += _ => { Interlocked.Increment(ref autoFaulted); };
            driver.StartAuto(bounds, new ScrollCaptureOptions { MaxHeight = 30000, MaxFrames = 40, StepDelayMs = 30, WheelNotchesPerStep = 1, ConsecutiveUnchangedThreshold = 3 });
            PumpUntil(() => Volatile.Read(ref autoCompleted) > 0, 8000, "scroll driver auto Completed");
            Assert(autoFaulted == 0, $"auto driver must not fault, faults={autoFaulted}");
            Assert(Volatile.Read(ref autoCompleted) == 1, $"Completed must fire exactly once, got {autoCompleted}");
            Assert(autoFake.WheelCount > 0 && autoFake.WheelDeltas.All(d => d == -120), $"auto must inject negative wheel -120 with WheelNotches=1, got count={autoFake.WheelCount} deltas=[{string.Join(",", autoFake.WheelDeltas)}]");
            Assert(autoBitmap is not null && autoBitmap!.PixelWidth == 640 && autoBitmap.PixelHeight == 1300, $"auto stitched bitmap should reach bottom total height 1300, got {autoBitmap?.PixelWidth}x{autoBitmap?.PixelHeight}");
            Assert(autoLast is not null && autoLast!.State == ScrollCaptureState.Completed, $"last progress must be Completed, got {autoLast?.State}");
            Assert(autoStates.Contains(ScrollCaptureState.AutoScrolling) && autoStates.Contains(ScrollCaptureState.Completed), $"progress should include AutoScrolling then Completed, got [{string.Join(",", autoStates.Distinct())}]");
            Console.WriteLine($"  [INFO] auto: wheelCount={autoFake.WheelCount} all delta=(-120), frames={autoLast!.FrameCount}, completed={autoCompleted}, final={autoBitmap!.PixelWidth}x{autoBitmap.PixelHeight}");
        }

        // ---- 光标移出选区自动 Paused，不发送滚轮 ----
        var outsideFake = new P1FakeScrollTransport(640, 420, 1600, 304, cursorX: bounds.X - 500, cursorY: bounds.Y - 500, moveToUpdatesCursor: false);
        int outsideCompleted = 0, outsideFaulted = 0; ScrollCaptureProgress? outsideLast = null;
        using (var driver = new ScrollCaptureDriver(outsideFake, outsideFake))
        {
            driver.ProgressChanged += p => outsideLast = p;
            driver.Completed += (_, _) => Interlocked.Increment(ref outsideCompleted);
            driver.Faulted += _ => Interlocked.Increment(ref outsideFaulted);
            driver.StartAuto(bounds, new ScrollCaptureOptions { MaxHeight = 30000, MaxFrames = 30, StepDelayMs = 25, WheelNotchesPerStep = 1, ConsecutiveUnchangedThreshold = 3 });
            PumpUntil(() => outsideLast?.State == ScrollCaptureState.Paused, 4000, "mouse-out auto Paused");
            Pump(120);
            Assert(outsideFake.WheelCount == 0, $"cursor outside selection must not inject any wheel, got {outsideFake.WheelCount}");
            Assert(Volatile.Read(ref outsideCompleted) == 0 && outsideFaulted == 0 && outsideLast!.State == ScrollCaptureState.Paused, $"mouse-out should stay Paused without completion/fault, state={outsideLast?.State} completed={outsideCompleted} faults={outsideFaulted}");
            Assert(outsideLast!.FrameCount == 1, $"only the initial frame should be captured before pausing, got {outsideLast.FrameCount}");
            Console.WriteLine("  [INFO] mouse-out: immediately Paused, wheelCount=0, completed=0, only initial frame captured");
        }

        // ---- SwitchToManual 不再发滚轮，但继续监测并拼接外部手动滚动 ----
        var manualFake = new P1FakeScrollTransport(640, 420, 2000, 305, autoAdvance: false);
        int manualCompleted = 0, manualFaulted = 0; ScrollCaptureProgress? manualLast = null; BitmapSource? manualBitmap = null;
        using (var driver = new ScrollCaptureDriver(manualFake, manualFake))
        {
            driver.ProgressChanged += p => manualLast = p;
            driver.Completed += (img, p) => { manualBitmap = img; manualLast = p; Interlocked.Increment(ref manualCompleted); };
            driver.Faulted += _ => Interlocked.Increment(ref manualFaulted);
            driver.StartAuto(bounds, new ScrollCaptureOptions { MaxHeight = 30000, MaxFrames = 50, StepDelayMs = 80, WheelNotchesPerStep = 1, ConsecutiveUnchangedThreshold = 3 });
            PumpUntil(() => manualLast?.State == ScrollCaptureState.AutoScrolling, 4000, "auto before SwitchToManual");
            driver.SwitchToManual();
            PumpUntil(() => manualLast?.State == ScrollCaptureState.ManualMonitoring, 3000, "ManualMonitoring state");
            int wheelsAtSwitch = manualFake.WheelCount;
            int heightAtSwitch = manualLast!.TotalHeight;
            Pump(150);
            Assert(manualFake.WheelCount == wheelsAtSwitch, $"manual monitoring must stop all wheel injection, before={wheelsAtSwitch} after={manualFake.WheelCount}");
            int framesBefore = manualLast.FrameCount;
            manualFake.SetOffset(180);
            PumpUntil(() => manualLast!.TotalHeight >= heightAtSwitch + 180, 3000, "manual scroll frame stitched");
            Assert(manualFake.WheelCount == wheelsAtSwitch, $"manual capture must not inject wheel, before={wheelsAtSwitch} after={manualFake.WheelCount}");
            Assert(manualLast.State == ScrollCaptureState.ManualMonitoring, $"manual state should remain ManualMonitoring while externally advancing, got {manualLast.State}");
            driver.CompleteNow();
            PumpUntil(() => Volatile.Read(ref manualCompleted) > 0, 3000, "manual CompleteNow");
            Assert(manualCompleted == 1 && manualFaulted == 0 && manualBitmap is not null && manualBitmap!.PixelHeight >= heightAtSwitch + 180,
                $"manual completion expected once with stitched height>={heightAtSwitch + 180}, got completed={manualCompleted} faults={manualFaulted} height={manualBitmap?.PixelHeight}");
            Console.WriteLine($"  [INFO] manual: wheelCount locked at {wheelsAtSwitch}; external +180 stitched {heightAtSwitch}->{manualLast!.TotalHeight} (frames {framesBefore}->{manualLast.FrameCount}); CompleteNow final={manualBitmap!.PixelWidth}x{manualBitmap.PixelHeight}");
        }

        // ---- Cancel / Dispose 幂等清理，无 Completed、无异常 ----
        var cancelFake = new P1FakeScrollTransport(640, 420, 4000, 306);
        int cancelCompleted = 0, cancelFaulted = 0; ScrollCaptureState? cancelState = null;
        var cancelDriver = new ScrollCaptureDriver(cancelFake, cancelFake);
        try
        {
            cancelDriver.ProgressChanged += p => cancelState = p.State;
            cancelDriver.Completed += (_, _) => Interlocked.Increment(ref cancelCompleted);
            cancelDriver.Faulted += _ => Interlocked.Increment(ref cancelFaulted);
            cancelDriver.StartAuto(bounds, new ScrollCaptureOptions { MaxHeight = 30000, MaxFrames = 60, StepDelayMs = 30, WheelNotchesPerStep = 1, ConsecutiveUnchangedThreshold = 3 });
            PumpUntil(() => cancelState == ScrollCaptureState.AutoScrolling, 3000, "auto started before Cancel");
            cancelDriver.Cancel();
            PumpUntil(() => cancelState == ScrollCaptureState.Cancelled, 3000, "Cancelled state");
            Pump(150);
            Assert(cancelCompleted == 0 && cancelFaulted == 0, $"Cancel must not raise Completed/Faulted, got completed={cancelCompleted} faults={cancelFaulted}");
            cancelDriver.Cancel();
            cancelDriver.Pause();
            cancelDriver.Dispose();
            cancelDriver.Dispose();
            Assert(cancelFaulted == 0 && cancelCompleted == 0, $"Cancel/Dispose must be idempotent and silent, completed={cancelCompleted} faults={cancelFaulted}");
            Console.WriteLine($"  [INFO] cancel: state={cancelState}, completed=0 faults=0; double Cancel/Dispose idempotent, no exception");
        }
        finally
        {
            try { cancelDriver.Dispose(); } catch { }
        }
    }

    // =====================================================================
    // 5) P1 设置：旧 JSON 回退、往返、Normalize clamp、SettingsWindow 回写
    // =====================================================================
    private static void TestAppSettingsP1Persistence()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ZZsnap_P1_Settings_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        WpfWindow? win = null;
        try
        {
            string path = Path.Combine(tempDir, "settings.json");
            const string legacyJson = "{\n  \"DefaultSaveFormat\": \"Jpeg\",\n  \"ColorCopyFormat\": \"Rgb\",\n  \"CaptureHotkeyModifiers\": 3,\n  \"CaptureHotkeyVirtualKey\": 65,\n  \"PinHotkeyModifiers\": 3,\n  \"PinHotkeyVirtualKey\": 80,\n  \"DefaultSaveDirectory\": \"C:/ZZsnapLegacy\",\n  \"ThemeMode\": \"Light\"\n}";
            File.WriteAllText(path, legacyJson, new UTF8Encoding(false));
            var svc = new SettingsService(path);
            AppSettings legacy = svc.Load();
            Assert(legacy.DefaultSaveFormat == SaveImageFormat.Jpeg && legacy.ColorCopyFormat == ColorCopyFormat.Rgb, "legacy JSON old enum values must load intact");
            Assert(legacy.ThemeMode == AppThemeMode.Light && (legacy.CaptureHotkeyModifiers & HotkeyModifiers.Control) != 0, "legacy JSON old theme/hotkeys must load intact");
            Assert(legacy.OcrLanguageTag == "auto", $"legacy JSON missing OcrLanguageTag must default to auto, got '{legacy.OcrLanguageTag}'");
            Assert(legacy.ScrollCaptureMaxHeight == 30000, $"legacy JSON missing ScrollCaptureMaxHeight must default 30000, got {legacy.ScrollCaptureMaxHeight}");
            Assert(legacy.ScrollCaptureStepDelayMs == 240, $"legacy JSON missing ScrollCaptureStepDelayMs must default 240, got {legacy.ScrollCaptureStepDelayMs}");
            Console.WriteLine($"  [INFO] legacy JSON: P1 fields fallback auto/{legacy.ScrollCaptureMaxHeight}/{legacy.ScrollCaptureStepDelayMs}; old values preserved");

            legacy.OcrLanguageTag = "en-US";
            legacy.ScrollCaptureMaxHeight = 42000;
            legacy.ScrollCaptureStepDelayMs = 320;
            svc.Save(legacy);
            AppSettings roundtrip = new SettingsService(path).Load();
            Assert(roundtrip.OcrLanguageTag == "en-US" && roundtrip.ScrollCaptureMaxHeight == 42000 && roundtrip.ScrollCaptureStepDelayMs == 320,
                $"custom P1 settings must round-trip, got {roundtrip.OcrLanguageTag}/{roundtrip.ScrollCaptureMaxHeight}/{roundtrip.ScrollCaptureStepDelayMs}");
            Assert(roundtrip.DefaultSaveFormat == SaveImageFormat.Jpeg && roundtrip.ThemeMode == AppThemeMode.Light, "round-trip must keep old values");

            // 直接经属性写入越界值应即时 clamp
            var propClamp = new AppSettings { ScrollCaptureMaxHeight = 999999, ScrollCaptureStepDelayMs = 99999 };
            Assert(propClamp.ScrollCaptureMaxHeight == 60000 && propClamp.ScrollCaptureStepDelayMs == 1000, $"property setters must clamp high values to 60000/1000, got {propClamp.ScrollCaptureMaxHeight}/{propClamp.ScrollCaptureStepDelayMs}");
            propClamp.ScrollCaptureMaxHeight = 1; propClamp.ScrollCaptureStepDelayMs = -10;
            Assert(propClamp.ScrollCaptureMaxHeight == 2000 && propClamp.ScrollCaptureStepDelayMs == 80, $"property setters must clamp low values to 2000/80, got {propClamp.ScrollCaptureMaxHeight}/{propClamp.ScrollCaptureStepDelayMs}");

            // 反射塞入未规范化原始字段，调用 Normalize() 必须 clamp
            var raw = new AppSettings();
            var fMax = typeof(AppSettings).GetField("_scrollCaptureMaxHeight", P1PrivateInstance);
            var fDelay = typeof(AppSettings).GetField("_scrollCaptureStepDelayMs", P1PrivateInstance);
            Assert(fMax is not null && fDelay is not null, "AppSettings must retain private raw fields _scrollCaptureMaxHeight/_scrollCaptureStepDelayMs for Normalize()");
            fMax!.SetValue(raw, 999999); fDelay!.SetValue(raw, -5); raw.OcrLanguageTag = "   ";
            raw.Normalize();
            Assert(raw.ScrollCaptureMaxHeight == 60000 && raw.ScrollCaptureStepDelayMs == 80 && raw.OcrLanguageTag == "auto", $"Normalize high/low expected 60000/80/auto, got {raw.ScrollCaptureMaxHeight}/{raw.ScrollCaptureStepDelayMs}/{raw.OcrLanguageTag}");
            fMax.SetValue(raw, 100); fDelay.SetValue(raw, 5000);
            raw.Normalize();
            Assert(raw.ScrollCaptureMaxHeight == 2000 && raw.ScrollCaptureStepDelayMs == 1000, $"Normalize low/high expected 2000/1000, got {raw.ScrollCaptureMaxHeight}/{raw.ScrollCaptureStepDelayMs}");

            // 越界 JSON Load 也应该安全 clamp
            string outOfRangePath = Path.Combine(tempDir, "out_of_range.json");
            File.WriteAllText(outOfRangePath, "{\"OcrLanguageTag\":\"  \",\"ScrollCaptureMaxHeight\":999999,\"ScrollCaptureStepDelayMs\":-100}", new UTF8Encoding(false));
            AppSettings clampedLoad = new SettingsService(outOfRangePath).Load();
            Assert(clampedLoad.OcrLanguageTag == "auto" && clampedLoad.ScrollCaptureMaxHeight == 60000 && clampedLoad.ScrollCaptureStepDelayMs == 80,
                $"out-of-range JSON must be clamped to auto/60000/80, got {clampedLoad.OcrLanguageTag}/{clampedLoad.ScrollCaptureMaxHeight}/{clampedLoad.ScrollCaptureStepDelayMs}");

            // SettingsWindow 在 STA 下回写 3 个 P1 字段，不丢失任何既有字段
            var settingsForWindow = new AppSettings
            {
                ThemeMode = AppThemeMode.Light,
                DefaultSaveFormat = SaveImageFormat.Bmp,
                OcrLanguageTag = "auto",
                ScrollCaptureMaxHeight = 30000,
                ScrollCaptureStepDelayMs = 240
            };
            var languages = new[] { new OcrLanguageOption("zh-Hans-CN", "简体中文"), new OcrLanguageOption("en-US", "English (United States)") };
            var settingsWin = new SettingsWindow(settingsForWindow, languages);
            win = settingsWin;
            settingsWin.Show();
            PumpUntil(() => settingsWin.IsLoaded && settingsWin.IsVisible, 5000, "SettingsWindow loaded");
            Pump(250);
            Assert(settingsWin.ThemeModeComboBox is not null && settingsWin.OcrLanguageComboBox is not null && settingsWin.ScrollMaxHeightComboBox is not null && settingsWin.ScrollStepDelayComboBox is not null,
                "SettingsWindow must expose ThemeMode/OcrLanguage/ScrollMaxHeight/ScrollStepDelay controls");
            int themeIndex = settingsWin.ThemeModeComboBox!.Items.OfType<ComboBoxItem>().ToList().FindIndex(i => string.Equals(i.Tag as string, "Dark", StringComparison.OrdinalIgnoreCase));
            Assert(themeIndex >= 0, "ThemeModeComboBox should contain Dark item");
            settingsWin.ThemeModeComboBox.SelectedIndex = themeIndex;
            var enItem = settingsWin.OcrLanguageComboBox!.Items.OfType<ComboBoxItem>().FirstOrDefault(i => string.Equals(i.Tag as string, "en-US", StringComparison.OrdinalIgnoreCase));
            Assert(enItem is not null, "OcrLanguageComboBox should expose en-US item from supplied language list");
            settingsWin.OcrLanguageComboBox.SelectedItem = enItem;
            settingsWin.ScrollMaxHeightComboBox!.SelectedIndex = -1;
            settingsWin.ScrollMaxHeightComboBox.Text = "42000 px";
            settingsWin.ScrollStepDelayComboBox!.SelectedIndex = -1;
            settingsWin.ScrollStepDelayComboBox.Text = "320 ms";
            ClickButtonViaAutomation(settingsWin.SaveButton);
            Pump(320);
            AppSettings? updated = settingsWin.UpdatedSettings;
            Assert(updated is not null, "SettingsWindow must write UpdatedSettings after Save");
            Assert(updated!.OcrLanguageTag == "en-US", $"SettingsWindow must persist OCR language en-US, got '{updated.OcrLanguageTag}'");
            Assert(updated.ScrollCaptureMaxHeight == 42000, $"SettingsWindow must persist ScrollCaptureMaxHeight=42000, got {updated.ScrollCaptureMaxHeight}");
            Assert(updated.ScrollCaptureStepDelayMs == 320, $"SettingsWindow must persist ScrollCaptureStepDelayMs=320, got {updated.ScrollCaptureStepDelayMs}");
            Assert(updated.ThemeMode == AppThemeMode.Dark && updated.DefaultSaveFormat == SaveImageFormat.Bmp, $"SettingsWindow must keep untouched ThemeMode/DefaultSaveFormat, got {updated.ThemeMode}/{updated.DefaultSaveFormat}");
            Console.WriteLine($"  [INFO] SettingsWindow save: OCR={updated.OcrLanguageTag}, max={updated.ScrollCaptureMaxHeight}, delay={updated.ScrollCaptureStepDelayMs}, theme={updated.ThemeMode}; existing fields preserved");
            try { settingsWin.Close(); } catch { }
            win = null;
        }
        finally
        {
            try { win?.Close(); } catch { }
            try { Pump(80); } catch { }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =====================================================================
    // 6) 截图浮层 P1 按钮/菜单与结果 + Pin 二次编辑隐藏滚动长截图
    // =====================================================================
    private static List<string> P1MenuLabels(WpfContextMenu menu)
    {
        var labels = new List<string>();
        foreach (object item in menu.Items)
        {
            if (item is WpfMenuItem mi && mi.Header is string s) labels.Add(s);
        }
        return labels;
    }

    private static void TestCaptureOverlayP1ActionsSta()
    {
        CapturedDesktop desktop = CreateUiDesktop();
        var settings = new AppSettings { ThemeMode = AppThemeMode.Dark };
        IImageExportService export = new ImageExportService();
        CaptureOverlayWindow? overlay = null, scrollOverlay = null, pinEditOverlay = null;
        try
        {
            // ---- 普通截图模式 ----
            overlay = ShowOverlay(desktop, settings, export);
            Assert(overlay.OcrButton is not null && overlay.OcrButton!.Visibility == Visibility.Visible, "normal overlay OcrButton must exist and be Visible");
            Assert(overlay.ScrollCaptureButton is not null && overlay.ScrollCaptureButton!.Visibility == Visibility.Visible, "normal overlay ScrollCaptureButton must exist and be Visible");
            CanvasDrag(overlay, 40, 40, 1640, 990, steps: 14);
            Pump(180);
            Assert(GetField<object>(overlay!, "_state").ToString() == "Selected", "normal overlay drag must enter Selected state");
            Assert(overlay.OcrButton!.IsVisible, "normal overlay OcrButton must be actually visible after selection toolbar shows");
            Assert(overlay.ScrollCaptureButton!.IsVisible, "normal overlay ScrollCaptureButton must be actually visible after selection toolbar shows");
            WpfContextMenu? menu = RightClickSelection(overlay, 800, 500);
            Assert(menu is not null && menu.IsOpen, "normal overlay right-click inside selection must open menu");
            var labels = P1MenuLabels(menu!);
            Assert(labels.Contains("识别文字") && labels.Contains("滚动长截图"), $"normal context menu must contain 识别文字 and 滚动长截图, got [{string.Join(", ", labels)}]");
            var ocrItem = menu!.Items.OfType<WpfMenuItem>().First(m => m.Header as string == "识别文字");
            var scrollItem = menu.Items.OfType<WpfMenuItem>().First(m => m.Header as string == "滚动长截图");
            Assert(ocrItem.Visibility == Visibility.Visible == (true) || ocrItem.Visibility != Visibility.Collapsed, "识别文字 menu item must not be collapsed in normal mode");
            Assert(scrollItem.Visibility != Visibility.Collapsed, "滚动长截图 menu item must not be collapsed in normal mode");
            CloseContextMenuSafely(overlay);
            PhysicalRect selection = GetField<PhysicalRect>(overlay, "_selection");
            PhysicalRect expectedOcrBounds = GetField<CapturedDesktop>(overlay, "_desktop").ImageToVirtualRect(selection);
            overlay.RequestOcr();
            PumpUntil(() => overlay.Result.Action == CaptureResultAction.OcrRequested, 3000, "overlay RequestOcr Result");
            Pump(120);
            Assert(overlay.Result!.Action == CaptureResultAction.OcrRequested, $"RequestOcr must produce OcrRequested, got {overlay.Result.Action}");
            Assert(overlay.Result.FinalImage is not null && overlay.Result.FinalImage.PixelWidth == selection.Width && overlay.Result.FinalImage.PixelHeight == selection.Height,
                $"RequestOcr FinalImage must be non-null selection size {selection.Width}x{selection.Height}, got {overlay.Result.FinalImage?.PixelWidth}x{overlay.Result.FinalImage?.PixelHeight}");
            Assert(overlay.Result.VirtualPhysicalBounds == expectedOcrBounds, $"RequestOcr virtual bounds expected {expectedOcrBounds}, got {overlay.Result.VirtualPhysicalBounds}");
            Console.WriteLine($"  [INFO] normal RequestOcr: Action={overlay.Result.Action}, FinalImage={overlay.Result.FinalImage!.PixelWidth}x{overlay.Result.FinalImage.PixelHeight}, bounds={overlay.Result.VirtualPhysicalBounds}; toolbar Ocr/Scroll both visible; menu labels=[{string.Join(", ", labels)}]");
            CloseOverlaySafe(overlay); overlay = null;

            scrollOverlay = ShowOverlay(desktop, settings, export);
            CanvasDrag(scrollOverlay, 40, 40, 1640, 990, steps: 14);
            Pump(180);
            Assert(GetField<object>(scrollOverlay, "_state").ToString() == "Selected", "scroll overlay drag must enter Selected");
            PhysicalRect scrollSelection = GetField<PhysicalRect>(scrollOverlay, "_selection");
            PhysicalRect expectedScrollBounds = GetField<CapturedDesktop>(scrollOverlay, "_desktop").ImageToVirtualRect(scrollSelection);
            scrollOverlay.RequestScrollCapture();
            PumpUntil(() => scrollOverlay.Result.Action == CaptureResultAction.ScrollCaptureRequested, 3000, "overlay RequestScrollCapture Result");
            Pump(120);
            Assert(scrollOverlay.Result!.Action == CaptureResultAction.ScrollCaptureRequested, $"RequestScrollCapture must produce ScrollCaptureRequested, got {scrollOverlay.Result.Action}");
            Assert(scrollOverlay.Result.FinalImage is null, "RequestScrollCapture should not eagerly capture FinalImage");
            Assert(scrollOverlay.Result.VirtualPhysicalBounds == expectedScrollBounds, $"RequestScrollCapture VirtualPhysicalBounds expected {expectedScrollBounds}, got {scrollOverlay.Result.VirtualPhysicalBounds}");
            Assert(expectedScrollBounds.Width > 1500 && expectedScrollBounds.Height > 900, $"scroll capture selection bounds should be substantial accurate selection, got {expectedScrollBounds}");
            Console.WriteLine($"  [INFO] normal RequestScrollCapture: Action={scrollOverlay.Result.Action}, VirtualPhysicalBounds={scrollOverlay.Result.VirtualPhysicalBounds} == selection mapping");
            CloseOverlaySafe(scrollOverlay); scrollOverlay = null;

            // ---- Pin 二次编辑模式：藏长截图、留 OCR ----
            const int PW = 360, PH = 240;
            byte[] pinBasePx = new byte[PW * PH * 4];
            for (int y = 0; y < PH; y++)
                for (int x = 0; x < PW; x++)
                {
                    int i = (y * PW + x) * 4;
                    pinBasePx[i] = (byte)(60 + (x / 9) % 40);
                    pinBasePx[i + 1] = (byte)(50 + (y / 7) % 40);
                    pinBasePx[i + 2] = (byte)(55 + ((x + y) / 13) % 30);
                    pinBasePx[i + 3] = 255;
                }
            BitmapSource cleanBase = P1MakeBitmapFromBgra(pinBasePx, PW, PH);
            var pinBounds = new PhysicalRect(60, 60, PW, PH);
            var virtualBounds = new PhysicalRect(0, 0, 1280, 800);
            var monitors = new[] { new MonitorInfo("PIN_EDIT_P1", virtualBounds, 1.0, 1.0, true) };
            CapturedDesktop editDesktop = AnnotationRenderer.CreateSyntheticPinEditDesktop(cleanBase, virtualBounds, pinBounds, monitors);
            pinEditOverlay = CaptureOverlayWindow.CreateForPinEdit(editDesktop, pinBounds, cleanBase, Array.Empty<AnnotationItem>(), new ScreenCaptureService(), new WindowDetectorService(), export, settings);
            ShowAndPump(pinEditOverlay);
            Assert(GetField<PhysicalRect?>(pinEditOverlay, "_pinEditBounds") == pinBounds, "CreateForPinEdit must carry _pinEditBounds (IsPinEditMode)");
            Assert(pinEditOverlay.ScrollCaptureButton is not null && pinEditOverlay.ScrollCaptureButton!.Visibility == Visibility.Collapsed, $"PinEdit ScrollCaptureButton must be Collapsed, got {pinEditOverlay.ScrollCaptureButton?.Visibility}");
            Assert(pinEditOverlay.OcrButton is not null && pinEditOverlay.OcrButton!.Visibility == Visibility.Visible, $"PinEdit OcrButton must stay Visible, got {pinEditOverlay.OcrButton?.Visibility}");
            WpfContextMenu? pinMenu = RightClickSelection(pinEditOverlay, 180, 120);
            Assert(pinMenu is not null && pinMenu.IsOpen, "PinEdit right-click must open context menu");
            var pinLabels = P1MenuLabels(pinMenu!);
            Assert(pinLabels.Contains("识别文字") && !pinLabels.Contains("滚动长截图"), $"PinEdit menu must contain 识别文字 and exclude 滚动长截图, got [{string.Join(", ", pinLabels)}]");
            var pinScrollItem = pinMenu!.Items.OfType<WpfMenuItem>().FirstOrDefault(m => m.Header as string == "滚动长截图");
            Assert(pinScrollItem is null || pinScrollItem.Visibility != Visibility.Visible, "PinEdit 滚动长截图 item must be absent or hidden");
            CloseContextMenuSafely(pinEditOverlay);
            pinEditOverlay.RequestScrollCapture();
            Pump(120);
            Assert(pinEditOverlay.Result.Action == CaptureResultAction.Cancelled && pinEditOverlay.Result.FinalImage is null, $"PinEdit RequestScrollCapture must be ignored; default Cancelled result must remain without FinalImage, got {pinEditOverlay.Result.Action}/{pinEditOverlay.Result.FinalImage is not null}");
            Assert(GetField<bool>(pinEditOverlay, "_finalized") == false, "PinEdit RequestScrollCapture must be ignored and not mark finalized");
            Assert(GetField<object>(pinEditOverlay, "_closed") is not true, "PinEdit RequestScrollCapture must keep overlay open");
            PhysicalRect previewSelection = GetField<PhysicalRect>(pinEditOverlay, "_selection");
            pinEditOverlay.RequestOcr();
            PumpUntil(() => pinEditOverlay.Result.Action == CaptureResultAction.OcrRequested, 3000, "PinEdit RequestOcr Result");
            Assert(pinEditOverlay.Result!.Action == CaptureResultAction.OcrRequested && pinEditOverlay.Result.FinalImage is { PixelWidth: > 0, PixelHeight: > 0 },
                "PinEdit RequestOcr should still produce OcrRequested with non-empty image");
            Console.WriteLine($"  [INFO] PinEdit: ScrollCaptureButton=Collapsed, OcrButton=Visible, menu has 识别文字 but not 滚动长截图; RequestScrollCapture ignored; RequestOcr -> {pinEditOverlay.Result.Action} {pinEditOverlay.Result.FinalImage!.PixelWidth}x{pinEditOverlay.Result.FinalImage.PixelHeight}");
            CloseOverlaySafe(pinEditOverlay); pinEditOverlay = null;
        }
        finally
        {
            CaptureOverlayWindow.TestMousePositionResolver = null; CaptureOverlayWindow.TestModifiersResolver = null;
            CloseOverlaySafe(overlay); CloseOverlaySafe(scrollOverlay); CloseOverlaySafe(pinEditOverlay);
        }
    }

    // =====================================================================
    // 7) OCR 结果窗：真实识别、主题、切语言、复制、导出、COM 零泄漏
    // =====================================================================
    private static OcrRecognitionResult P1WaitOcrWindowTask(OcrResultWindow win, Task task, int timeoutMs, string what)
    {
        PumpUntil(() => task.IsCompleted, timeoutMs, what);
        task.GetAwaiter().GetResult();
        Pump(120);
        return win.LastResult ?? throw new Exception($"{what}: LastResult is null");
    }

    private static void TestOcrResultWindowSta()
    {
        EnsureOcrLanguagePack("en-US");
        using var clipboardScope = new ClipboardScope();
        BitmapSource source = P1RenderTextBitmap(1040, 380,
            ("ZZsnap OCR 2026", 64, 42, 46),
            ("离线文字识别测试", 62, 42, 170));
        OcrResultWindow? win = null;
        string tmpDir = Path.Combine(Path.GetTempPath(), "ZZsnap_P1_Ocr_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string tmpPath = Path.Combine(tmpDir, "ocr_result.txt");
        try
        {
            var svc = new WindowsOcrService();
            var export = new ImageExportService();
            win = new OcrResultWindow(source, svc, export, initialLanguageTag: "auto", isDarkTheme: true);
            win.Show();
            PumpUntil(() => win.IsLoaded && win.IsVisible, 5000, "OcrResultWindow loaded");
            Task firstTask = win.RecognitionTask;
            var first = P1WaitOcrWindowTask(win, firstTask, 15000, "initial real OCR result");
            Assert(first.Success, $"OcrResultWindow real OCR must succeed, error='{first.ErrorMessage}'");
            Assert(!string.IsNullOrWhiteSpace(win.CurrentRecognizedText), "CurrentRecognizedText must be non-empty after real OCR");
            Assert(win.CurrentRecognizedText.Length >= 4 && win.CurrentRecognizedText.Contains("2026"), $"recognized text should contain 2026, got '{win.CurrentRecognizedText}'");
            Assert(WindowsOcrService.LiveComRefCount == 0, $"after OCR result ready LiveComRefCount must be 0, got {WindowsOcrService.LiveComRefCount}");

            // Dark -> Light -> Dark 主题颜色必须实际切换
            Assert(win.IsDarkTheme, "initial OcrResultWindow should be dark");
            SolidColorBrush darkBg = (SolidColorBrush)win.Resources["WindowBackgroundBrush"];
            SolidColorBrush darkSurface = (SolidColorBrush)win.Resources["SurfaceBrush"];
            Assert(darkBg.Color == ThemePalette.Get(true).WindowBackdrop, $"dark WindowBackgroundBrush should match ThemePalette.Get(true).WindowBackdrop {ThemePalette.Get(true).WindowBackdrop}, got {darkBg.Color}");
            Assert(darkSurface.Color == ThemePalette.Get(true).SurfacePrimary, $"dark SurfaceBrush should match ThemePalette.Get(true).SurfacePrimary {ThemePalette.Get(true).SurfacePrimary}, got {darkSurface.Color}");
            Color darkBgValue = darkBg.Color;
            Color darkSurfaceValue = darkSurface.Color;
            win.ApplyTheme(false);
            Pump(120);
            Assert(!win.IsDarkTheme, "ApplyTheme(false) must set IsDarkTheme=false");
            SolidColorBrush lightBg = (SolidColorBrush)win.Resources["WindowBackgroundBrush"];
            SolidColorBrush lightSurface = (SolidColorBrush)win.Resources["SurfaceBrush"];
            Assert(lightBg.Color == ThemePalette.Get(false).WindowBackdrop, $"light WindowBackgroundBrush should match ThemePalette.Get(false).WindowBackdrop {ThemePalette.Get(false).WindowBackdrop}, got {lightBg.Color}");
            Assert(lightSurface.Color == ThemePalette.Get(false).SurfacePrimary, $"light SurfaceBrush should match ThemePalette.Get(false).SurfacePrimary {ThemePalette.Get(false).SurfacePrimary}, got {lightSurface.Color}");
            Assert(lightBg.Color != darkBgValue && lightSurface.Color != darkSurfaceValue, "theme brushes must change between Dark and Light");
            win.ApplyTheme(true);
            Pump(120);
            SolidColorBrush backBg = (SolidColorBrush)win.Resources["WindowBackgroundBrush"];
            Assert(win.IsDarkTheme && backBg.Color == darkBgValue, "ApplyTheme(true) must restore dark theme brushes");
            Console.WriteLine($"  [INFO] OCR result initial: '{win.CurrentRecognizedText.Replace("\r", "").Replace("\n", " / ")}'; theme Dark/Light brushes changed and restored");

            // 切换语言 en-US 成功重跑真实识别
            Task switchTask = win.SwitchLanguageAsync("en-US");
            var switched = P1WaitOcrWindowTask(win, switchTask, 15000, "SwitchLanguageAsync en-US");
            Assert(switched.Success && !string.IsNullOrWhiteSpace(win.CurrentRecognizedText), $"SwitchLanguageAsync en-US must rerun successfully with non-empty text, error='{switched.ErrorMessage}'");
            Assert(!ReferenceEquals(switched, first) && !ReferenceEquals(switchTask, firstTask), "language switch must replace the recognition task/result");
            Assert(switched.LanguageTag == "en-US" || switched.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase), $"switched result language tag should be en-US/English, got '{switched.LanguageTag}'");
            Assert(win.CurrentRecognizedText.Contains("2026") || win.CurrentRecognizedText.Contains("ZZsnap", StringComparison.OrdinalIgnoreCase), $"en-US recognition should still capture Latin text, got '{win.CurrentRecognizedText}'");
            Assert(WindowsOcrService.LiveComRefCount == 0, $"after language switch LiveComRefCount must be 0, got {WindowsOcrService.LiveComRefCount}");

            // 复制与 UTF-8 无 BOM 导出与界面文字一致
            System.Windows.Clipboard.SetText("ZZsnap_P1_sentinel_before_copy");
            win.CopyAllText();
            Pump(100);
            string clip = System.Windows.Clipboard.GetText();
            Assert(clip == win.CurrentRecognizedText, $"clipboard text must equal CurrentRecognizedText; clip='{clip}' current='{win.CurrentRecognizedText}'");
            bool exported = win.ExportTextToFile(tmpPath);
            Assert(exported && File.Exists(tmpPath), $"ExportTextToFile must return true and create file at {tmpPath}");
            byte[] fileBytes = File.ReadAllBytes(tmpPath);
            Assert(!(fileBytes.Length >= 3 && fileBytes[0] == 0xEF && fileBytes[1] == 0xBB && fileBytes[2] == 0xBF), "exported text file must be UTF-8 without BOM");
            string fileText = Encoding.UTF8.GetString(fileBytes);
            Assert(fileText == win.CurrentRecognizedText && fileText == clip, "exported UTF-8 file, clipboard and CurrentRecognizedText must be identical");
            Assert(fileBytes.Length > 0, "exported text file must not be empty");

            // 关闭后后台识别任务与 COM 对象全部释放
            win.Close();
            PumpUntil(() => WindowsOcrService.LiveComRefCount == 0, 5000, "OcrResultWindow COM refs released");
            Pump(120);
            Assert(WindowsOcrService.LiveComRefCount == 0, $"after closing OcrResultWindow LiveComRefCount must be 0, got {WindowsOcrService.LiveComRefCount}");
            Console.WriteLine($"  [INFO] switch en-US: lang={switched.LanguageTag} chars={win.CurrentRecognizedText.Length}; clipboard==export UTF-8(no BOM) {fileBytes.Length} bytes; closed -> LiveComRefCount=0");
            win = null;
        }
        finally
        {
            if (win is not null)
            {
                try { win.Close(); } catch { }
                try { Pump(150); } catch { }
            }
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // =====================================================================
    // 8) ScrollCaptureWindow 端到端 + PinWindow OCR 回调/旋转/资源释放
    // =====================================================================
    private static uint P1GetAffinity(IntPtr hwnd, string what)
    {
        Assert(hwnd != IntPtr.Zero, $"{what}: hwnd must be valid");
        if (!GetWindowDisplayAffinity(hwnd, out uint affinity))
            throw new Exception($"{what}: GetWindowDisplayAffinity failed, Win32Error={Marshal.GetLastWin32Error()}");
        return affinity;
    }

    private static ScrollCaptureOutput P1RunScrollActionWindow(ScrollCaptureOutputAction action, out ScrollCaptureWindow winRef)
    {
        var bounds = new PhysicalRect(100, 100, 640, 420);
        var fake = new P1FakeScrollTransport(640, 420, 1100, 501 + (int)action);
        var driver = new ScrollCaptureDriver(fake, fake);
        var options = new ScrollCaptureOptions { MaxHeight = 30000, MaxFrames = 30, StepDelayMs = 45, WheelNotchesPerStep = 1, ConsecutiveUnchangedThreshold = 3 };
        var win = new ScrollCaptureWindow(bounds, driver, options, isDarkTheme: true, autoStart: true);
        winRef = win;
        var outputs = new ConcurrentQueue<ScrollCaptureOutput>();
        win.Finished += o => outputs.Enqueue(o);
        win.Show();
        try
        {
            PumpUntil(() => win.IsLoaded && win.IsVisible && win.LastProgress is not null, 5000, $"ScrollCaptureWindow[{action}] loaded/progress");
            if (!win.IsCaptureFinished)
            {
                win.TriggerCompleteCapture();
                PumpUntil(() => win.IsCaptureFinished && win.FinalImage is not null, 3000, $"ScrollCaptureWindow[{action}] completed");
            }
            Assert(win.FinalImage is not null, $"ScrollCaptureWindow[{action}] FinalImage must exist before selecting action");
            int expectedH = win.FinalImage!.PixelHeight, expectedW = win.FinalImage.PixelWidth;
            win.TriggerOutputAction(action);
            PumpUntil(() => outputs.Count >= 1 && !win.IsVisible, 2500, $"ScrollCaptureWindow[{action}] Finished and closed");
            Pump(120);
            Assert(outputs.Count == 1, $"action {action} must raise Finished exactly once, got {outputs.Count}");
            Assert(outputs.TryDequeue(out ScrollCaptureOutput? output) && output is not null, $"action {action} output payload missing");
            Assert(output!.Action == action, $"output action expected {action}, got {output.Action}");
            Assert(output.Image is not null && output.Image.PixelWidth == expectedW && output.Image.PixelHeight == expectedH, $"output image dims expected {expectedW}x{expectedH}, got {output.Image?.PixelWidth}x{output.Image?.PixelHeight}");
            Assert(output.CaptureBounds == bounds, $"output capture bounds expected {bounds}, got {output.CaptureBounds}");
            // 关闭后重复触发输出/取消均不得再次 Finished 或抛异常
            try { win.TriggerOutputAction(ScrollCaptureOutputAction.Save); win.TriggerOutputAction(ScrollCaptureOutputAction.Pin); win.TriggerCancel(); win.TriggerCompleteCapture(); win.TriggerPauseOrResume(); } catch (Exception ex) { throw new Exception($"post-close triggers for {action} threw: {ex.Message}"); }
            Pump(100);
            Assert(outputs.IsEmpty, $"after close extra triggers must not raise Finished again, got {outputs.Count} extra");
            return output;
        }
        finally
        {
            try { if (win.IsLoaded) win.Close(); } catch { }
            try { driver.Dispose(); } catch { }
            try { Pump(80); } catch { }
        }
    }

    private static void TestScrollWindowAndPinOcrSta()
    {
        EnsureOcrLanguagePack();
        EnsureWdaSupported();
        ScrollCaptureWindow? primary = null;
        var extraWindows = new List<ScrollCaptureWindow>();
        PinWindow? pin = null;
        try
        {
            // ---------- 主窗口：自动采集、affinity、主题、暂停/继续、完成结果态、Pin 动作 ----------
            var bounds = new PhysicalRect(100, 100, 640, 420);
            var fake = new P1FakeScrollTransport(640, 420, 3000, 401);
            var driver = new ScrollCaptureDriver(fake, fake);
            var options = new ScrollCaptureOptions { MaxHeight = 30000, MaxFrames = 40, StepDelayMs = 85, WheelNotchesPerStep = 1, ConsecutiveUnchangedThreshold = 3 };
            var win = new ScrollCaptureWindow(bounds, driver, options, isDarkTheme: true, autoStart: true);
            primary = win;
            var outputs = new ConcurrentQueue<ScrollCaptureOutput>();
            win.Finished += o => outputs.Enqueue(o);
            win.Show();
            PumpUntil(() => win.IsLoaded && win.IsVisible && win.LastProgress is not null && win.LastProgress!.State == ScrollCaptureState.AutoScrolling && win.LastProgress.TotalHeight > 420,
                5000, "ScrollCaptureWindow auto capture progressing");
            var autoProgress = win.LastProgress!;
            Assert(fake.WheelCount > 0 && fake.WheelDeltas.All(d => d == -120), $"window auto phase must drive wheel -120, got count={fake.WheelCount}");
            Assert(autoProgress.TotalHeight > 420 && autoProgress.FrameCount >= 2, $"auto capture must append frames beyond first, got total={autoProgress.TotalHeight} frames={autoProgress.FrameCount}");

            IntPtr cardHwnd = new WindowInteropHelper(win).Handle;
            uint cardAff = P1GetAffinity(cardHwnd, "ScrollCaptureWindow card");
            Assert(cardAff == 0x11, $"control card must be WDA_EXCLUDEFROMCAPTURE (0x11), got 0x{cardAff:X}");
            object? overlayObj = GetField<object?>(win, "_overlay");
            Assert(overlayObj is WpfWindow, $"ScrollCaptureWindow _overlay must be created and a Window, got {overlayObj?.GetType().Name ?? "null"}");
            var overlayWin = (WpfWindow)overlayObj!;
            PumpUntil(() => overlayWin.IsLoaded && overlayWin.IsVisible, 2000, "ScrollCapture overlay frame visible");
            IntPtr overlayHwnd = new WindowInteropHelper(overlayWin).Handle;
            uint overlayAff = P1GetAffinity(overlayHwnd, "ScrollCaptureWindow frame overlay");
            Assert(overlayAff == 0x11, $"outer capture frame overlay must be WDA_EXCLUDEFROMCAPTURE (0x11), got 0x{overlayAff:X}");
            Assert(cardHwnd != overlayHwnd, "control card and outer frame must be distinct HWNDs both excluded from capture");
            Console.WriteLine($"  [INFO] ScrollCaptureWindow auto: total={autoProgress.TotalHeight} frames={autoProgress.FrameCount} wheels={fake.WheelCount}; affinity card=0x{cardAff:X} overlay=0x{overlayAff:X}");

            // Dark -> Light -> Dark 主题资源
            SolidColorBrush wDark = (SolidColorBrush)win.Resources["WindowBackgroundBrush"];
            SolidColorBrush wDarkSurface = (SolidColorBrush)win.Resources["SurfaceBrush"];
            Assert(win.IsDarkTheme && wDark.Color == ThemePalette.Get(true).WindowBackdrop, $"ScrollCapture dark WindowBackgroundBrush expected {ThemePalette.Get(true).WindowBackdrop}");
            Assert(wDarkSurface.Color == ThemePalette.Get(true).SurfacePrimary, $"ScrollCapture dark SurfaceBrush expected {ThemePalette.Get(true).SurfacePrimary}");
            win.ApplyTheme(false);
            Pump(100);
            SolidColorBrush wLight = (SolidColorBrush)win.Resources["WindowBackgroundBrush"];
            SolidColorBrush wLightSurface = (SolidColorBrush)win.Resources["SurfaceBrush"];
            Assert(!win.IsDarkTheme && wLight.Color == ThemePalette.Get(false).WindowBackdrop, $"ScrollCapture light WindowBackgroundBrush expected {ThemePalette.Get(false).WindowBackdrop}");
            Assert(wLightSurface.Color == ThemePalette.Get(false).SurfacePrimary, $"ScrollCapture light SurfaceBrush expected {ThemePalette.Get(false).SurfacePrimary}");
            win.ApplyTheme(true);
            Pump(80);
            SolidColorBrush wBack = (SolidColorBrush)win.Resources["WindowBackgroundBrush"];
            Assert(win.IsDarkTheme && wBack.Color == wDark.Color, "ScrollCapture ApplyTheme(true) must restore dark brushes");

            // 暂停：滚轮停止推进
            win.TriggerPauseOrResume();
            PumpUntil(() => win.LastProgress?.State == ScrollCaptureState.Paused, 2000, "ScrollCaptureWindow Paused");
            int wheelsPaused = fake.WheelCount;
            Pump(250);
            Assert(win.LastProgress!.State == ScrollCaptureState.Paused && fake.WheelCount == wheelsPaused, $"paused window must not keep scrolling, state={win.LastProgress.State} wheels {wheelsPaused}->{fake.WheelCount}");
            // 继续
            win.TriggerPauseOrResume();
            PumpUntil(() => win.LastProgress?.State is ScrollCaptureState.AutoScrolling or ScrollCaptureState.Completed, 2000, "ScrollCaptureWindow resumed");
            if (win.LastProgress!.State == ScrollCaptureState.AutoScrolling)
            {
                PumpUntil(() => fake.WheelCount > wheelsPaused || win.IsCaptureFinished, 2000, "ScrollCaptureWindow resumed wheel progression");
                Assert(fake.WheelCount > wheelsPaused || win.IsCaptureFinished, "resumed capture should continue wheel progression");
            }
            // 完成：切结果态
            if (!win.IsCaptureFinished)
            {
                win.TriggerCompleteCapture();
                PumpUntil(() => win.IsCaptureFinished && win.FinalImage is not null, 3000, "ScrollCaptureWindow capture finished state");
            }
            Pump(120);
            Assert(win.IsCaptureFinished && win.FinalImage is not null, "ScrollCaptureWindow must enter finished state with non-null FinalImage");
            Assert(win.CaptureButtonsPanel.Visibility == Visibility.Collapsed && win.ResultButtonsPanel.Visibility == Visibility.Visible,
                $"finished state must hide capture buttons and show result buttons, got capture={win.CaptureButtonsPanel.Visibility} result={win.ResultButtonsPanel.Visibility}");
            Assert(win.LastProgress!.State == ScrollCaptureState.Completed, $"finished window progress state must be Completed, got {win.LastProgress!.State}");
            int finalW = win.FinalImage!.PixelWidth, finalH = win.FinalImage.PixelHeight;
            Assert(finalW == 640 && finalH > 420 && finalH <= 3000, $"completed stitched image expected width 640 and height in (420,3000], got {finalW}x{finalH}");

            // 选择 Pin：Finished 精确一次且参数正确，清理关闭
            win.TriggerOutputAction(ScrollCaptureOutputAction.Pin);
            PumpUntil(() => outputs.Count >= 1 && !win.IsVisible, 2500, "ScrollCaptureWindow Pin output and close");
            Pump(160);
            ScrollCaptureOutput? pinOut = outputs.TryDequeue(out ScrollCaptureOutput? pinDequeued) ? pinDequeued : null;
            Assert(outputs.Count == 0 && pinOut is not null, $"Pin output must fire exactly once, remaining={outputs.Count}");
            Assert(pinOut!.Action == ScrollCaptureOutputAction.Pin && pinOut.Image is not null && pinOut.Image.PixelWidth == finalW && pinOut.Image.PixelHeight == finalH,
                $"Pin output payload mismatch: action={pinOut.Action} image={pinOut.Image?.PixelWidth}x{pinOut.Image?.PixelHeight}");
            Assert(pinOut.CaptureBounds == bounds, $"Pin output bounds mismatch: expected {bounds}, got {pinOut.CaptureBounds}");
            try { win.TriggerOutputAction(ScrollCaptureOutputAction.Save); win.TriggerOutputAction(ScrollCaptureOutputAction.Ocr); win.TriggerCancel(); win.TriggerCompleteCapture(); } catch (Exception ex) { throw new Exception($"post-Pin window calls threw: {ex.Message}"); }
            Pump(120);
            Assert(outputs.IsEmpty, $"extra calls after Pin delivery must not raise Finished again, got {outputs.Count}");
            Console.WriteLine($"  [INFO] window finished: result-state panels correct, final={finalW}x{finalH}; Pin output exactly once, window closed; repeat triggers ignored");
            try { win.Close(); } catch { }
            primary = null;
            driver.Dispose();

            // ---------- Save / Ocr 动作各独立窗口：各精确一次 Finished ----------
            foreach (var act in new[] { ScrollCaptureOutputAction.Save, ScrollCaptureOutputAction.Ocr })
            {
                var o = P1RunScrollActionWindow(act, out var w);
                extraWindows.Add(w);
                Console.WriteLine($"  [INFO] action window {act}: Finished once, image={o.Image!.PixelWidth}x{o.Image.PixelHeight}, bounds={o.CaptureBounds}, closed post-delivery triggers ignored");
            }

            // ---------- 主动取消也仅发一次 Cancelled 并清理关闭 ----------
            var cancelBounds = new PhysicalRect(120, 120, 640, 420);
            var cancelFake = new P1FakeScrollTransport(640, 420, 4000, 777);
            var cancelDriver = new ScrollCaptureDriver(cancelFake, cancelFake);
            var cancelWin = new ScrollCaptureWindow(cancelBounds, cancelDriver, new ScrollCaptureOptions { MaxHeight = 30000, MaxFrames = 80, StepDelayMs = 45, WheelNotchesPerStep = 1, ConsecutiveUnchangedThreshold = 3 }, isDarkTheme: true, autoStart: true);
            extraWindows.Add(cancelWin);
            var cancelOutputs = new ConcurrentQueue<ScrollCaptureOutput>();
            cancelWin.Finished += o => cancelOutputs.Enqueue(o);
            cancelWin.Show();
            PumpUntil(() => cancelWin.IsLoaded && cancelWin.IsVisible && cancelWin.LastProgress?.State == ScrollCaptureState.AutoScrolling, 4000, "cancel window auto running");
            cancelWin.TriggerCancel();
            PumpUntil(() => cancelOutputs.Count >= 1 && !cancelWin.IsVisible, 2500, "cancel window Cancelled output and close");
            Pump(120);
            ScrollCaptureOutput? cOut = cancelOutputs.TryDequeue(out ScrollCaptureOutput? cancelDequeued) ? cancelDequeued : null;
            Assert(cOut is not null && cOut.Action == ScrollCaptureOutputAction.Cancelled && cOut.CaptureBounds == cancelBounds && cancelOutputs.IsEmpty,
                $"cancel must raise exactly one Cancelled output with bounds, remaining={cancelOutputs.Count} action={cOut?.Action}");
            try { cancelWin.TriggerCancel(); cancelWin.TriggerOutputAction(ScrollCaptureOutputAction.Pin); } catch (Exception ex) { throw new Exception($"cancel post-close calls threw: {ex.Message}"); }
            Pump(100);
            Assert(cancelOutputs.IsEmpty, "extra calls after Cancelled must not raise Finished again");
            Console.WriteLine("  [INFO] cancel window: exactly one Cancelled output, closed cleanly, post-close calls ignored");

            // ---------- PinWindow P1：OCR 回调菜单、顺时针旋转像素、生命周期零 COM/vsync 残留 ----------
            const int PW = 320, PH = 220;
            byte[] origPx = MakePattern(PW, PH, 404);
            BitmapSource baseImg = P1MakeBitmapFromBgra(origPx, PW, PH);
            var pinBounds = new PhysicalRect(100, 100, PW, PH);
            var pinSettings = new AppSettings();
            int ocrCallbacks = 0; PinWindow? ocrArg = null;
            pin = new PinWindow(baseImg, pinBounds, new ImageExportService(), pinSettings, onOcrRequested: w => { ocrCallbacks++; ocrArg = w; });
            pin.Show();
            PumpUntil(() => pin.IsHandleCreated && pin.IsVisible, 5000, "P1 PinWindow visible");
            PumpUntil(() => pin.RenderedFrameCount > 0, 5000, "P1 PinWindow first frame");
            Pump(250);
            EnsureDirect2DOrSkip(pin.IsDirect2DActive, pin.IsGdiFallbackActive, "TestScrollWindowAndPinOcrSta");
            Assert(pin.IsDirect2DActive, $"P1 PinWindow should use Direct2D, backend='{pin.RendererBackend}' lastError='{pin.RendererLastError}'");
            PinWindow livePin = pin;
            Assert(livePin.ContextMenuStrip is not null, "PinWindow must build its context menu");
            var menuItems = livePin.ContextMenuStrip!.Items.OfType<Forms.ToolStripMenuItem>().ToList();
            var ocrMenu = menuItems.FirstOrDefault(i => i.Text == "识别文字" || (i.Text?.StartsWith("识别文字", StringComparison.Ordinal) ?? false));
            Assert(ocrMenu is not null, $"PinWindow context menu must contain 识别文字, got [{string.Join(" | ", menuItems.Select(i => i.Text))}]");
            Assert(ocrMenu!.ShortcutKeyDisplayString == "O", $"PinWindow 识别文字 shortcut suffix should be O, got '{ocrMenu.ShortcutKeyDisplayString}'");
            Assert(ocrMenu.Enabled, "PinWindow 识别文字 menu item must be enabled when onOcrRequested callback supplied");

            // 顺时针旋转 90°：宽高互换，且像素映射 (x,y) -> (H-1-y, x)
            pin.Rotate90Clockwise();
            PumpUntil(() => { BitmapSource? cur = pin.GetDisplayImageForExport(); return cur is not null && cur.PixelWidth == PH && cur.PixelHeight == PW; }, 3000, "PinWindow rotated export dimensions");
            Pump(220);
            BitmapSource rotated = pin.GetDisplayImageForExport()!;
            Assert(rotated.PixelWidth == PH && rotated.PixelHeight == PW, $"clockwise rotation must swap export size to {PH}x{PW}, got {rotated.PixelWidth}x{rotated.PixelHeight}");
            byte[] rotPx = ReadBgra(rotated);
            Assert(rotPx.Length == PH * PW * 4, $"rotated pixel buffer expected {PH * PW * 4} bytes, got {rotPx.Length}");
            int mismatches = 0;
            for (int y = 0; y < PH; y += 3)
            {
                for (int x = 0; x < PW; x += 3)
                {
                    int oldI = (y * PW + x) * 4;
                    int newX = PH - 1 - y, newY = x;
                    int newI = (newY * PH + newX) * 4;
                    for (int c = 0; c < 4; c++) if (origPx[oldI + c] != rotPx[newI + c]) mismatches++;
                }
            }
            Assert(mismatches == 0, $"clockwise rotated pixels must map (x,y)->(H-1-y,x), mismatches={mismatches}");

            pin.RequestOcr();
            Pump(120);
            Assert(ocrCallbacks == 1 && ReferenceEquals(ocrArg, pin), $"PinWindow.RequestOcr must hit onOcrRequested once with pin instance, callbacks={ocrCallbacks} argSame={ReferenceEquals(ocrArg, pin)}");
            Assert(pin.LiveComRefCount > 0 || pin.RenderedFrameCount > 0, "PinWindow should be live before close");
            pin.Close();
            pin.Dispose();
            PumpUntil(() => pin.LiveComRefCount == 0 && PinWindow.LiveVsyncThreadCount == 0, 6000, "P1 PinWindow COM/vsync fully released");
            Assert(pin.LiveComRefCount == 0, $"after close pin.LiveComRefCount must be 0, got {pin.LiveComRefCount}");
            Assert(PinWindow.LiveVsyncThreadCount == 0, $"after close PinWindow.LiveVsyncThreadCount must be 0, got {PinWindow.LiveVsyncThreadCount}");
            Console.WriteLine($"  [INFO] PinWindow P1: menu 识别文字 shortcut=O enabled; Rotate90 -> {rotated.PixelWidth}x{rotated.PixelHeight}, pixel mismatches={mismatches}; RequestOcr callback=1; closed COM=0 vsyncThreads=0");
            pin = null;
        }
        finally
        {
            try { pin?.Close(); pin?.Dispose(); } catch { }
            try { primary?.Close(); } catch { }
            foreach (var w in extraWindows) { try { if (w.IsLoaded) w.Close(); } catch { } }
            try { Pump(180); } catch { }
        }
    }
}
