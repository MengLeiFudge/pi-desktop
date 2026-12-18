using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Threading;

namespace PiDesk;

internal sealed class BrokerClient(BrokerEndpoint endpoint, NamedPipeClientStream pipe, StreamReader reader, JsonElement items) : IDisposable
{
    private readonly Channel<string> _commands = Channel.CreateBounded<string>(2048);
    private Task? _sending;
    private volatile bool _disposed;
    internal BrokerEndpoint Endpoint => endpoint;
    internal JsonElement Items => items;
    internal bool Send(object message) => !_disposed && _commands.Writer.TryWrite(JsonSerializer.Serialize(message));

    internal void Start(Dispatcher dispatcher, Action<JsonElement, string> dispatch, Action<BrokerClient> disconnected)
    {
        _sending = Task.Run(async () =>
        {
            try
            {
                await foreach (var line in _commands.Reader.ReadAllAsync())
                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException) { pipe.Dispose(); }
        });
        _ = Task.Run(async () =>
        {
            try
            {
                using (reader)
                {
                    while (!_disposed && await reader.ReadLineAsync() is { } line)
                    {
                        using var doc = JsonDocument.Parse(line);
                        await dispatcher.InvokeAsync(() => { if (!_disposed) dispatch(doc.RootElement, line); }, DispatcherPriority.Input);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or JsonException or OperationCanceledException)
            {
                if (!_disposed) TerminalWindow.Log($"终端连接异常。{ex.Message}");
            }
            finally
            {
                _commands.Writer.TryComplete();
                if (!_disposed && !dispatcher.HasShutdownStarted)
                    _ = dispatcher.BeginInvoke(() => { if (!_disposed) disconnected(this); });
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _commands.Writer.TryComplete();
        _sending?.Wait(1000);
        pipe.Dispose();
    }
}
