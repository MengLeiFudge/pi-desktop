using System.IO;
using System.Windows;

namespace PiDesk;

public partial class MainWindow
{
    private async Task<HostCommandResult> HandleHostCommand(HostCommandRequest req)
    {
        var action = (req.Action ?? "").Trim().ToLowerInvariant();
        if (action == "list_state")
        {
            Terminal.SyncWindows();
            return new HostCommandResult
            {
                Ok = true,
                Action = "list_state",
                ActiveKey = _activeKey,
                OpenCount = Terminal.OpenKeys().Count(),
            };
        }

        if (action == "open_session")
        {
            SessionItem? matchedSession = null;
            string? resolvedFile = null;

            if (!string.IsNullOrWhiteSpace(req.SessionFile))
            {
                var fullPath = Path.GetFullPath(req.SessionFile.Trim());
                if (!File.Exists(fullPath))
                {
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = $"session_file_not_found: {fullPath}" };
                }
                if (!Sessions.HasValidSessionHeader(fullPath))
                {
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = $"invalid_session_header: {fullPath}" };
                }
                resolvedFile = fullPath;
                matchedSession = _loaded
                    .SelectMany(w => w.Sessions)
                    .FirstOrDefault(s => string.Equals(s.File, fullPath, StringComparison.OrdinalIgnoreCase))
                    ?? Sessions.Load()
                        .SelectMany(w => w.Sessions)
                        .FirstOrDefault(s => string.Equals(s.File, fullPath, StringComparison.OrdinalIgnoreCase));
            }
            else if (!string.IsNullOrWhiteSpace(req.SessionId))
            {
                var targetId = req.SessionId.Trim();
                var allSessions = _loaded.SelectMany(w => w.Sessions).ToList();
                matchedSession = MatchSessionById(allSessions, targetId, out var ambiguous);
                if (ambiguous)
                {
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = $"ambiguous_session_id: {targetId}" };
                }
                if (matchedSession is null)
                {
                    allSessions = Sessions.Load().SelectMany(w => w.Sessions).ToList();
                    matchedSession = MatchSessionById(allSessions, targetId, out ambiguous);
                    if (ambiguous)
                    {
                        return new HostCommandResult { Ok = false, Action = "open_session", Error = $"ambiguous_session_id: {targetId}" };
                    }
                }
                if (matchedSession is null)
                {
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = $"session_not_found: {targetId}" };
                }
                if (!Sessions.HasValidSessionHeader(matchedSession.File))
                {
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = $"invalid_session_header: {matchedSession.File}" };
                }
                resolvedFile = matchedSession.File;
            }

            var rawCwd = !string.IsNullOrWhiteSpace(req.Cwd) ? req.Cwd!.Trim() : matchedSession?.Cwd;
            if (string.IsNullOrWhiteSpace(rawCwd) || !Directory.Exists(rawCwd))
            {
                return new HostCommandResult { Ok = false, Action = "open_session", Error = $"cwd_not_found: {rawCwd ?? ""}" };
            }

            var cwd = Path.GetFullPath(rawCwd);
            var activate = req.Activate ?? false;
            var alreadyOpen = resolvedFile is not null && (Terminal.IsOpen(resolvedFile) || Terminal.IsStarting(resolvedFile));
            if (resolvedFile is not null && !alreadyOpen)
            {
                var check = Terminal.RevalidateExternalsBeforeOpen(resolvedFile);
                if (check != ExternalTakeoverResult.Clear)
                {
                    var err = check switch
                    {
                        ExternalTakeoverResult.HasIdle => "session_has_idle_orphan",
                        ExternalTakeoverResult.HasWorking => "session_has_working_orphan",
                        ExternalTakeoverResult.HasLiveWindow => "session_has_live_window",
                        ExternalTakeoverResult.KillFailed => "orphan_kill_failed",
                        _ => "external_state_unknown",
                    };
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = err };
                }
            }
            var key = Terminal.OpenSession(resolvedFile, cwd, activate, createdByMcp: resolvedFile is null || Sessions.IsCreatedByMcp(resolvedFile));
            if (key.Length == 0)
            {
                return new HostCommandResult { Ok = false, Action = "open_session", Error = "open_failed" };
            }

            if (activate)
            {
                _collapsed.Remove(cwd);
                EmptyHintOverlay.Visibility = Visibility.Collapsed;
                _activeCwd = cwd;
                _activeKey = key;
                _activeFile = resolvedFile;
                SetHeader(matchedSession?.Caption ?? "新会话", cwd);
            }
            RefreshUi(force: true);

            return new HostCommandResult
            {
                Ok = true,
                Action = "open_session",
                Key = key,
                Tag = Terminal.GetTag(key),
                Cwd = cwd,
                SessionFile = resolvedFile,
                SessionId = matchedSession?.Id,
                Activated = activate,
                AlreadyOpen = alreadyOpen,
                ActiveKey = _activeKey,
                OpenCount = Terminal.OpenKeys().Count(),
            };
        }

        if (action is "focus_session" or "close_session")
        {
            string? resolvedFile = null;
            if (!string.IsNullOrWhiteSpace(req.SessionFile))
            {
                resolvedFile = Path.GetFullPath(req.SessionFile.Trim());
            }
            else if (!string.IsNullOrWhiteSpace(req.SessionId))
            {
                var targetId = req.SessionId.Trim();
                var matched = MatchSessionById(_loaded.SelectMany(w => w.Sessions).ToList(), targetId, out var ambiguous);
                if (!ambiguous && matched is null)
                    matched = MatchSessionById(Sessions.Load().SelectMany(w => w.Sessions).ToList(), targetId, out _);
                resolvedFile = matched?.File;
            }

            var foundKey = Terminal.FindKeyByTarget(req.Tag, req.Key, resolvedFile);
            if (foundKey is null)
            {
                var err = !string.IsNullOrWhiteSpace(req.Tag) ? "target_changed" : "session_not_open";
                return new HostCommandResult { Ok = false, Action = action, Error = err };
            }

            Terminal.TryGetWindowInfo(foundKey, out var tag, out var cwd, out var sessionFile, out _, out _, out _);

            if (action == "focus_session")
            {
                if (!Terminal.ActivateKey(foundKey))
                {
                    return new HostCommandResult { Ok = false, Action = "focus_session", Error = "activate_failed" };
                }
                EmptyHintOverlay.Visibility = Visibility.Collapsed;
                _activeKey = foundKey;
                _activeFile = sessionFile;
                _activeCwd = cwd;
                var title = sessionFile is null
                    ? "新会话"
                    : (_loaded.SelectMany(w => w.Sessions).FirstOrDefault(s => string.Equals(s.File, sessionFile, StringComparison.OrdinalIgnoreCase))?.Caption
                        ?? Path.GetFileNameWithoutExtension(sessionFile));
                SetHeader(title, cwd);
                RefreshUi(force: true);

                return new HostCommandResult
                {
                    Ok = true,
                    Action = "focus_session",
                    Key = foundKey,
                    Tag = tag,
                    Cwd = cwd,
                    SessionFile = sessionFile,
                    Activated = true,
                    ActiveKey = _activeKey,
                };
            }

            if (!Terminal.IsCreatedByMcp(foundKey))
            {
                return new HostCommandResult
                {
                    Ok = false,
                    Action = "close_session",
                    Error = "cannot_close_user_session: only sessions created by MCP can be closed via MCP",
                    Key = foundKey,
                    Tag = tag,
                    Cwd = cwd,
                    SessionFile = sessionFile ?? resolvedFile,
                };
            }

            if (!await Terminal.CloseAndWaitAsync(foundKey))
                return new HostCommandResult { Ok = false, Action = action, Error = "close_not_confirmed" };
            if (string.Equals(_activeKey, foundKey, StringComparison.OrdinalIgnoreCase)
                || (sessionFile is not null && string.Equals(_activeFile, sessionFile, StringComparison.OrdinalIgnoreCase)))
            {
                _activeKey = null;
                _activeFile = null;
                SetHeader("未打开会话", "");
                ShowHint(sessionFile is null ? "终端已关闭。" : "终端已关闭，点左侧会话可继续。");
            }

            var targetFile = sessionFile ?? resolvedFile;
            if (targetFile is not null) Sessions.MarkCreatedByMcp(targetFile);
            bool? archivedState = null;
            if (req.Archive == true && targetFile is not null)
            {
                DateTime? updatedAt = null;
                try { if (File.Exists(targetFile)) updatedAt = File.GetLastWriteTimeUtc(targetFile); } catch { }
                if (!Sessions.SetArchived(targetFile, true, updatedAt))
                {
                    RefreshUi(force: true);
                    return new HostCommandResult
                    {
                        Ok = false,
                        Action = "close_session",
                        Error = "archive_save_failed",
                        Key = foundKey,
                        Tag = tag,
                        Cwd = cwd,
                        SessionFile = targetFile,
                        ActiveKey = _activeKey,
                        OpenCount = Terminal.OpenKeys().Count(),
                    };
                }
                archivedState = true;
            }
            RefreshUi(force: true);

            return new HostCommandResult
            {
                Ok = true,
                Action = "close_session",
                Key = foundKey,
                Tag = tag,
                Cwd = cwd,
                SessionFile = targetFile,
                Archived = archivedState,
                ActiveKey = _activeKey,
                OpenCount = Terminal.OpenKeys().Count(),
            };
        }

        if (action == "archive_session")
        {
            var archive = req.Archive ?? true;
            string? resolvedFile = null;
            if (!string.IsNullOrWhiteSpace(req.SessionFile))
            {
                resolvedFile = Path.GetFullPath(req.SessionFile.Trim());
            }
            else if (!string.IsNullOrWhiteSpace(req.SessionId))
            {
                var targetId = req.SessionId.Trim();
                var matched = MatchSessionById(_loaded.SelectMany(w => w.Sessions).ToList(), targetId, out var ambiguous);
                if (ambiguous)
                    return new HostCommandResult { Ok = false, Action = "archive_session", Error = $"ambiguous_session_id: {targetId}" };
                if (matched is null)
                {
                    matched = MatchSessionById(Sessions.Load().SelectMany(w => w.Sessions).ToList(), targetId, out ambiguous);
                    if (ambiguous)
                        return new HostCommandResult { Ok = false, Action = "archive_session", Error = $"ambiguous_session_id: {targetId}" };
                }
                resolvedFile = matched?.File;
            }

            var foundKey = Terminal.FindKeyByTarget(req.Tag, req.Key, resolvedFile);
            if (foundKey is null && (!string.IsNullOrWhiteSpace(req.Tag)
                || (!string.IsNullOrWhiteSpace(req.Key) && !string.Equals(req.Key, resolvedFile, StringComparison.OrdinalIgnoreCase))))
                return new HostCommandResult { Ok = false, Action = action, Error = "target_changed" };
            string? liveTag = null;
            string? liveCwd = null;
            string? liveFile = null;
            if (foundKey is not null)
                Terminal.TryGetWindowInfo(foundKey, out liveTag, out liveCwd, out liveFile, out _, out _, out _);

            var targetFile = resolvedFile ?? liveFile;
            if (string.IsNullOrWhiteSpace(targetFile))
            {
                return new HostCommandResult { Ok = false, Action = "archive_session", Error = "session_not_found" };
            }

            var ownedByMcp = foundKey is not null
                ? Terminal.IsCreatedByMcp(foundKey)
                : Sessions.IsCreatedByMcp(targetFile);
            if (!ownedByMcp)
            {
                return new HostCommandResult
                {
                    Ok = false,
                    Action = "archive_session",
                    Error = "cannot_archive_user_session: only sessions created by MCP can be archived via MCP",
                    Key = foundKey,
                    Tag = liveTag,
                    Cwd = liveCwd,
                    SessionFile = targetFile,
                };
            }

            if (archive && foundKey is not null)
            {
                if (!await Terminal.CloseAndWaitAsync(foundKey))
                    return new HostCommandResult { Ok = false, Action = action, Error = "close_not_confirmed" };
                Sessions.MarkCreatedByMcp(targetFile);
                if (string.Equals(_activeKey, foundKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_activeFile, targetFile, StringComparison.OrdinalIgnoreCase))
                {
                    _activeKey = null;
                    _activeFile = null;
                    SetHeader("未打开会话", "");
                    ShowHint("会话已关闭并归档。");
                }
            }

            DateTime? updatedAt = null;
            try { if (File.Exists(targetFile)) updatedAt = File.GetLastWriteTimeUtc(targetFile); } catch { }
            if (!Sessions.SetArchived(targetFile, archive, updatedAt))
            {
                RefreshUi(force: true);
                return new HostCommandResult { Ok = false, Action = "archive_session", Error = "archive_save_failed", SessionFile = targetFile };
            }
            RefreshUi(force: true);

            return new HostCommandResult
            {
                Ok = true,
                Action = "archive_session",
                Key = foundKey,
                Tag = liveTag,
                Cwd = liveCwd,
                SessionFile = targetFile,
                Archived = archive,
                ActiveKey = _activeKey,
                OpenCount = Terminal.OpenKeys().Count(),
            };
        }

        return new HostCommandResult
        {
            Ok = false,
            Action = req.Action,
            Error = $"unsupported_action: {req.Action ?? ""}",
        };
    }

    private static SessionItem? MatchSessionById(List<SessionItem> sessions, string targetId, out bool ambiguous)
    {
        ambiguous = false;
        var exact = sessions.FirstOrDefault(s => string.Equals(s.Id, targetId, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        if (targetId.Length >= 8)
        {
            var suffixMatches = sessions
                .Where(s => s.Id.EndsWith(targetId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (suffixMatches.Count == 1) return suffixMatches[0];
            if (suffixMatches.Count > 1) ambiguous = true;
        }
        return null;
    }
}
