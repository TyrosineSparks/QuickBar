using System.IO;
using System.Windows.Automation;
using QuickBar.Models;

namespace QuickBar.Services;

internal sealed record TaskbarButtonInfo(
    string RawAppId,
    string NormalizedAppId,
    string Name,
    RectInt RectPx,
    IntPtr MonitorHandle,
    int OrderIndex,
    AutomationElement? Element);

internal static class TaskbarMatcher
{
    public static List<TaskbarItem> BuildTaskbarItems(
        IReadOnlyList<TaskbarButtonInfo> buttons,
        IReadOnlyList<WindowEntry> windows,
        AppSettings settings,
        IntPtr cursorMonitorHandle)
    {
        var result = new List<TaskbarItem>();
        var assignedWindows = new HashSet<IntPtr>();
        var usedButtonIndices = new HashSet<int>();
        var buttonWindows = new Dictionary<int, List<WindowEntry>>();

        // Sort buttons so cursor monitor comes first, then left-to-right within each monitor.
        var orderedButtons = buttons
            .Select((b, idx) => (Button: b, OriginalIndex: idx))
            .OrderBy(x => x.Button.MonitorHandle == cursorMonitorHandle ? 0 : 1)
            .ThenBy(x => x.Button.MonitorHandle.ToInt64())
            .ThenBy(x => x.Button.RectPx.IsEmpty ? x.Button.OrderIndex : x.Button.RectPx.Left)
            .ThenBy(x => x.Button.OrderIndex)
            .ToList();

        void AssignPass(Func<TaskbarButtonInfo, WindowEntry, bool> predicate, bool allowAlreadyMatchedButton)
        {
            for (int i = 0; i < orderedButtons.Count; i++)
            {
                bool hasExisting = buttonWindows.TryGetValue(i, out List<WindowEntry>? existing) && existing.Count > 0;
                if (hasExisting && !allowAlreadyMatchedButton)
                {
                    continue;
                }

                TaskbarButtonInfo btn = orderedButtons[i].Button;

                var candidates = windows
                    .Where(w => !assignedWindows.Contains(w.Hwnd) && predicate(btn, w))
                    .Where(w => !hasExisting || SharesAppIdentity(existing!, w))
                    .ToList();

                if (candidates.Count == 0)
                {
                    continue;
                }

                // Prefer windows on the same monitor as this taskbar button.
                List<WindowEntry> matchedOnSameMonitor = candidates
                    .Where(w => btn.MonitorHandle == IntPtr.Zero || w.MonitorHandle == btn.MonitorHandle)
                    .ToList();

                List<WindowEntry> selected = matchedOnSameMonitor.Count > 0 ? matchedOnSameMonitor : candidates;

                if (!hasExisting)
                {
                    existing = new List<WindowEntry>();
                    buttonWindows[i] = existing;
                }

                foreach (WindowEntry w in selected)
                {
                    assignedWindows.Add(w.Hwnd);
                    existing!.Add(w);
                }

                usedButtonIndices.Add(orderedButtons[i].OriginalIndex);
            }
        }

        // Tier 1: Strong identity match (AppId / ExePath / Explorer alias / exe basename / non-path AUMID token).
        AssignPass(MatchesStrong, allowAlreadyMatchedButton: true);

        // Tier 2: Metadata match (FileDescription / process name vs button label).
        // Already-matched buttons may only absorb additional windows sharing app identity.
        AssignPass(MatchesMetadata, allowAlreadyMatchedButton: true);

        // Tier 3: Strict title fallback only for buttons that have not matched any window yet.
        AssignPass(MatchesTitleFallback, allowAlreadyMatchedButton: false);

        // Emit matched items preserving exact left-to-right taskbar order.
        for (int i = 0; i < orderedButtons.Count; i++)
        {
            if (!buttonWindows.TryGetValue(i, out List<WindowEntry>? selected) || selected.Count == 0)
            {
                continue;
            }

            TaskbarButtonInfo btn = orderedButtons[i].Button;

            // Sort matched windows MRU / Z-order first (so SubIndex 0 is the most recent / active window).
            selected.Sort((a, b) =>
            {
                if (a.IsForeground != b.IsForeground) return a.IsForeground ? -1 : 1;
                return a.ZOrder.CompareTo(b.ZOrder);
            });

            result.Add(new TaskbarItem
            {
                AppId = !string.IsNullOrEmpty(btn.NormalizedAppId) ? btn.NormalizedAppId : selected[0].AppId,
                DisplayName = ResolveDisplayName(btn.Name, selected[0]),
                TaskbarRectPx = btn.RectPx,
                TaskbarMonitorHandle = btn.MonitorHandle,
                IsPinnedOnly = false,
                Icon = selected[0].Icon,
                Windows = selected,
                TaskbarButtonElement = btn.Element
            });
        }

        // Second pass: include pinned non-running apps if requested.
        if (settings.IncludePinnedApps)
        {
            var seenPinnedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in orderedButtons)
            {
                if (usedButtonIndices.Contains(entry.OriginalIndex))
                {
                    continue;
                }

                TaskbarButtonInfo btn = entry.Button;
                string key = !string.IsNullOrEmpty(btn.NormalizedAppId)
                    ? btn.NormalizedAppId
                    : btn.Name;

                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                // Skip duplicate pinned buttons for an app that already has a live taskbar item or pinned item.
                if (result.Any(r => !r.IsPinnedOnly && KeysMatch(r.AppId, btn.NormalizedAppId, r.DisplayName, btn.Name)))
                {
                    continue;
                }

                if (!seenPinnedKeys.Add(key))
                {
                    continue;
                }

                result.Add(new TaskbarItem
                {
                    AppId = btn.NormalizedAppId,
                    DisplayName = btn.Name,
                    TaskbarRectPx = btn.RectPx,
                    TaskbarMonitorHandle = btn.MonitorHandle,
                    IsPinnedOnly = true,
                    Icon = null,
                    Windows = new List<WindowEntry>(),
                    PinnedAutomationElement = btn.Element,
                    TaskbarButtonElement = btn.Element
                });
            }
        }

