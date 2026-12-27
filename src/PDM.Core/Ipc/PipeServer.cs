using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace PDM.Core.Ipc;

/// <summary>
/// Local IPC endpoint. The pipe's ACL allows only the current Windows user and denies network logons,
/// so websites, other users and remote machines cannot reach it. There is no TCP port.
/// </summary>
public sealed class PipeServer : IDisposable
{
    private readonly string _name;
    private readonly Func<byte[], Stream, CancellationToken, Task<byte[]?>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private bool _first = true;

    /// <param name="handler">Gets a request and returns the answer; or it keeps the whole connection for itself until it is
    /// done with it (it gets the stream for that) and returns null.</param>
    public PipeServer(string name, Func<byte[], Stream, CancellationToken, Task<byte[]?>> handler)
    {
        _name = name;
        _handler = handler;
    }

    public bool Running { get; private set; }

    public static PipeSecurity CreateSecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("No user SID.");
        var ps = new PipeSecurity();
        // Clients (PipeOptions.CurrentUserOnly) compare the pipe owner with the token's default owner, which is
        // the user normally but BUILTIN\Administrators in an elevated process. Use the same value.
        ps.SetOwner(identity.Owner ?? user);
        ps.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance | PipeAccessRights.Synchronize, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return ps;
    }

    private NamedPipeServerStream CreateInstance()
    {
        var options = PipeOptions.Asynchronous | PipeOptions.WriteThrough;
        if (_first) options |= PipeOptions.FirstPipeInstance; // fail if someone else already created this name
        var s = NamedPipeServerStreamAcl.Create(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, options, 64 * 1024, 64 * 1024, CreateSecurity());
        _first = false;
        return s;
    }

    public void Start()
    {
        NamedPipeServerStream first;
        try
        {
            first = CreateInstance();
        }
        catch (Exception ex)
        {
            Log.Error("IPC pipe could not be created (name in use?)", ex);
            return;
        }
        Running = true;
        _ = AcceptLoopAsync(first);
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream next)
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            var server = next;
            try
            {
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                server.Dispose();
                break;
            }
            catch (Exception ex)
            {
                Log.Error("IPC accept failed", ex);
                server.Dispose();
                await Task.Delay(500, CancellationToken.None).ConfigureAwait(false);
                try { next = CreateInstance(); } catch { break; }
                continue;
            }
            try { next = CreateInstance(); }
            catch (Exception ex)
            {
                Log.Error("IPC instance failed", ex);
                _ = ServeAsync(server, token);
                break;
            }
            _ = ServeAsync(server, token);
        }
        Running = false;
    }

    private async Task ServeAsync(NamedPipeServerStream server, CancellationToken token)
    {
        using (server)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(60)); // a handler that keeps the connection is not bound to it
            try
            {
                while (server.IsConnected)
                {
                    var request = await PipeFraming.ReadAsync(server, timeout.Token).ConfigureAwait(false);
                    if (request == null) break;
                    byte[]? response;
                    try { response = await _handler(request, server, token).ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        Log.Error("IPC handler failed", ex);
                        response = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"internal\"}");
                    }
                    if (response == null) break;
                    await PipeFraming.WriteAsync(server, response, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or EndOfStreamException)
            {
            }
        }
    }

    /// <summary>
    /// For a request after which only one side may go on: the browser drops its download when PDM says yes, and keeps it when no
    /// answer comes in time. So a yes counts only when the other end was still there to get it.
    /// </summary>
    /// <param name="answer">Does the work, however long that takes.</param>
    /// <param name="delivered">Hears whether the answer got there; false: the other side goes on without PDM.</param>
    public static async Task HandOverAsync(Stream client, Func<Task<byte[]>> answer, Func<bool, Task> delivered, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // It sends nothing more: this ends when it goes away.
        var gone = client.ReadAsync(new byte[1], stop.Token).AsTask();
        try
        {
            var bytes = await answer().ConfigureAwait(false);
            var there = !gone.IsCompleted;
            if (there)
            {
                try { await PipeFraming.WriteAsync(client, bytes, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { there = false; }
            }
            await delivered(there).ConfigureAwait(false);
            if (there) await Task.WhenAny(gone, Task.Delay(5000, ct)).ConfigureAwait(false); // it reads the answer, then closes
        }
        finally
        {
            stop.Cancel();
            try { await gone.ConfigureAwait(false); } catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        }
    }

    /// <summary>May be called more than once.</summary>
    public void Dispose()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        _cts.Dispose();
    }
}

public static class PipeClient
{
    /// <summary>Sends one request and waits for the answer. CurrentUserOnly makes .NET verify the pipe is owned by this user.</summary>
    public static async Task<byte[]?> SendAsync(string name, byte[] request, TimeSpan connectTimeout, CancellationToken ct = default)
    {
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync((int)connectTimeout.TotalMilliseconds, ct).ConfigureAwait(false);
        await PipeFraming.WriteAsync(client, request, ct).ConfigureAwait(false);
        return await PipeFraming.ReadAsync(client, ct).ConfigureAwait(false);
    }
}
