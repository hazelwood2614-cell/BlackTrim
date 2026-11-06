namespace ReaVideoTrim.Timeline;

/// <summary>
/// Transient timeline selection state. Selection deliberately is not serialized with a project:
/// it belongs to the current editing session, while clip ids remain the stable model identity.
/// </summary>
public sealed class TimelineSelection
{
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> ClipIds => _ids;

    /// <summary>The anchor for shift-range selection and the primary inspector clip.</summary>
    public string? PrimaryId { get; private set; }

    public bool Contains(string clipId) => _ids.Contains(clipId);

    public bool SelectSingle(string? clipId)
    {
        var changed = _ids.Count != (clipId is null ? 0 : 1) ||
                      !string.Equals(PrimaryId, clipId, StringComparison.Ordinal) ||
                      (clipId is not null && !_ids.Contains(clipId));
        _ids.Clear();
        if (!string.IsNullOrWhiteSpace(clipId))
        {
            _ids.Add(clipId);
        }

        PrimaryId = clipId;
        return changed;
    }

    public bool Toggle(string clipId)
    {
        if (string.IsNullOrWhiteSpace(clipId)) return false;
        if (_ids.Remove(clipId))
        {
            if (string.Equals(PrimaryId, clipId, StringComparison.Ordinal))
            {
                PrimaryId = _ids.FirstOrDefault();
            }

            return true;
        }

        _ids.Add(clipId);
        PrimaryId = clipId;
        return true;
    }

    public bool SelectRange(IReadOnlyList<string> orderedClipIds, string clipId)
    {
        var endpoint = IndexOf(orderedClipIds, clipId);
        if (endpoint < 0) return false;
        var anchor = PrimaryId is null ? endpoint : IndexOf(orderedClipIds, PrimaryId);
        if (anchor < 0) anchor = endpoint;
        var start = Math.Min(anchor, endpoint);
        var end = Math.Max(anchor, endpoint);
        var next = orderedClipIds.Skip(start).Take(end - start + 1)
            .Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
        var changed = !_ids.SetEquals(next) || !string.Equals(PrimaryId, orderedClipIds[anchor], StringComparison.Ordinal);
        _ids.Clear();
        _ids.UnionWith(next);
        PrimaryId = orderedClipIds[anchor];
        return changed;
    }

    public bool Replace(IEnumerable<string> clipIds, string? primaryId = null)
    {
        var next = clipIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
        var primary = primaryId is not null && next.Contains(primaryId) ? primaryId : next.FirstOrDefault();
        var changed = !_ids.SetEquals(next) || !string.Equals(PrimaryId, primary, StringComparison.Ordinal);
        _ids.Clear();
        _ids.UnionWith(next);
        PrimaryId = primary;
        return changed;
    }

    public bool Prune(ProjectFile project)
    {
        var valid = project.AllClips.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var changed = _ids.RemoveWhere(id => !valid.Contains(id)) > 0;
        if (PrimaryId is not null && !_ids.Contains(PrimaryId))
        {
            PrimaryId = _ids.FirstOrDefault();
            changed = true;
        }

        return changed;
    }

    private static int IndexOf(IReadOnlyList<string> values, string value)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (string.Equals(values[i], value, StringComparison.Ordinal)) return i;
        }

        return -1;
    }
}
