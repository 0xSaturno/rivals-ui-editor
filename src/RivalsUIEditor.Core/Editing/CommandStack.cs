using System;
using System.Collections.Generic;
using System.Linq;

namespace RivalsUIEditor.Core.Editing;

public interface IEditorCommand
{
    string Description { get; }
    void Execute();
    void Undo();
    bool CanMerge(IEditorCommand next) => false;
    void Merge(IEditorCommand next) { }
    /// <summary>Size of the old texture this command keeps in memory so it can be undone.</summary>
    long HeldBytes => 0;
}

/// <summary>
/// Invertible undo/redo command stack with gesture coalescing.
/// </summary>
public sealed class CommandStack
{
    private readonly List<IEditorCommand> _undo = new();
    private readonly List<IEditorCommand> _redo = new();
    private readonly int _maxDepth;
    private readonly long _maxHeldBytes;

    // Top command at the last save (null = nothing done yet), or Unreachable once undo can't get back to it.
    private static readonly object Unreachable = new();
    private object? _savedTop;
    private object? Top => _undo.Count > 0 ? _undo[^1] : null;

    public event Action? Changed;

    public CommandStack(int maxDepth = 200, long maxHeldBytes = 1L << 30)
    {
        _maxDepth = Math.Max(10, maxDepth);
        _maxHeldBytes = maxHeldBytes;
    }

    /// <summary>Goes up with every edit, undo, redo and clear, so background work can tell whether the document moved on.</summary>
    public int Revision { get; private set; }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;
    public bool IsDirty => !ReferenceEquals(Top, _savedTop);
    public string? UndoDescription => _undo.Count > 0 ? _undo[^1].Description : null;
    public string? RedoDescription => _redo.Count > 0 ? _redo[^1].Description : null;

    public void Execute(IEditorCommand command, bool allowMerge = false)
    {
        command.Execute();
        _redo.Clear();

        if (allowMerge && _undo.Count > 0 && _undo[^1].CanMerge(command))
        {
            _undo[^1].Merge(command);
            if (!IsDirty) _savedTop = Unreachable;
        }
        else
        {
            Push(command);
        }

        NotifyChanged();
    }

    /// <summary>Records a command that has already been applied live (e.g. during a gizmo drag).</summary>
    public void PushAlreadyExecuted(IEditorCommand command)
    {
        _redo.Clear();
        Push(command);
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        Revision++;
        Changed?.Invoke();
    }

    private void Push(IEditorCommand command)
    {
        _undo.Add(command);
        while (_undo.Count > _maxDepth || (_undo.Count > 1 && _undo.Sum(c => c.HeldBytes) > _maxHeldBytes))
        {
            _undo.RemoveAt(0);
            _savedTop ??= Unreachable;
        }
    }

    public void MarkSaved() => _savedTop = Top;

    /// <summary>Flags an edit that bypasses the stack, so only a save clears it.</summary>
    public void MarkDirty() => _savedTop = Unreachable;

    /// <summary>Every step from the oldest to the newest. The first <see cref="UndoCount"/> are done, the rest can be redone.</summary>
    public IEnumerable<IEditorCommand> Steps => _undo.Concat(Enumerable.Reverse(_redo));

    public bool Undo() => _undo.Count > 0 && GoTo(_undo.Count - 1);

    public bool Redo() => _redo.Count > 0 && GoTo(_undo.Count + 1);

    /// <summary>Undoes or redoes until this many steps are done, and reports it as one change.</summary>
    public bool GoTo(int undoCount)
    {
        if (undoCount == _undo.Count || undoCount < 0 || undoCount > _undo.Count + _redo.Count) return false;
        while (_undo.Count > undoCount)
        {
            var cmd = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
            cmd.Undo();
            _redo.Add(cmd);
        }
        while (_undo.Count < undoCount)
        {
            var cmd = _redo[^1];
            _redo.RemoveAt(_redo.Count - 1);
            cmd.Execute();
            _undo.Add(cmd);
        }
        NotifyChanged();
        return true;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
        _savedTop = null;
        NotifyChanged();
    }
}
