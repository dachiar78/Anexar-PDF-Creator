using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using AnexarPdf.Core.Configuration;
using AnexarPdf.Core.Ipc;
using AnexarPdf.Core.Logging;
using AnexarPdf.Service.Interop;

namespace AnexarPdf.Service.Ipc;

public sealed class JobPipeBroker : IDisposable
{
    private sealed class ConnectedAgent : IDisposable
    {
        public required string ConnectionId { get; init; }
        public required int SessionId { get; init; }
        public required string UserName { get; init; }
        public required NamedPipeServerStream Pipe { get; init; }
        public SemaphoreSlim IoLock { get; } = new(1, 1);

        public void Dispose()
        {
            IoLock.Dispose();
            Pipe.Dispose();
        }
    }

    private readonly RotatingFileLogger _logger;
    private readonly SessionLauncher _sessionLauncher;
    private readonly ConcurrentDictionary<string, ConnectedAgent> _agents = new();
    private readonly ConcurrentQueue<PrintJobNotification> _pendingJobs = new();
    private readonly SemaphoreSlim _flushLock = new(1, 1);

    public JobPipeBroker(RotatingFileLogger logger, SessionLauncher sessionLauncher)
    {
        _logger = logger;
        _sessionLauncher = sessionLauncher;
    }

    public async Task RunPipeAcceptLoopAsync(CancellationToken cancellationToken)
    {
        _logger.Info($"Servidor Named Pipe escuchando en \\\\.\\pipe\\{AppConstants.PipeName}");

        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? serverPipe = null;
            try
            {
                serverPipe = CreateHardenedPipeServer();
                await serverPipe.WaitForConnectionAsync(cancellationToken);

                var acceptedPipe = serverPipe;
                serverPipe = null;
                _ = Task.Run(() => HandleAgentConnectionAsync(acceptedPipe, cancellationToken), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                serverPipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                serverPipe?.Dispose();
                _logger.Error("Error aceptando conexion Named Pipe.", ex);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
    }

    public async Task DispatchJobAsync(PrintJobNotification job, CancellationToken cancellationToken)
    {
        var targetAgent = FindBestAgent(job.SubmittedByUser);

        if (targetAgent is null)
        {
            _logger.Info($"No hay agente conectado para el trabajo {job.JobId}. Intentando iniciar agente en sesion interactiva.");
            if (_sessionLauncher.TryLaunchAgentInSession(job.SubmittedByUser))
            {
                targetAgent = await WaitForAgentAsync(job.SubmittedByUser, TimeSpan.FromSeconds(8), cancellationToken);
            }
        }

        if (targetAgent is not null && await TrySendJobToAgentAsync(targetAgent, job, cancellationToken))
        {
            return;
        }

        _pendingJobs.Enqueue(job);
        _logger.Warn($"Trabajo {job.JobId} encolado en espera de un agente interactivo disponible.");
    }

    private async Task HandleAgentConnectionAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        string connectionId = Guid.NewGuid().ToString("N");
        ConnectedAgent? agent = null;

        try
        {
            using var regCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            regCts.CancelAfter(TimeSpan.FromSeconds(10));

            var registration = await PipeMessageFraming.ReadAsync<AgentRegistrationMessage>(pipe, regCts.Token);
            if (registration is null)
            {
                pipe.Dispose();
                return;
            }

            agent = new ConnectedAgent
            {
                ConnectionId = connectionId,
                SessionId = registration.SessionId,
                UserName = SessionLauncher.StripDomain(registration.UserName) ?? string.Empty,
                Pipe = pipe
            };

            _agents[connectionId] = agent;
            _logger.Info($"Agente registrado: Usuario='{agent.UserName}', Sesion={agent.SessionId}, PID={registration.ProcessId}.");

            await FlushPendingJobsAsync(cancellationToken);

            // Mantiene el canal supervisado hasta que el agente cierre conexion
            while (pipe.IsConnected && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.Warn($"Conexion de agente {connectionId} finalizada: {ex.Message}");
        }
        finally
        {
            if (_agents.TryRemove(connectionId, out var removed))
            {
                _logger.Info($"Agente desconectado: Usuario='{removed.UserName}', Sesion={removed.SessionId}.");
                removed.Dispose();
            }
            else if (agent is null)
            {
                pipe.Dispose();
            }
        }
    }

    private async Task FlushPendingJobsAsync(CancellationToken cancellationToken)
    {
        await _flushLock.WaitAsync(cancellationToken);
        try
        {
            int count = _pendingJobs.Count;
            for (int i = 0; i < count; i++)
            {
                if (!_pendingJobs.TryDequeue(out var pendingJob))
                {
                    break;
                }

                if (!File.Exists(pendingJob.TempPdfPath))
                {
                    continue;
                }

                var agent = FindBestAgent(pendingJob.SubmittedByUser);
                if (agent is null || !await TrySendJobToAgentAsync(agent, pendingJob, cancellationToken))
                {
                    _pendingJobs.Enqueue(pendingJob);
                }
            }
        }
        finally
        {
            _flushLock.Release();
        }
    }

    private async Task<bool> TrySendJobToAgentAsync(
        ConnectedAgent agent,
        PrintJobNotification job,
        CancellationToken cancellationToken)
    {
        ConnectedAgent? deadAgent = null;
        bool lockAcquired = false;

        try
        {
            await agent.IoLock.WaitAsync(cancellationToken);
            lockAcquired = true;

            if (!agent.Pipe.IsConnected)
            {
                return false;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            await PipeMessageFraming.WriteAsync(agent.Pipe, job, timeoutCts.Token);
            var ack = await PipeMessageFraming.ReadAsync<JobAckMessage>(agent.Pipe, timeoutCts.Token);

            if (ack is { Accepted: true })
            {
                _logger.Info($"Trabajo {job.JobId} entregado al agente (Sesion={agent.SessionId}, Usuario='{agent.UserName}').");
                return true;
            }

            _logger.Warn($"Agente rechazo o no confirmo el trabajo {job.JobId}: {ack?.ErrorMessage ?? "sin ACK"}");
            return false;
        }
        catch (ObjectDisposedException)
        {
            _agents.TryRemove(agent.ConnectionId, out _);
            return false;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Fallo el envio IPC al agente {agent.ConnectionId}: {ex.Message}");
            _agents.TryRemove(agent.ConnectionId, out deadAgent);
            return false;
        }
        finally
        {
            if (lockAcquired)
            {
                agent.IoLock.Release();
            }

            deadAgent?.Dispose();
        }
    }

    private ConnectedAgent? FindBestAgent(string? preferredUserName)
    {
        string? normalizedUser = SessionLauncher.StripDomain(preferredUserName);
        var connected = _agents.Values.Where(a => a.Pipe.IsConnected).ToList();
        if (connected.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(normalizedUser))
        {
            var byUser = connected.FirstOrDefault(a =>
                string.Equals(a.UserName, normalizedUser, StringComparison.OrdinalIgnoreCase));
            if (byUser is not null)
            {
                return byUser;
            }
        }

        uint? activeSession = _sessionLauncher.ResolveTargetSessionId(preferredUserName);
        if (activeSession.HasValue)
        {
            var bySession = connected.FirstOrDefault(a => a.SessionId == (int)activeSession.Value);
            if (bySession is not null)
            {
                return bySession;
            }
        }

        return connected[0];
    }

    private async Task<ConnectedAgent?> WaitForAgentAsync(
        string? preferredUserName,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            var found = FindBestAgent(preferredUserName);
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(250, cancellationToken);
        }

        return null;
    }

    private static NamedPipeServerStream CreateHardenedPipeServer()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            pipeName: AppConstants.PipeName,
            direction: PipeDirection.InOut,
            maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances,
            transmissionMode: PipeTransmissionMode.Byte,
            options: PipeOptions.Asynchronous,
            inBufferSize: 4096,
            outBufferSize: 4096,
            pipeSecurity: security);
    }

    public void Dispose()
    {
        foreach (var entry in _agents.Values)
        {
            entry.Dispose();
        }
        _agents.Clear();
        _flushLock.Dispose();
    }
}
