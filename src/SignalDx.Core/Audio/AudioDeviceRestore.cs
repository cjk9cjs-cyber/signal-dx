namespace SignalDx.Audio;

/// <summary>
/// Restores a saved WASAPI endpoint after restart.
/// Match order is ID, then friendly name, then a suffix-only name match.
/// A saved device that is not in the current list is reported missing so callers
/// keep the stored choice instead of writing a fallback speaker or mic over it.
/// </summary>
public static class AudioDeviceRestore
{
    public readonly record struct Device(string Name, string Id);

    public readonly record struct SavedChoice(string Name, string Id, int Index);

    public readonly record struct RestoreResult(
        int LiveIndex,
        bool FoundSaved,
        bool HasSavedPreference,
        string Name,
        string Id,
        int IndexToPersist)
    {
        /// <summary>True when the live list should update name/id/index on disk.</summary>
        public bool ShouldUpdateStoredChoice => FoundSaved;
    }

    public static RestoreResult Restore(IReadOnlyList<Device> devices, SavedChoice saved)
    {
        bool hasPreference = HasSavedPreference(saved);
        if (devices.Count == 0)
        {
            return new RestoreResult(
                LiveIndex: -1,
                FoundSaved: false,
                HasSavedPreference: hasPreference,
                Name: saved.Name ?? "",
                Id: saved.Id ?? "",
                IndexToPersist: saved.Index);
        }

        int match = FindMatch(devices, saved);
        if (match >= 0)
        {
            var hit = devices[match];
            return new RestoreResult(
                LiveIndex: match,
                FoundSaved: true,
                HasSavedPreference: hasPreference,
                Name: hit.Name,
                Id: string.IsNullOrWhiteSpace(hit.Id) ? saved.Id ?? "" : hit.Id,
                IndexToPersist: match);
        }

        if (hasPreference)
        {
            // Keep the operator's USB (or other) choice even when that endpoint is
            // late to appear after restart. Live playback/capture may still fall
            // back for this session; persistence must not adopt that fallback.
            int live = FallbackLiveIndex(devices.Count, saved.Index);
            return new RestoreResult(
                LiveIndex: live,
                FoundSaved: false,
                HasSavedPreference: true,
                Name: saved.Name ?? "",
                Id: saved.Id ?? "",
                IndexToPersist: saved.Index);
        }

        int idx = FallbackLiveIndex(devices.Count, saved.Index);
        var fallback = devices[idx];
        return new RestoreResult(
            LiveIndex: idx,
            FoundSaved: true,
            HasSavedPreference: false,
            Name: fallback.Name,
            Id: fallback.Id,
            IndexToPersist: idx);
    }

    public static int FindMatch(IReadOnlyList<Device> devices, SavedChoice saved)
    {
        if (devices.Count == 0) return -1;

        if (!string.IsNullOrWhiteSpace(saved.Id))
        {
            for (int i = 0; i < devices.Count; i++)
            {
                if (devices[i].Id.Equals(saved.Id, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        if (string.IsNullOrWhiteSpace(saved.Name))
            return -1;

        for (int i = 0; i < devices.Count; i++)
        {
            if (devices[i].Name.Equals(saved.Name, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        // Windows sometimes appends " (2)" after reboot. Require the live name to
        // contain the saved name so "Speakers (USB Audio Device)" cannot collapse
        // onto a shorter or different speaker such as "Speaker (Realtek(R) Audio)".
        int suffixHits = 0;
        int suffixIndex = -1;
        for (int i = 0; i < devices.Count; i++)
        {
            if (devices[i].Name.Contains(saved.Name, StringComparison.OrdinalIgnoreCase))
            {
                suffixHits++;
                suffixIndex = i;
            }
        }

        return suffixHits == 1 ? suffixIndex : -1;
    }

    public static bool HasSavedPreference(SavedChoice saved) =>
        !string.IsNullOrWhiteSpace(saved.Id) || !string.IsNullOrWhiteSpace(saved.Name);

    public static string DisplayName(IReadOnlyList<string> deviceNames, SavedChoice saved, RestoreResult restore)
    {
        if (restore.FoundSaved && restore.LiveIndex >= 0 && restore.LiveIndex < deviceNames.Count)
            return deviceNames[restore.LiveIndex];
        if (!string.IsNullOrWhiteSpace(saved.Name))
            return saved.Name;
        if (restore.LiveIndex >= 0 && restore.LiveIndex < deviceNames.Count)
            return deviceNames[restore.LiveIndex];
        return deviceNames.Count > 0 ? deviceNames[0] : "";
    }

    static int FallbackLiveIndex(int count, int savedIndex)
    {
        if (count <= 0) return -1;
        if (savedIndex >= 0 && savedIndex < count)
            return savedIndex;
        return 0;
    }
}
