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

        // Sort buttons so cursor monitor comes first, then left-to-right within each monitor.
        var orderedButtons = buttons
            .Select((b, idx) => (Button: b, OriginalIndex: idx))
            .OrderBy(x => x.Button.MonitorHandle == cursorMonitorHandle ? 0 : 1)
            .ThenBy(x => x.Button.MonitorHandle.ToInt64())
            .ThenBy(x => x.Button.RectPx.IsEmpty ? x.Button.OrderIndex : x.Button.RectPx.Left)
            .ThenBy(x => x.Button.OrderIndex)
            .ToList();

        // First pass: match buttons to live windows on their own monitor (combined or uncombined).
        foreach (var entry in orderedButtons)
        {
            TaskbarButtonInfo btn = entry.Button;

            // Avoid creating duplicate entries for the exact same app appearing on secondary monitors
            // when a window is already matched to its own monitor's taskbar button.
            var candidates = windows
                .Where(w => !assignedWindows.Contains(w.Hwnd) && MatchesButton(btn, w))
                .ToList();

            if (candidates.Count == 0)
            {
                continue;
            }

            List<WindowEntry> matchedOnSameMonitor = candidates
                .Where(w => btn.MonitorHandle == IntPtr.Zero || w.MonitorHandle == btn.MonitorHandle)
                .ToList();

            List<WindowEntry> selected = matchedOnSameMonitor.Count > 0 ? matchedOnSameMonitor : candidates;

            // Sort matched windows MRU / Z-order first (so SubIndex 0 is the most recent / active window).
            selected.Sort((a, b) =>
            {
                if (a.IsForeground != b.IsForeground) return a.IsForeground ? -1 : 1;
                return a.ZOrder.CompareTo(b.ZOrder);
            });

            foreach (WindowEntry w in selected)
            {
                assignedWindows.Add(w.Hwnd);
            }

            usedButtonIndices.Add(entry.OriginalIndex);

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
    {
        string btnId = NormalizeIdentifier(btn.NormalizedAppId);
        string winId = NormalizeIdentifier(win.AppId);
        string winExe = NormalizeIdentifier(win.ExePath);
        string winProc = NormalizeProc(win.ProcessName);

        // 1. Exact AppId / ExePath match.
        if (!string.IsNullOrEmpty(btnId))
        {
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

            // Fuzzy executable basename match (e.g. Appid points to "...\code.exe" or "Microsoft.Office.WINWORD.EXE.15")
            if (!string.IsNullOrEmpty(winProc))
            {
                string btnFileName = NormalizeProc(SafeGetFileName(btnId));
                if (!string.IsNullOrEmpty(btnFileName) && string.Equals(btnFileName, winProc, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // Token match for Click-to-Run / AUMID strings like "Microsoft.Office.WINWORD.EXE.15"
                if (winProc.Length >= 4 && ContainsIdentifierToken(btnId, winProc))
                {
                    return true;
                }
            }
        }

        // 2. Fallback: bidirectional UIA button name matching (with Win11 count suffix stripped).
        if (!string.IsNullOrWhiteSpace(btn.Name))
        {
            string cleanedBtnName = StripRunningCountSuffix(btn.Name);
            if (!string.IsNullOrWhiteSpace(cleanedBtnName))
            {
                if (!string.IsNullOrWhiteSpace(win.Title))
                {
                    if (cleanedBtnName.Contains(win.Title, StringComparison.OrdinalIgnoreCase) ||
                        (cleanedBtnName.Length >= 2 && win.Title.Contains(cleanedBtnName, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }

                if (!string.IsNullOrWhiteSpace(win.FileDescription))
                {
                    string desc = win.FileDescription.Trim();
                    if (desc.Length >= 2 &&
                        (string.Equals(desc, cleanedBtnName, StringComparison.OrdinalIgnoreCase) ||
                         desc.Contains(cleanedBtnName, StringComparison.OrdinalIgnoreCase) ||
                         (cleanedBtnName.Length >= 2 && cleanedBtnName.Contains(desc, StringComparison.OrdinalIgnoreCase))))
                    {
                        return true;
                    }
                }

                if (!string.IsNullOrWhiteSpace(winProc) &&
                    winProc.Length >= 3 &&
                    (string.Equals(cleanedBtnName, winProc, StringComparison.OrdinalIgnoreCase) ||
                     cleanedBtnName.StartsWith(winProc + " ", StringComparison.OrdinalIgnoreCase) ||
                     cleanedBtnName.StartsWith(winProc + " -", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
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