        // Third pass: keep any unmatched live windows grouped by AppId so nothing is ever lost.
        var unmatchedGroups = windows
            .Where(w => !assignedWindows.Contains(w.Hwnd))
            .GroupBy(w => string.IsNullOrWhiteSpace(w.AppId) ? w.ProcessName : w.AppId, StringComparer.OrdinalIgnoreCase);

        foreach (var group in unmatchedGroups)
        {
            var groupWindows = group
                .OrderByDescending(w => w.IsForeground)
                .ThenBy(w => w.ZOrder)
                .ToList();

            result.Add(new TaskbarItem
            {
                AppId = group.Key,
                DisplayName = ResolveDisplayName(string.Empty, groupWindows[0]),
                TaskbarRectPx = RectInt.Empty,
                TaskbarMonitorHandle = groupWindows[0].MonitorHandle,
                IsPinnedOnly = false,
                Icon = groupWindows[0].Icon,
                Windows = groupWindows
            });
        }

        return result;
    }

    internal static bool MatchesButton(TaskbarButtonInfo btn, WindowEntry win)
        => MatchesStrong(btn, win) || MatchesMetadata(btn, win) || MatchesTitleFallback(btn, win);

    internal static bool MatchesStrong(TaskbarButtonInfo btn, WindowEntry win)
    {
        string btnId = NormalizeIdentifier(btn.NormalizedAppId);
        string winId = NormalizeIdentifier(win.AppId);
        string winExe = NormalizeIdentifier(win.ExePath);
        string winProc = NormalizeProc(win.ProcessName);

        if (string.IsNullOrEmpty(btnId))
        {
            return false;
        }

        // Exact AppId / ExePath match.
        if (!string.IsNullOrEmpty(winId) && string.Equals(btnId, winId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(winExe) && string.Equals(btnId, winExe, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Special alias: Windows 11 File Explorer uses Microsoft.Windows.Explorer vs explorer.exe
        if (IsExplorerAlias(btnId) && IsExplorerAlias(winProc, winId, winExe))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(winProc))
        {
            // Executable basename match (e.g. Appid points to "...\code.exe")
            string btnFileName = NormalizeProc(SafeGetFileName(btnId));
            if (!string.IsNullOrEmpty(btnFileName) && string.Equals(btnFileName, winProc, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Token match ONLY for non-path AUMID strings like "Microsoft.Office.WINWORD.EXE.15".
            // Avoid matching arbitrary parent folder names in filesystem paths.
            if (!btnId.Contains('\\') && winProc.Length >= 4 && ContainsIdentifierToken(btnId, winProc))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool MatchesMetadata(TaskbarButtonInfo btn, WindowEntry win)
    {
        if (string.IsNullOrWhiteSpace(btn.Name))
        {
            return false;
        }

        string cleanedBtnName = StripRunningCountSuffix(btn.Name);
        if (string.IsNullOrWhiteSpace(cleanedBtnName))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(win.FileDescription))
        {
            string desc = win.FileDescription.Trim();
            if (desc.Length >= 2 && string.Equals(desc, cleanedBtnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (desc.Length >= 3 && cleanedBtnName.Length >= 3 &&
                (desc.Contains(cleanedBtnName, StringComparison.OrdinalIgnoreCase) ||
                 cleanedBtnName.Contains(desc, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        string winProc = NormalizeProc(win.ProcessName);
        if (!string.IsNullOrWhiteSpace(winProc) &&
            winProc.Length >= 3 &&
            (string.Equals(cleanedBtnName, winProc, StringComparison.OrdinalIgnoreCase) ||
             cleanedBtnName.StartsWith(winProc + " ", StringComparison.OrdinalIgnoreCase) ||
             cleanedBtnName.StartsWith(winProc + " -", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    internal static bool MatchesTitleFallback(TaskbarButtonInfo btn, WindowEntry win)
    {
        if (string.IsNullOrWhiteSpace(btn.Name) || string.IsNullOrWhiteSpace(win.Title))
        {
            return false;
        }

        string cleanedBtnName = StripRunningCountSuffix(btn.Name);
        if (string.IsNullOrWhiteSpace(cleanedBtnName))
        {
            return false;
        }

        string title = win.Title.Trim();

        // Exact title match.
        if (string.Equals(title, cleanedBtnName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Strict delimiter-bounded segment match (never loose short-substring containment like "QQ").
        if (cleanedBtnName.Length >= 4 &&
            (title.EndsWith(" - " + cleanedBtnName, StringComparison.OrdinalIgnoreCase) ||
             title.EndsWith(" — " + cleanedBtnName, StringComparison.OrdinalIgnoreCase) ||
             title.EndsWith(" | " + cleanedBtnName, StringComparison.OrdinalIgnoreCase) ||
             title.StartsWith(cleanedBtnName + " - ", StringComparison.OrdinalIgnoreCase) ||
             title.StartsWith(cleanedBtnName + " — ", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Reverse containment for uncombined taskbar buttons whose UIA name includes the window title.
        if (title.Length >= 4 && cleanedBtnName.Contains(title, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool SharesAppIdentity(IReadOnlyList<WindowEntry> existingWindows, WindowEntry candidate)
    {
        string candProc = NormalizeProc(candidate.ProcessName);
        string candAppId = NormalizeIdentifier(candidate.AppId);
        string candDir = SafeGetDirectory(candidate.ExePath);

        foreach (WindowEntry existing in existingWindows)
        {
            string exProc = NormalizeProc(existing.ProcessName);
            if (!string.IsNullOrEmpty(candProc) && !string.IsNullOrEmpty(exProc) &&
                string.Equals(candProc, exProc, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string exAppId = NormalizeIdentifier(existing.AppId);
            if (!string.IsNullOrEmpty(candAppId) && !string.IsNullOrEmpty(exAppId) &&
                string.Equals(candAppId, exAppId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string exDir = SafeGetDirectory(existing.ExePath);
            if (!string.IsNullOrEmpty(candDir) && !string.IsNullOrEmpty(exDir) &&
                string.Equals(candDir, exDir, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string SafeGetDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            string? dir = Path.GetDirectoryName(path);
            return string.IsNullOrWhiteSpace(dir) ? string.Empty : dir.TrimEnd('\\', '/');
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool ContainsIdentifierToken(string id, string token)
    {
        string[] parts = id.Split(new[] { '.', '\\', '/', '_', '-', '!', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            if (string.Equals(part, token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string StripRunningCountSuffix(string buttonName)
    {
        string cleaned = buttonName.Trim();
        int dashIdx = cleaned.LastIndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0 && cleaned.Length - dashIdx < 28 && cleaned[dashIdx..].Any(char.IsDigit))
        {
            cleaned = cleaned[..dashIdx].Trim();
        }

        return cleaned;
    }

    private static bool KeysMatch(string appIdA, string appIdB, string nameA, string nameB)
    {
        if (!string.IsNullOrEmpty(appIdA) && !string.IsNullOrEmpty(appIdB) &&
            string.Equals(NormalizeIdentifier(appIdA), NormalizeIdentifier(appIdB), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(nameA) &&
               !string.IsNullOrWhiteSpace(nameB) &&
               string.Equals(nameA.Trim(), nameB.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExplorerAlias(string value)
    {
        string v = NormalizeIdentifier(value);
        return v.Contains("microsoft.windows.explorer", StringComparison.OrdinalIgnoreCase) ||
               v.EndsWith("\\explorer.exe", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(v, "explorer", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(v, "explorer.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExplorerAlias(string proc, string appId, string exePath)
        => IsExplorerAlias(proc) || IsExplorerAlias(appId) || IsExplorerAlias(exePath);

    private static string NormalizeIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string s = value.Trim();
        if (s.StartsWith("Appid:", StringComparison.OrdinalIgnoreCase))
        {
            s = s["Appid:".Length..].Trim();
        }

        return s.Replace('/', '\\');
    }

    private static string NormalizeProc(string? value)
        => AppSettings.NormalizeProcessName(value);

    private static string SafeGetFileName(string pathOrId)
    {
        try
        {
            if (pathOrId.Contains('\\') || pathOrId.Contains('/'))
            {
                return Path.GetFileName(pathOrId);
            }
        }
        catch
        {
            // Ignore malformed path strings.
        }

        return string.Empty;
    }

    private static string ResolveDisplayName(string buttonName, WindowEntry primaryWindow)
    {
        if (!string.IsNullOrWhiteSpace(primaryWindow.ProcessName))
        {
            if (!string.IsNullOrWhiteSpace(buttonName))
            {
                string cleaned = StripRunningCountSuffix(buttonName);
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    return cleaned;
                }
            }

            return primaryWindow.ProcessName;
        }

        return !string.IsNullOrWhiteSpace(buttonName) ? buttonName.Trim() : primaryWindow.Title;
    }
}
