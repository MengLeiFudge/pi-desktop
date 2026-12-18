using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PiDesk;

public static partial class Sessions
{
    private const int HeadBytes = 16 * 1024;
    private const int HeadFallbackBytes = 64 * 1024;
    private const int TailBytes = 16 * 1024;

    private static readonly Regex NameSuffix = new(@"\s*·\s*[0-9A-Za-z-]+$", RegexOptions.Compiled);
    private static readonly Regex Ellipsis = new(@"[…]+$", RegexOptions.Compiled);
    private static readonly Regex Tags = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    public static SessionItem? DescribeSingle(string file)
    {
        lock (Sync)
        {
            try { return Describe(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    public static bool HasValidSessionHeader(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var firstLine = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(firstLine)) return false;
            var trimmed = firstLine.Trim();
            if (!trimmed.Contains("\"session\"", StringComparison.Ordinal)) return false;
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && Text(root, "type") == "session"
                && Text(root, "id") is { Length: > 0 };
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string ExtractSessionIdFromFileName(string file)
    {
        var stem = Path.GetFileNameWithoutExtension(file);
        var underscore = stem.LastIndexOf('_');
        return underscore >= 0 && underscore + 1 < stem.Length ? stem[(underscore + 1)..] : stem;
    }

    /// 当会话文件缺少首行 {"type":"session"} 头时（例如大文件被裁剪/移走后旧进程继续追加写入），
    /// 从目录名 `--D--project-shapez-MLJ_Shapez_Mods--` 还原工作区路径（优先按磁盘真实目录分段匹配）。
    private static string? ResolveFallbackCwd(string sessionFile)
    {
        var dirName = Path.GetFileName(Path.GetDirectoryName(sessionFile));
        if (string.IsNullOrEmpty(dirName) || !dirName.StartsWith("--", StringComparison.Ordinal) || !dirName.EndsWith("--", StringComparison.Ordinal))
            return null;
        var inner = dirName[2..^2];
        if (inner.Length < 3 || !char.IsLetter(inner[0]) || inner[1] != '-' || inner[2] != '-')
            return null;

        var root = $"{char.ToUpperInvariant(inner[0])}:\\";
        var rest = inner[3..];
        if (rest.Length == 0) return root;

        var tokens = rest.Split('-');
        return MatchExistingPath(root, tokens, 0) ?? Path.Combine(root, string.Join(Path.DirectorySeparatorChar, tokens));
    }

    private static string? MatchExistingPath(string currentDir, string[] tokens, int index)
    {
        if (index >= tokens.Length)
            return Directory.Exists(currentDir) ? currentDir : null;

        // 优先尝试含连字符的较长目录名（如 pi-desktop），再回退到短分段。
        for (var end = tokens.Length; end > index; end--)
        {
            var segment = string.Join("-", tokens, index, end - index);
            if (segment.Length == 0) continue;
            var candidate = Path.Combine(currentDir, segment);
            if (!Directory.Exists(candidate)) continue;
            var resolved = MatchExistingPath(candidate, tokens, end);
            if (resolved is not null) return resolved;
        }
        return null;
    }

    private static SessionItem? Describe(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists) return null;

        SessionItem? previousItem = null;
        if (Cache.TryGetValue(file, out var cached))
        {
            previousItem = cached.Item;
            if (cached.Length == info.Length && cached.Mtime == info.LastWriteTimeUtc)
            {
                return cached.Item;
            }
            if (info.Length > cached.Length && !string.IsNullOrEmpty(cached.Item.Detail))
            {
                var (updatedCached, consumedLength) = DescribeAppended(file, info, cached.Length, cached.Item);
                if (consumedLength != cached.Length || !Equals(updatedCached, cached.Item))
                {
                    Cache[file] = (consumedLength, info.LastWriteTimeUtc, updatedCached);
                    _indexDirty = true;
                    if (!SameVisible(cached.Item, updatedCached)) BumpDataVersion();
                }
                return updatedCached;
            }
        }

        var headLen = (int)Math.Min(HeadBytes, info.Length);
        var (header, first, headName, headText) = ReadHeadSummary(file, headLen);
        if (first.Length == 0 && info.Length > headLen)
        {
            // 少数会话首行或系统消息超过 16KB 时，仅针对该文件补读到 64KB。
            headLen = (int)Math.Min(HeadFallbackBytes, info.Length);
            (header, first, headName, headText) = ReadHeadSummary(file, headLen);
        }
        var cwd = header?.Cwd is { Length: > 0 } headerCwd ? headerCwd : ResolveFallbackCwd(file);
        if (string.IsNullOrEmpty(cwd)) return null;

        string name;
        string lastMessageAt;
        string lastTimestamp;
        string lastUserText;
        if (info.Length > headLen)
        {
            (name, lastMessageAt, lastTimestamp, lastUserText) = ReadTailSummary(file, info.Length);
        }
        else
        {
            // 小文件已完整读入 headText，直接倒扫尾部提取最新 session_info 和最后消息时间，无需二次磁盘读取。
            (name, lastMessageAt, lastTimestamp, lastUserText) = ParseTailSummaryText(headText, dropFirstLine: false);
        }

        // 绝不做几十 MB 的文件正文回扫：仅依次检查尾部窗口 → 本地名字缓存 → 文件头。
        var stampPrefix = info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|";
        if (name.Length > 0)
        {
            RememberName(file, stampPrefix + name);
        }
        else if (Names.TryGetValue(file, out var cachedEntry))
        {
            var sep = cachedEntry.IndexOf('|');
            var cachedName = sep > 0 ? cachedEntry[(sep + 1)..] : cachedEntry;
            if (cachedName.Length > 0) name = cachedName;
        }

        if (name.Length == 0 && headName.Length > 0)
            name = headName;

        if (first.Length == 0) first = lastUserText;
        var label = NameSuffix.Replace(name, "").Trim();
        // Pi 自己起的名字就是首句截断，跟下面的首句重复，这种就留空只显示首句。
        var stem = Ellipsis.Replace(label, "").Trim();
        var displayName = stem.Length > 0 && first.StartsWith(stem, StringComparison.Ordinal) ? "" : label;

        var activeStamp = lastMessageAt.Length > 0 ? lastMessageAt : lastTimestamp;
        var updated = DateTime.TryParse(activeStamp, out var stampTime)
            ? stampTime.ToLocalTime()
            : info.LastWriteTime;

        var caption = label.Length > 0 ? label : first.Length > 0 ? Truncate(first, 48) : Path.GetFileNameWithoutExtension(file);
        var item = new SessionItem
        {
            File = file,
            Id = header?.Id ?? ExtractSessionIdFromFileName(file),
            Cwd = cwd,
            Title = displayName,
            Detail = Truncate(first, 200),
            Caption = caption,
            UpdatedAt = updated,
        };
        Cache[file] = (info.Length, info.LastWriteTimeUtc, item);
        _indexDirty = true;
        if (previousItem is null || !SameVisible(previousItem, item)) BumpDataVersion();
        return item;
    }

    private static (SessionItem Item, long ConsumedLength) DescribeAppended(string file, FileInfo info, long cachedLength, SessionItem cachedItem)
    {
        var deltaStart = Math.Max(cachedLength, info.Length - 65536);
        var (rawBytes, byteBefore) = ReadBytesWithPrev(file, deltaStart, (int)(info.Length - deltaStart));
        var lastLf = Array.LastIndexOf(rawBytes, (byte)'\n');
        var consumedLength = lastLf >= 0 ? deltaStart + lastLf + 1 : cachedLength;
        var decodeLen = lastLf >= 0 ? lastLf + 1 : rawBytes.Length;
        var text = Encoding.UTF8.GetString(rawBytes, 0, decodeLen);
        var lines = text.Split('\n');
        var scanForInfo = text.Contains("\"session_info\"", StringComparison.Ordinal);
        var minIndex = deltaStart > 0 && byteBefore != (byte)'\n' ? 1 : 0;

        var lastMessageAt = "";
        var lastTimestamp = "";
        var foundName = "";
        var hasSessionInfo = false;

        for (var index = lines.Length - 1; index >= minIndex; index -= 1)
        {
            var trimmed = lines[index].Trim();
            if (trimmed.Length == 0) continue;
            var maybeInfo = scanForInfo && trimmed.Contains("\"session_info\"", StringComparison.Ordinal);
            var maybeTimestamp = trimmed.Contains("\"timestamp\"", StringComparison.Ordinal);
            if (!maybeInfo && !maybeTimestamp) continue;

            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var type = Text(root, "type") ?? "";
                if (maybeTimestamp && lastMessageAt.Length == 0 && Text(root, "timestamp") is { Length: > 0 } stamp)
                {
                    if (lastTimestamp.Length == 0) lastTimestamp = stamp;
                    if (type == "message") lastMessageAt = stamp;
                }
                if (maybeInfo && !hasSessionInfo && type == "session_info" && Text(root, "name") is { Length: > 0 } nameWritten)
                {
                    hasSessionInfo = true;
                    foundName = nameWritten;
                }
                if (lastMessageAt.Length > 0 && (!scanForInfo || hasSessionInfo)) break;
            }
            catch (JsonException)
            {
                // 半条记录或未写完的行，跳过
            }
        }

        // 只在检测到真实 message 时间戳时推进 UpdatedAt（避免单独写 session_info 误触发自动解归档）。
        var activeStamp = lastMessageAt.Length > 0 ? lastMessageAt : "";
        var updated = activeStamp.Length > 0 && DateTime.TryParse(activeStamp, out var stampTime)
            ? stampTime.ToLocalTime()
            : cachedItem.UpdatedAt;

        var displayName = cachedItem.Title;
        var caption = cachedItem.Caption;
        if (hasSessionInfo)
        {
            var label = NameSuffix.Replace(foundName, "").Trim();
            var stem = Ellipsis.Replace(label, "").Trim();
            displayName = stem.Length > 0 && cachedItem.Detail.StartsWith(stem, StringComparison.Ordinal) ? "" : label;
            if (label.Length > 0) caption = label;
            var stampPrefix = info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|";
            RememberName(file, stampPrefix + foundName);
        }

        var item = new SessionItem
        {
            File = cachedItem.File,
            Id = cachedItem.Id,
            Cwd = cachedItem.Cwd,
            Title = displayName,
            Detail = cachedItem.Detail,
            Caption = caption,
            UpdatedAt = updated,
        };
        return (item, consumedLength);
    }

    private static (byte[] Data, int ByteBefore) ReadBytesWithPrev(string file, long start, int length)
    {
        if (length <= 0) return (Array.Empty<byte>(), -1);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
        var byteBefore = -1;
        if (start > 0)
        {
            stream.Seek(start - 1, SeekOrigin.Begin);
            byteBefore = stream.ReadByte();
        }
        else
        {
            stream.Seek(0, SeekOrigin.Begin);
        }
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = stream.Read(buffer, read, length - read);
            if (count <= 0) break;
            read += count;
        }
        if (read < length) Array.Resize(ref buffer, read);
        return (buffer, byteBefore);
    }

    /// 快速扫头部：拿到 session 头、首条用户消息和头部名字就提前停止，不解析其余无关 JSON 行。
    private static (Record? Header, string FirstUser, string HeadName, string RawText) ReadHeadSummary(string file, int length)
    {
        var text = ReadRange(file, 0, length);
        var lines = text.Split('\n');
        Record? header = null;
        var firstUser = "";
        var headName = "";
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var wantSession = header is null && line.Contains("\"session\"", StringComparison.Ordinal);
            var wantInfo = headName.Length == 0 && line.Contains("\"session_info\"", StringComparison.Ordinal);
            var wantUser = firstUser.Length == 0 && line.Contains("\"user\"", StringComparison.Ordinal);
            if (!wantSession && !wantInfo && !wantUser) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var rec = Read(doc.RootElement);
                if (header is null && rec.Type == "session") header = rec;
                else if (headName.Length == 0 && rec.Type == "session_info" && rec.Name is { Length: > 0 } n) headName = n;
                else if (firstUser.Length == 0 && rec.Type == "message" && rec.Role == "user" && rec.Text is { Length: > 0 } t) firstUser = t;
                if (header is not null && firstUser.Length > 0 && headName.Length > 0) break;
            }
            catch (JsonException)
            {
                // 半条或写坏的行，跳过
            }
        }
        return (header, firstUser, headName, text);
    }

    /// 单次固定上限倒扫尾部：只解析最后几条含 timestamp / session_info 的行，拿到即停。
    private static (string Name, string LastMessageAt, string LastTimestamp, string LastUserText) ReadTailSummary(string file, long size)
    {
        var length = (int)Math.Min(TailBytes, size);
        var start = size - length;
        var text = ReadRange(file, start, length);
        return ParseTailSummaryText(text, dropFirstLine: start > 0);
    }

    private static (string Name, string LastMessageAt, string LastTimestamp, string LastUserText) ParseTailSummaryText(string text, bool dropFirstLine)
    {
        var lines = text.Split('\n');
        var minIndex = dropFirstLine ? 1 : 0;
        var hasInfoToken = text.Contains("\"session_info\"", StringComparison.Ordinal);

        var name = "";
        var lastMessageAt = "";
        var lastTimestamp = "";
        var lastUserText = "";
        for (var index = lines.Length - 1; index >= minIndex; index -= 1)
        {
            var line = lines[index].Trim();
            if (line.Length == 0) continue;
            var wantInfo = hasInfoToken && name.Length == 0 && line.Contains("\"session_info\"", StringComparison.Ordinal);
            var wantStamp = lastMessageAt.Length == 0 && line.Contains("\"timestamp\"", StringComparison.Ordinal);
            if (!wantInfo && !wantStamp) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var rec = Read(doc.RootElement);
                if (lastTimestamp.Length == 0 && rec.Timestamp is { Length: > 0 } anyStamp) lastTimestamp = anyStamp;
                if (lastMessageAt.Length == 0 && rec.Type == "message" && rec.Timestamp is { Length: > 0 } stamp) lastMessageAt = stamp;
                if (lastUserText.Length == 0 && rec.Type == "message" && rec.Role == "user" && rec.Text is { Length: > 0 } uText) lastUserText = uText;
                if (name.Length == 0 && rec.Type == "session_info" && rec.Name is { Length: > 0 } written) name = written;
                if (lastMessageAt.Length > 0 && (!hasInfoToken || name.Length > 0)) break;
            }
            catch (JsonException)
            {
                // 半条或写坏的行，跳过
            }
        }
        return (name, lastMessageAt, lastTimestamp, lastUserText);
    }

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length] + "…";

    private static string ReadRange(string file, long start, int length)
    {
        if (length <= 0) return "";
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
        stream.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = stream.Read(buffer, read, length - read);
            if (count <= 0) break;
            read += count;
        }
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    private static Record Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return new Record("", null, null, null, null, null, null);
        var type = Text(root, "type") ?? "";
        string? role = null;
        string? message = null;
        if (root.TryGetProperty("message", out var body) && body.ValueKind == JsonValueKind.Object)
        {
            role = Text(body, "role");
            message = role == "user" ? UserText(body) : null;
        }
        return new Record(type, Text(root, "timestamp"), Text(root, "name"), role, message, Text(root, "cwd"), Text(root, "id"));
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static string RecentConversation(string file)
    {
        var size = new FileInfo(file).Length;
        var length = (int)Math.Min(4 * 1024 * 1024, size);
        var tail = ReadRange(file, size - length, length);
        var entries = new Stack<string>();
        var chars = 0;
        foreach (var line in tail.Split('\n').Reverse())
        {
            if (entries.Count >= 100 || chars >= 100_000) break;
            if (!line.Contains("\"message\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || Text(root, "type") != "message"
                    || !root.TryGetProperty("message", out var body) || body.ValueKind != JsonValueKind.Object) continue;
                var role = Text(body, "role");
                if (role is not ("user" or "assistant") || MessageText(body) is not { Length: > 0 } text) continue;
                if (text.Length > 100_000 - chars) text = "…" + text[^(100_000 - chars)..];
                entries.Push((role == "user" ? "你" : "Pi") + "\n" + text.Trim());
                chars += text.Length;
            }
            catch (JsonException) { } // 末行可能还没写完，首行可能只读到后半段。
        }
        return entries.Count == 0 ? "最近的会话记录中还没有可显示的文字。" : string.Join("\n\n", entries);
    }

    private static string? MessageText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return null;
        string raw;
        if (content.ValueKind == JsonValueKind.String)
        {
            raw = content.GetString() ?? "";
        }
        else if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object && Text(part, "type") == "text" && Text(part, "text") is { } text)
                {
                    parts.Add(text);
                }
            }
            raw = string.Join(" ", parts);
        }
        else
        {
            return null;
        }

        return raw;
    }

    private static string? UserText(JsonElement message)
    {
        if (MessageText(message) is not { } raw) return null;
        var stripped = Spaces.Replace(Tags.Replace(raw, " "), " ").Trim();
        return stripped.Length == 0 ? null : stripped;
    }

    private sealed record Record(string Type, string? Timestamp, string? Name, string? Role, string? Text, string? Cwd, string? Id);
}
