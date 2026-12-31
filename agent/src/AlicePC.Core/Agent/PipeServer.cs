using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AlicePC.Config;
using AlicePC.SystemIntegration;

namespace AlicePC.Agent;

/// <summary>
/// Named pipe server hosted by the service (and by the dev console host). The pipe ACL is built by
/// <see cref="CreatePipeSecurity"/>: SYSTEM, Administrators and the creating account get FullControl;
/// interactive users (INTERACTIVE) get read/write so the non-elevated tray can query status and apply
/// settings; NETWORK and ANONYMOUS LOGON are explicitly denied (the pipe is not usable over SMB/remote logons).
/// Other principals have no access. The tray/CLI additionally verify the server process (see PipeClient).
/// </summary>
public sealed class PipeServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly Func<PipeRequest, Task<PipeResponse>> _handler;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public PipeServer(string pipeName, Func<PipeRequest, Task<PipeResponse>> handler, ILogger log)
    {
        _pipeName = pipeName;
        _handler = handler;
        _log = log;
    }

    public string PipeName => _pipeName;

    public void Start()
    {
        // Dedicated thread: accepting tray connections must not depend on thread-pool availability.
        _loop = Task.Factory.StartNew(
            () => AcceptLoopAsync(_cts.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    public async Task StopAsync()
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // ignore
        }

        if (_loop != null)
        {
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreatePipe();
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var connected = server;
                server = null;
                _ = Task.Run(() => HandleConnectionAsync(connected, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                _log.Error($"PIPE accept failed: {ex.GetType().Name}: {ex.Message}");
                try
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// DACL for the agent pipe: SYSTEM, Administrators and the creating account (LocalSystem in the service)
    /// have FullControl; only INTERACTIVE logons (the tray in a user session) get ReadWrite. NETWORK and
    /// ANONYMOUS LOGON are explicitly denied, so the pipe is not usable over SMB/remote logons even if the
    /// pipe namespace is reachable; all other principals get no access. Any interactive user of this PC can
    /// read status, change settings and trigger actions — there are no secrets in the pipe (documented).
    /// </summary>
    public static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        // The creating account must keep FullControl: creating additional server instances of an existing
        // pipe requires FILE_CREATE_PIPE_INSTANCE on the pipe. In the service the creator is LocalSystem
        // (already FullControl); in the dev console/tests it is the logged-on user.
        try
        {
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser != null)
            {
                security.AddAccessRule(new PipeAccessRule(currentUser, PipeAccessRights.FullControl, AccessControlType.Allow));
            }
        }
        catch
        {
            // best effort; LocalSystem/Administrators rules below still cover the service
        }

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        // The tray runs in an interactive user session; it only needs to read status and send requests.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        // Explicitly reject remote/network and anonymous logons (defence in depth; they have no allow ACE).
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AnonymousSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Deny));
        return security;
    }

    private NamedPipeServerStream CreatePipe()
    {
        try
        {
            return NamedPipeServerStreamAcl.Create(
                _pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                0,
                CreatePipeSecurity());
        }
        catch (Exception ex)
        {
            _log.Warn($"PIPE ACL setup failed ({ex.GetType().Name}: {ex.Message}); using default pipe security");
            return new NamedPipeServerStream(
                _pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        using (server)
        {
            try
            {
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 8192, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), 8192, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

                var line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
                PipeResponse response;
                if (string.IsNullOrWhiteSpace(line))
                {
                    response = PipeResponse.Fail(PipeProtocol.ErrBadRequest, "empty request");
                }
                else
                {
                    PipeRequest? request = null;
                    try
                    {
                        request = JsonSerializer.Deserialize<PipeRequest>(line, ConfigJson.Compact);
                    }
                    catch (JsonException ex)
                    {
                        _log.Warn($"PIPE bad request: {ex.Message}");
                    }

                    if (request == null || string.IsNullOrWhiteSpace(request.Cmd))
                    {
                        response = PipeResponse.Fail(PipeProtocol.ErrBadRequest, "invalid request");
                    }
                    else
                    {
                        try
                        {
                            response = await _handler(request).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _log.Error($"PIPE handler error cmd={request.Cmd}: {ex.GetType().Name}: {ex.Message}");
                            response = PipeResponse.Fail(PipeProtocol.ErrInternal, ex.Message);
                        }
                    }
                }

                var json = JsonSerializer.Serialize(response, ConfigJson.Compact);
                await writer.WriteLineAsync(json).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or TimeoutException)
            {
                // Client disconnected or timed out; nothing to do.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
