namespace ReaVideoTrim.Timeline;

/// <summary>
/// Undo/redo, implemented as paired snapshots (a memento per edit) rather than inverse operations.
///
/// Why: every edit in this engine already returns a brand-new immutable project, so keeping the two
/// states an edit moved between costs one reference each and can never reconstruct "almost" the
/// previous document. Inverse operations would have to be written and tested per operation - a split
/// undo that is one microsecond off would be a corruption bug that only shows up in exports. The
/// trade-off is memory, which is bounded by <see cref="Limit"/> documents of a few kilobytes.
///
/// Semantics: a successful edit clears the redo branch; a refused edit never enters the history;
/// undo/redo swap stored snapshots, so a round trip is byte-identical to the state it started from.
/// </summary>
public sealed class EditHistory
{
    private sealed record Entry(string Label, ProjectFile Before, ProjectFile After);

    private readonly List<Entry> _done = new();
    private readonly List<Entry> _undone = new();

    public EditHistory(int limit = 100)
    {
        if (limit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "the history limit must be at least 1");
        }

        Limit = limit;
    }

    /// <summary>Maximum number of edits that can be undone. Older entries fall off the bottom.</summary>
    public int Limit { get; }

    public int UndoDepth => _done.Count;

    public int RedoDepth => _undone.Count;

    public bool CanUndo => _done.Count > 0;

    public bool CanRedo => _undone.Count > 0;

    public string? UndoLabel => _done.Count > 0 ? _done[^1].Label : null;

    public string? RedoLabel => _undone.Count > 0 ? _undone[^1].Label : null;

    /// <summary>Labels from oldest to newest, for a history panel and for tests.</summary>
    public IReadOnlyList<string> Labels => _done.Select(e => e.Label).ToList();

    /// <summary>
    /// Records a successful edit. <paramref name="before"/> and <paramref name="after"/> must be
    /// distinct documents; the caller is responsible for having validated the result.
    /// </summary>
    public void Record(string label, ProjectFile before, ProjectFile after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        _done.Add(new Entry(label, before, after));
        while (_done.Count > Limit)
        {
            _done.RemoveAt(0);
        }

        _undone.Clear();
    }

    /// <summary>Returns the state before the most recent edit, or null when there is nothing to undo.</summary>
    public ProjectFile? Undo()
    {
        if (_done.Count == 0)
        {
            return null;
        }

        var entry = _done[^1];
        _done.RemoveAt(_done.Count - 1);
        _undone.Add(entry);
        return entry.Before;
    }

    /// <summary>Returns the state after the most recently undone edit, or null when there is nothing to redo.</summary>
    public ProjectFile? Redo()
    {
        if (_undone.Count == 0)
        {
            return null;
        }

        var entry = _undone[^1];
        _undone.RemoveAt(_undone.Count - 1);
        _done.Add(entry);
        return entry.After;
    }

    public void Clear()
    {
        _done.Clear();
        _undone.Clear();
    }
}

/// <summary>
/// The editing session the UI will drive: current project plus history. Every mutation goes through
/// <see cref="Apply"/>, which applies the editor's result, records the transition on success and
/// does nothing at all on failure.
/// </summary>
public sealed class TimelineSession
{
    public TimelineSession(ProjectFile project, int historyLimit = 100)
    {
        Project = project ?? throw new ArgumentNullException(nameof(project));
        History = new EditHistory(historyLimit);
    }

    public ProjectFile Project { get; private set; }

    public EditHistory History { get; }

    public bool CanUndo => History.CanUndo;

    public bool CanRedo => History.CanRedo;

    /// <summary>Applies an editor operation. On failure the session is unchanged, error included.</summary>
    public EditResult Apply(string label, Func<ProjectFile, EditResult> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var result = operation(Project);
        if (!result.Ok || result.Project is null)
        {
            return result;
        }

        History.Record(string.IsNullOrWhiteSpace(label) ? "edit" : label, Project, result.Project);
        Project = result.Project;
        return result;
    }

    public bool Undo(out string? label)
    {
        label = History.UndoLabel;
        var state = History.Undo();
        if (state is null)
        {
            label = null;
            return false;
        }

        Project = state;
        return true;
    }

    public bool Redo(out string? label)
    {
        label = History.RedoLabel;
        var state = History.Redo();
        if (state is null)
        {
            label = null;
            return false;
        }

        Project = state;
        return true;
    }

    /// <summary>Replaces the working document (open/new) and drops history that no longer applies.</summary>
    public void Reset(ProjectFile project)
    {
        Project = project ?? throw new ArgumentNullException(nameof(project));
        History.Clear();
    }
}
