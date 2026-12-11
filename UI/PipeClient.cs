using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FanPilot.Core;
using FanPilot.Service;

namespace FanPilot.UI;

/// <summary>Keeps one connection to the service's pipe and reconnects when it drops.</summary>
internal sealed class PipeClient : IDisposable
{
    static readonly UTF8Encoding Utf8 = new(false);
    readonly SemaphoreSlim gate = new(1, 1);
    NamedPipeClientStream? pipe;
    StreamReader? reader;
    StreamWriter? writer;

    public async Task<StatusDto?> SendAsync(IpcRequest request)
    {
        await gate.WaitAsync();
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (pipe == null || !pipe.IsConnected)
                    {
                        Close();
                        pipe = new NamedPipeClientStream(".", PipeServer.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                        await pipe.ConnectAsync(400);
                        reader = new StreamReader(pipe, Utf8, false, 4096, leaveOpen: true);
                        writer = new StreamWriter(pipe, Utf8, 4096, leaveOpen: true) { AutoFlush = true };
                    }
                    await writer!.WriteLineAsync(JsonSerializer.Serialize(request, Json.Options));
                    using var cts = new CancellationTokenSource(3000);
                    var line = await reader!.ReadLineAsync(cts.Token) ?? throw new IOException("Service closed the connection");
                    return JsonSerializer.Deserialize<StatusDto>(line, Json.Options);
                }
                catch (TimeoutException)
                {
                    Close();
                    return null;   // nothing listening; don't wait a second time
                }
                catch (Exception)
                {
                    Close();
                }
            }
            return null;
        }
        finally { gate.Release(); }
    }

    /// <summary>Drops the connection so the next request reconnects (after a service restart).</summary>
    public void Reset()
    {
        if (!gate.Wait(0)) return;
        try { Close(); } finally { gate.Release(); }
    }

    void Close()
    {
        try { reader?.Dispose(); } catch { }
        try { writer?.Dispose(); } catch { }
        try { pipe?.Dispose(); } catch { }
        reader = null;
        writer = null;
        pipe = null;
    }

    public void Dispose() => Reset();
}
