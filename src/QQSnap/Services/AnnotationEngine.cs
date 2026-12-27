using System.Collections.ObjectModel;
using QQSnap.Models;

namespace QQSnap.Services;

/// <summary>
/// 标注状态机：管理已提交标注、当前草稿以及撤销/重做历史。
/// 撤销/重做使用深拷贝列表快照（_undoSnapshots / _redoSnapshots），历史与当前 Items 之间不存在共享引用。
/// 每次状态变化都会触发 <see cref="Changed"/>，由界面负责重绘。
/// </summary>
public sealed class AnnotationEngine
{
    private const double MinimumShapeLength = 2.0;

    private readonly List<AnnotationItem> _items = new();
    private readonly ReadOnlyCollection<AnnotationItem> _itemsView;
    private readonly List<List<AnnotationItem>> _undoSnapshots = new();
    private readonly List<List<AnnotationItem>> _redoSnapshots = new();
    private AnnotationItem? _activeDraft;

    public AnnotationEngine()
    {
        _itemsView = _items.AsReadOnly();
    }

    /// <summary>已提交的标注，按绘制先后排序，后加入的绘制在上层。</summary>
    public IReadOnlyList<AnnotationItem> Items => _itemsView;

    /// <summary>当前正在绘制、尚未提交的草稿；赋值即触发 <see cref="Changed"/>。</summary>
    public AnnotationItem? ActiveDraft
    {
        get => _activeDraft;
        set
        {
            _activeDraft = value;
            OnChanged();
        }
    }

    public bool CanUndo => _undoSnapshots.Count > 0;

    public bool CanRedo => _redoSnapshots.Count > 0;

    public event EventHandler? Changed;

    /// <summary>直接提交一条标注（用于无需草稿阶段的对象），并清空重做栈。</summary>
    public void Add(AnnotationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        PushUndoSnapshot();
        _items.Add(item.Clone());
        _redoSnapshots.Clear();
        OnChanged();
    }

    /// <summary>
    /// 提交当前草稿：有效草稿进入 <see cref="Items"/> 并清空重做栈；
    /// 无效或空草稿直接丢弃。无论结果如何都会清空草稿并触发 <see cref="Changed"/>。
    /// </summary>
    public void CommitDraft()
    {
        AnnotationItem? draft = _activeDraft;
        if (draft is not null && IsValidDraft(draft))
        {
            PushUndoSnapshot();
            _items.Add(draft.Clone());
            _redoSnapshots.Clear();
        }

        _activeDraft = null;
        OnChanged();
    }

    /// <summary>放弃当前草稿并触发 <see cref="Changed"/>。</summary>
    public void CancelDraft()
    {
        _activeDraft = null;
        OnChanged();
    }

    public bool Undo()
    {
        if (_undoSnapshots.Count == 0)
            return false;

        _redoSnapshots.Add(CloneItems(_items));
        RestoreItems(_undoSnapshots[^1]);
        _undoSnapshots.RemoveAt(_undoSnapshots.Count - 1);
        OnChanged();
        return true;
    }

    public bool Redo()
    {
        if (_redoSnapshots.Count == 0)
            return false;

        _undoSnapshots.Add(CloneItems(_items));
        RestoreItems(_redoSnapshots[^1]);
        _redoSnapshots.RemoveAt(_redoSnapshots.Count - 1);
        OnChanged();
        return true;
    }

    /// <summary>清空全部标注、草稿与撤销/重做历史，回到初始状态。</summary>
    public void Clear()
    {
        _items.Clear();
        _undoSnapshots.Clear();
        _redoSnapshots.Clear();
        _activeDraft = null;
        OnChanged();
    }

    /// <summary>
    /// 载入既有标注（例如对已固化贴图做二次编辑）：清空当前状态后按顺序逐条克隆合法项，
    /// 并为每条载入项建立逐条可回退的撤销快照，同时清空重做历史。
    /// </summary>
    public void LoadInitialItems(IEnumerable<AnnotationItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var source = new List<AnnotationItem>(items);

        _items.Clear();
        _undoSnapshots.Clear();
        _redoSnapshots.Clear();
        _activeDraft = null;

        for (int i = 0; i < source.Count; i++)
        {
            AnnotationItem? item = source[i];
            if (item is null || !IsValidDraft(item))
                continue;
            PushUndoSnapshot();
            _items.Add(item.Clone());
        }

        _redoSnapshots.Clear();
        OnChanged();
    }

