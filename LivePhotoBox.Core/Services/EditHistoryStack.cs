using System;
using System.Collections.Generic;
using LivePhotoBox.Models;

namespace LivePhotoBox.Services;

/// <summary>
/// 编辑页非破坏性草稿的快照式撤销/重做栈。
/// 每次状态变更前压入完整不可变 <see cref="EditDraftState"/> 快照，支持固定容量淘汰与分支清理。
/// </summary>
public sealed class EditHistoryStack
{
    private readonly int _maxCapacity;
    private readonly LinkedList<EditDraftState> _undo = new();
    private readonly Stack<EditDraftState> _redo = new();

    public EditHistoryStack(int maxCapacity = 50)
    {
        if (maxCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCapacity), "Max capacity must be >= 1.");

        _maxCapacity = maxCapacity;
        Baseline = EditDraftState.CreateInitial();
        Current = Baseline;
    }

    /// <summary>当前文档打开时的初始基线草稿</summary>
    public EditDraftState Baseline { get; private set; }

    /// <summary>当前激活的草稿状态</summary>
    public EditDraftState Current { get; private set; }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;

    /// <summary>当基线、当前草稿或栈深度发生变化时触发</summary>
    public event EventHandler? StateChanged;

    /// <summary>切换文件或重新初始化会话时重置撤销/重做栈。</summary>
    public void Reset(EditDraftState? initial = null)
    {
        Baseline = initial ?? EditDraftState.CreateInitial();
        Current = Baseline;
        _undo.Clear();
        _redo.Clear();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>提交一次新的草稿状态；若与当前状态值相等则忽略并返回 false。</summary>
    public bool Commit(EditDraftState next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (Current.Equals(next))
            return false;

        _undo.AddLast(Current);
        while (_undo.Count > _maxCapacity)
            _undo.RemoveFirst();

        _redo.Clear();
        Current = next;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>撤销到上一个草稿快照。</summary>
    public bool Undo()
    {
        if (_undo.Count == 0)
            return false;

        _redo.Push(Current);
        Current = _undo.Last!.Value;
        _undo.RemoveLast();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>重做已撤销的草稿快照。</summary>
    public bool Redo()
    {
        if (_redo.Count == 0)
            return false;

        _undo.AddLast(Current);
        while (_undo.Count > _maxCapacity)
            _undo.RemoveFirst();

        Current = _redo.Pop();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>回到初始基线（同时计入撤销历史，允许误重置后按 Ctrl+Z 找回）。</summary>
    public bool ResetToBaseline()
    {
        return Commit(Baseline);
    }
}
