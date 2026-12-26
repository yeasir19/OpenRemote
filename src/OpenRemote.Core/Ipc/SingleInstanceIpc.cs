using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace OpenRemote.Core.Ipc;

/// <summary>
/// Named-pipe IPC scoped to the current Windows user for single-instance activation and CLI control.
/// </summary>
public sealed class SingleInstanceIpc : IDisposable
{
    public const string DefaultPipeName = "OpenRemote.InstancePipe.v1";
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    private readonly string _pipeName;
    private readonly Func<string, Task<string>> _handler;
    private CancellationTokenSource? _cts;
    private Task? _serverTask;

    public SingleInstanceIpc(Func<string, Task<string>> handler, string pipeName = DefaultPipeName)
    {
        _handler = handler;
        _pipeName = pipeName;
    }

    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        _serverTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private NamedPipeServerStream CreateSecuredServer()
    {
        var security = new PipeSecurity();
        var user = WindowsIdentity.GetCurrent().User;
        if (user != null)
        {
            security.AddAccessRule(new PipeAccessRule(
                user,
                PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
                AccessControlType.Allow));
        }

        return NamedPipeServerStreamAcl.Create(
            _pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 4096,
            outBufferSize: 4096,
            pipeSecurity: security);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = CreateSecuredServer();
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(server, Utf8NoBom, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                using var writer = new StreamWriter(server, Utf8NoBom, leaveOpen: true) { AutoFlush = true };

                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(3000);
                var cmd = await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false) ?? "SHOW";
                var response = await _handler(cmd.Trim()).ConfigureAwait(false);
                await writer.WriteLineAsync(response).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (!ct.IsCancellationRequested)
                    await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }

    public static async Task<string?> TrySendAsync(string command, string pipeName = DefaultPipeName, int timeoutMs = 1500)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(cts.Token).ConfigureAwait(false);
            using var writer = new StreamWriter(client, Utf8NoBom, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Utf8NoBom, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            await writer.WriteLineAsync(command).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);
            return await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
    }
}
