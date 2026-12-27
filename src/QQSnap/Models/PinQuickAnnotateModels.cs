using System.Collections;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace QQSnap.Models;

/// <summary>
/// 贴图就地标注工具条状态快照（不可变）。由宿主（PinWindow）根据当前标注文档与工具选择生成，
/// 通过 <see cref="QQSnap.UI.PinQuickAnnotateBarWindow.UpdateState"/> 推送给工具条做无焦点刷新。
/// </summary>
public sealed record PinQuickAnnotateToolState(
    AnnotationToolKind ActiveTool,
    System.Windows.Media.Color ActiveColor,
    double StrokeThickness,
    int MosaicBlockSize,
    bool CanUndo,
    bool CanRedo,
    int AnnotationCount);

/// <summary>
/// 就地标注工具条的精选预设与默认值：6 色、3 档线宽、默认工具/颜色/线宽/马赛克块。
/// 所有预设均为只读集合，避免调用方意外修改共享状态。
/// </summary>
public static class PinQuickAnnotateDefaults
{
    public const AnnotationToolKind DefaultTool = AnnotationToolKind.Brush;

    public const string DefaultColorHex = "#FB3838";

    public static Color DefaultColor { get; } = Color.FromRgb(0xFB, 0x38, 0x38);

    public const double DefaultStrokeThickness = 4.0;

    public const double DefaultThickness = DefaultStrokeThickness;

    public const int DefaultMosaicBlockSize = 12;

    public const int DefaultMosaicBlock = DefaultMosaicBlockSize;

    /// <summary>快捷键 1-6 对应的工具顺序：画笔、荧光笔、箭头、矩形、序号笔、马赛克。</summary>
    public static PinQuickPresetList<AnnotationToolKind> Tools { get; } = new(new[]
    {
        AnnotationToolKind.Brush,
        AnnotationToolKind.Highlighter,
        AnnotationToolKind.Arrow,
        AnnotationToolKind.Rectangle,
        AnnotationToolKind.NumberMarker,
        AnnotationToolKind.Mosaic
    });

    /// <summary>精选 6 色：红、橙、黄、绿、品牌蓝、墨黑。</summary>
    public static PinQuickPresetList<Color> QuickColors { get; } = new(new[]
    {
        Color.FromRgb(0xFB, 0x38, 0x38),
        Color.FromRgb(0xFF, 0x95, 0x00),
        Color.FromRgb(0xFF, 0xCC, 0x00),
        Color.FromRgb(0x22, 0xC5, 0x5E),
        Color.FromRgb(0x12, 0xB7, 0xF5),
        Color.FromRgb(0x1F, 0x23, 0x29)
    });

    /// <summary>3 档线宽：细 2.0、中 4.0、粗 7.0。</summary>
    public static PinQuickPresetList<double> ThicknessPresets { get; } = new(new[] { 2.0, 4.0, 7.0 });
}

/// <summary>
/// 只读预设列表：同时提供 <see cref="Length"/> 与 <see cref="Count"/>，底层数组不对外暴露，不可被调用方改写。
/// </summary>
public sealed class PinQuickPresetList<T> : IReadOnlyList<T>
{
    private readonly T[] _items;

    public PinQuickPresetList(T[] items)
    {
        _items = items ?? throw new ArgumentNullException(nameof(items));
    }

    public int Count => _items.Length;

    public int Length => _items.Length;

    public T this[int index] => _items[index];

    public bool Contains(T item) => IndexOf(item) >= 0;

    public int IndexOf(T item) => Array.IndexOf(_items, item);

    public T[] ToArray() => (T[])_items.Clone();

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();
}
