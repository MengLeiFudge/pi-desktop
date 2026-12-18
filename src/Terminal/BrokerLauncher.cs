using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PiDesk;

internal sealed record BrokerEndpoint(string Name, string Token, string? Version)
{
    private static string RuntimeRoot => Path.Combine(App.Storage, "broker");

    // 第一个地址属于当前构建。旧版使用不带版本号的管道，只尝试接回，不启动旧程序。
    internal static List<BrokerEndpoint> Discover()
    {
        Directory.CreateDirectory(RuntimeRoot);
        var path = Path.Combine(App.Storage, "broker.key");
        if (!File.Exists(path))
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            File.Move(tmp, path);
        }
        var token = File.ReadAllText(path);
        if (token.Length != 64) throw new IOException("终端服务密钥无效。");
        var prefix = "PiDesk-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..32];
        var current = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "broker.sha256")).Trim();
        if (!Valid(current)) throw new IOException("终端服务版本文件无效。");
        var endpoints = new List<BrokerEndpoint> { new(prefix + "-" + current, token, current), new(prefix, token, null) };
        foreach (var dir in Directory.EnumerateDirectories(RuntimeRoot))
        {
            var version = Path.GetFileName(dir).ToLowerInvariant();
            if (Valid(version) && version != current) endpoints.Add(new(prefix + "-" + version, token, version));
        }
        return endpoints;

        static bool Valid(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
    }

    private string PrepareBroker()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "terminal");
        var target = Path.Combine(RuntimeRoot, Version!);
        var script = Path.Combine(target, "broker.mjs");
        if (File.Exists(script)) return script;
        // 从独立版本目录运行，避免原生模块占用待替换的发布目录。
        var stage = target + "." + Guid.NewGuid().ToString("N");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(stage, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
        Directory.Move(stage, target);
        return script;
    }

    internal async Task<BrokerClient?> ConnectAsync(bool launch)
    {
        var pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            try { pipe.Connect(0); }
            catch (TimeoutException)
            {
                if (!launch) { pipe.Dispose(); return null; }
                var script = PrepareBroker();
                var start = new ProcessStartInfo(Shell.ResolveNode() ?? "node.exe")
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(script)!,
                    ArgumentList = { script, App.Storage, Name, Version! },
                };
                using var proc = Process.Start(start) ?? throw new IOException("无法启动终端服务。");
                await pipe.ConnectAsync(8000);
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { op = "hello", token = Token, protocol = 1 }) + "\n"), timeout.Token);
            var reader = new StreamReader(pipe, Encoding.UTF8, false, 32768, leaveOpen: true);
            using var list = JsonDocument.Parse(await reader.ReadLineAsync(timeout.Token) ?? throw new IOException("终端服务拒绝连接。"));
            var root = list.RootElement;
            if (Version != null && (root.GetProperty("protocol").GetInt32() != 1 || root.GetProperty("version").GetString() != Version))
                throw new IOException("终端服务版本与管道不匹配。");
            return new BrokerClient(this, pipe, reader, root.GetProperty("items").Clone());
        }
        catch { pipe.Dispose(); throw; }
    }
}