    /// <summary>
    /// 按 Id 原位替换标注（保留原 z-order）；replacement 为空或不合法时不做任何改动。
    /// 成功后保存当前快照到撤销栈、清空重做栈、触发 Changed 并返回 true。
    /// </summary>
    public bool UpdateItem(Guid id, AnnotationItem replacement)
    {
        if (replacement is null || !IsValidDraft(replacement))
            return false;

        int index = _items.FindIndex(item => item.Id == id);
        if (index < 0)
            return false;

        PushUndoSnapshot();
        _redoSnapshots.Clear();
        _items[index] = replacement.Clone();
        OnChanged();
        return true;
    }

    /// <summary>
    /// 按 Id 移除标注；不存在时返回 false 且不触发 Changed。
    /// 成功后保存当前快照到撤销栈、清空重做栈、触发 Changed 并返回 true。
    /// </summary>
    public bool RemoveItem(Guid id)
    {
        int index = _items.FindIndex(item => item.Id == id);
        if (index < 0)
            return false;

        PushUndoSnapshot();
        _redoSnapshots.Clear();
        _items.RemoveAt(index);
        OnChanged();
        return true;
    }

    /// <summary>返回当前所有条目的深拷贝列表，调用方修改不会污染引擎内部状态。</summary>
    public IReadOnlyList<AnnotationItem> SnapshotItems() => CloneItems(_items);

    /// <summary>返回所有条目平移 (dx, dy) 后的深拷贝列表，原条目保持不变。</summary>
    public IReadOnlyList<AnnotationItem> SnapshotTranslated(double dx, double dy)
    {
        var result = new List<AnnotationItem>(_items.Count);
        for (int i = 0; i < _items.Count; i++)
            result.Add(_items[i].CreateTranslated(dx, dy));
        return result;
    }

    /// <summary>
    /// 返回下一个编号标记序号：扫描已提交标注中的 NumberMarkerAnnotation，
    /// 无标记时从 1 开始，否则取当前最大编号 + 1 并钳制在 1..99。
    /// </summary>
    public int GetNextMarkerNumber()
    {
        int maxNumber = 0;
        for (int i = 0; i < _items.Count; i++)
        {
            if (_items[i] is NumberMarkerAnnotation marker && marker.Number > maxNumber)
                maxNumber = marker.Number;
        }

        return Math.Clamp(maxNumber + 1, 1, 99);
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private void PushUndoSnapshot() => _undoSnapshots.Add(CloneItems(_items));

    private void RestoreItems(List<AnnotationItem> snapshot)
    {
        _items.Clear();
        _items.AddRange(snapshot);
    }

    private static List<AnnotationItem> CloneItems(List<AnnotationItem> source)
    {
        var clone = new List<AnnotationItem>(source.Count);
        for (int i = 0; i < source.Count; i++)
            clone.Add(source[i].Clone());
        return clone;
    }

    private static bool IsValidDraft(AnnotationItem draft)
    {
        switch (draft)
        {
            case ShapeAnnotation shape:
                if (shape.ShapeKind is not (AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse or AnnotationToolKind.Arrow))
                    return false;
                if (!double.IsFinite(shape.StartX) || !double.IsFinite(shape.StartY) ||
                    !double.IsFinite(shape.EndX) || !double.IsFinite(shape.EndY))
                    return false;
                double dx = shape.EndX - shape.StartX;
                double dy = shape.EndY - shape.StartY;
                if (!double.IsFinite(dx) || !double.IsFinite(dy))
                    return false;
                return Math.Sqrt(dx * dx + dy * dy) >= MinimumShapeLength;

            case BrushAnnotation brush:
                return brush.Points.Count >= 1;

            case MosaicAnnotation mosaic:
                return mosaic.Points.Count >= 1;

            case TextAnnotation text:
                return !string.IsNullOrWhiteSpace(text.Text);

            case NumberMarkerAnnotation marker:
                return double.IsFinite(marker.X) && double.IsFinite(marker.Y) &&
                       double.IsFinite(marker.Radius) && marker.Radius > 0 &&
                       marker.Number >= 1 && marker.Number <= 99;

            case HighlighterAnnotation highlighter:
                return highlighter.Points.Count >= 1 && double.IsFinite(highlighter.Opacity) && highlighter.Opacity > 0;

            default:
                return false;
        }
    }
}
