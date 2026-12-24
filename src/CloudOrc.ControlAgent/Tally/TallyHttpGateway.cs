using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using CloudOrc.Agent.Contracts.Tally;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>Who is calling and what the request is about (for the gate's busy message, the ping and the log).</summary>
public sealed record TallyCallInfo(string? CommandId = null, string? CommandType = null, string? Company = null);

/// <summary>
/// The only code in the agent that talks to Tally. Every call goes through the same steps, each with its own budget
/// and its own error phase:
/// <list type="number">
/// <item><b>queue</b> - one gate per (127.0.0.1, port), <see cref="TallyGatewayOptions.PortConcurrency"/> slots (Tally is
/// single-threaded), then the server-wide slot and the CPU governor. Waiting is bounded by min(QueueWaitMaxSec, time
/// left before expiresAt) and reported as TALLY_BUSY (nothing was sent) naming the call that holds the port.</item>
/// <item><b>ping</b> - before a company-scoped request when the port has had no successful call for
/// <see cref="TallyGatewayOptions.PingBeforeDataSec"/>, or the inventory says the company is not open: a 5 s
/// "List of Companies". No answer → TALLY_TIMEOUT phase ping ("dialog box"); company missing → AGENT_ERROR /
/// COMPANY_NOT_LOADED in well under a second instead of a full timeout.</item>
/// <item><b>connect / send / first_byte / read</b> - one raw HTTP/1.1 call (<see cref="TallySocketTransport"/>): new
/// connection, Connection: close, explicit Content-Length. Connect failure → TALLY_UNREACHABLE; anything after the
/// connection opened → TALLY_TIMEOUT with the phase it stopped in. The total never runs past expiresAt.</item>
/// </list>
/// The gate is released exactly once on every path (success, error, timeout, cancellation, agent stop), and a
/// stuck-call watchdog aborts any call still running timeoutSec + <see cref="TallyGatewayOptions.StuckGraceSec"/> after
/// it started (socket closed, gate released, STUCK_CALL_ABORTED logged). All failures become a typed
/// <see cref="TallyHttpPostResult"/>; nothing throws to the caller.
/// </summary>
public sealed class TallyHttpGateway : IDisposable
{
    /// <summary>Budget of the pre-request "List of Companies" ping.</summary>
    public static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(5);

    public const string TallyDialogMessage =
        "TallyPrime is not responding — it may be showing a dialog box; bring Tally to the front and close the dialog.";

    private const int PingMaxResponseBytes = 512 * 1024;

    private readonly ITallyTransport _transport;
    private readonly TallyGatewayOptions _options;
    private readonly ILogger<TallyHttpGateway> _logger;
    private readonly ConcurrentDictionary<int, PortState> _ports = new();
    private readonly SemaphoreSlim _total;
    private readonly int _perPortLimit;
    private readonly int _totalLimit;
    private readonly ITallyLoadSignal? _load;
    private readonly TimeProvider _time;
    private readonly TallyInstanceDirectory _directory;
    private readonly TallyGatewayLog? _log;
    private readonly string? _agentVersion;
    private readonly Action<int, DateTimeOffset?>? _onActiveCallsChanged;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ITimer _watchdog;
    private int _active;
    private long _nextCallId;

    public TallyHttpGateway(
        IOptions<TallyGatewayOptions> options,
        ILogger<TallyHttpGateway> logger,
        ITallyTransport? transport = null,
        ITallyLoadSignal? load = null,
        TimeProvider? time = null,
        TallyInstanceDirectory? directory = null,
        TallyGatewayLog? log = null,
        string? agentVersion = null,
        Action<int, DateTimeOffset?>? onActiveCallsChanged = null,
        TimeSpan? watchdogInterval = null)
    {
        _options = options.Value;
        _logger = logger;
        _transport = transport ?? new TallySocketTransport();
        _load = load;
        _time = time ?? TimeProvider.System;
        _directory = directory ?? new TallyInstanceDirectory();
        _log = log;
        _agentVersion = agentVersion;
        _onActiveCallsChanged = onActiveCallsChanged;
        _totalLimit = Math.Clamp(_options.MaxConcurrentTotal, 1, 64);
        _perPortLimit = _options.EffectivePortConcurrency;
        _total = new SemaphoreSlim(_totalLimit, _totalLimit);
        var every = watchdogInterval ?? TimeSpan.FromSeconds(1);
        // Real time on purpose: the stuck-call limit is a wall-clock budget even when tests fake the clock.
        _watchdog = TimeProvider.System.CreateTimer(_ => SweepStuckCalls(), null, every, every);
    }

    public TallyInstanceDirectory Directory => _directory;

    /// <summary>Calls holding a slot right now (for telemetry / tests).</summary>
    public int InFlight => Volatile.Read(ref _active);

    /// <summary>Free slots of the per-port gate (tests assert it returns to its starting value).</summary>
    public int GateAvailable(int port) => _ports.TryGetValue(port, out var s) ? s.Gate.CurrentCount : _perPortLimit;

    /// <summary>Free server-wide slots.</summary>
    public int TotalAvailable => _total.CurrentCount;

    public int PortConcurrency => _perPortLimit;

    /// <summary>Machine CPU is above the soft limit (background work such as the inventory scan should yield).</summary>
    public bool UnderPressure => _options.CpuSoftLimitPercent > 0 && _load?.CpuPercent is { } cpu && cpu >= _options.CpuSoftLimitPercent;

    /// <summary>Total slots usable right now, given machine CPU (governor).</summary>
    public int EffectiveTotalLimit()
    {
        if (_options.CpuSoftLimitPercent <= 0 || _load?.CpuPercent is not { } cpu)
        {
            return _totalLimit;
        }

        if (cpu >= _options.CpuHardLimitPercent)
        {
            return 1;
        }

        return cpu >= _options.CpuSoftLimitPercent ? Math.Max(1, _totalLimit / 2) : _totalLimit;
    }

    /// <param name="waitForSlot">false = background caller: if Tally / the server is busy right now, return TALLY_BUSY at
    /// once instead of queueing in front of user-driven requests.</param>
    public async Task<TallyHttpPostResult> PostAsync(ValidatedTallyRequest request, CancellationToken cancellationToken, bool waitForSlot = true, TallyCallInfo? info = null)
    {
        info ??= new TallyCallInfo();
        var total = Stopwatch.StartNew();
        var port = _ports.GetOrAdd(request.Port, _ => new PortState(_perPortLimit));
        var call = new ActiveCall(Interlocked.Increment(ref _nextCallId), info.CommandId, request.Port, _time.GetUtcNow());
        var outcome = new Outcome();
        try
        {
            // ---------------- queue
            var queueFail = await AcquireAsync(request, port, call, waitForSlot, cancellationToken).ConfigureAwait(false);
            outcome.QueueMs = total.ElapsedMilliseconds;
            if (queueFail is not null)
            {
                return Finish(request, info, outcome, queueFail, total, port);
            }

            var budget = HttpBudget(request);
            if (budget <= TimeSpan.Zero)
            {
                return Finish(request, info, outcome, Error(TallyErrorCodes.Expired, TallyErrorPhases.Queue,
                    "The command expired while it waited for the Tally port; nothing was sent."), total, port);
            }

            var willPing = NeedsPing(request.Port, port, info.Company);
            call.StuckAfter(Stopwatch.GetTimestamp(), (willPing ? PingTimeout : TimeSpan.Zero) + budget + TimeSpan.FromSeconds(_options.EffectiveStuckGraceSec));
            port.Calls[call.Id] = call;
            NotifyCalls();

            // ---------------- ping
            if (willPing)
            {
                var pingFail = await PingAsync(request, port, call, info, outcome, cancellationToken).ConfigureAwait(false);
                if (pingFail is not null)
                {
                    return Finish(request, info, outcome, pingFail, total, port, call);
                }

                budget = HttpBudget(request);
                if (budget <= TimeSpan.Zero)
                {
                    return Finish(request, info, outcome, Error(TallyErrorCodes.Expired, TallyErrorPhases.Ping,
                        "The command expired during the Tally health check; the request was not sent."), total, port, call);
                }
            }

            // ---------------- connect / send / first_byte / read
            var fail = await CallAsync(request, port, call, info, outcome, budget, cancellationToken).ConfigureAwait(false);
            return Finish(request, info, outcome, fail, total, port, call);
        }
        finally
        {
            port.Calls.TryRemove(call.Id, out _);
            call.Release();
            NotifyCalls();
        }
    }

    // ------------------------------------------------------------------ queue

    private async Task<TallyHttpPostError?> AcquireAsync(ValidatedTallyRequest request, PortState port, ActiveCall call, bool wait, CancellationToken outer)
    {
        if (!wait)
        {
            if (!port.Gate.Wait(0))
            {
                return BusyOnPort(request.Port, port);
            }

            call.AddRelease(() => port.Gate.Release());
            if (!_total.Wait(0))
            {
                return BusyOnServer(request.Port);
            }

            call.AddRelease(() => _total.Release());
            if (!TryReserveBudget())
            {
                return BusyOnServer(request.Port);
            }

            call.AddRelease(() => Interlocked.Decrement(ref _active));
            return null;
        }

        var maxWait = TimeSpan.FromSeconds(Math.Clamp(_options.QueueWaitMaxSec, 1, 300));
        if (Remaining(request) is { } left && left < maxWait)
        {
            maxWait = left;
        }

        if (maxWait <= TimeSpan.Zero)
        {
            return Error(TallyErrorCodes.Expired, TallyErrorPhases.Queue, "The command expired before it reached the Tally port; nothing was sent.");
        }

        using var queue = CancellationTokenSource.CreateLinkedTokenSource(outer, _stopping.Token);
        queue.CancelAfter(maxWait);
        var step = "port";
        try
        {
            // Port first: a caller waiting for a busy Tally must not hold one of the server-wide slots meanwhile.
            await port.Gate.WaitAsync(queue.Token).ConfigureAwait(false);
            call.AddRelease(() => port.Gate.Release());
            step = "total";
            await _total.WaitAsync(queue.Token).ConfigureAwait(false);
            call.AddRelease(() => _total.Release());
            step = "cpu";
            while (!TryReserveBudget())
            {
                await Task.Delay(50, queue.Token).ConfigureAwait(false);
            }

            call.AddRelease(() => Interlocked.Decrement(ref _active));
            return null;
        }
        catch (OperationCanceledException)
        {
            if (_stopping.IsCancellationRequested)
            {
                return Error(TallyErrorCodes.AgentError, TallyErrorPhases.Queue, "The CloudOrc Agent is stopping; the request was not sent.", TallyErrorDetails.AgentStopping);
            }

            if (outer.IsCancellationRequested)
            {
                return Error(TallyErrorCodes.AgentError, TallyErrorPhases.Queue, "The request was cancelled before it was sent.");
            }

            return step == "port" ? BusyOnPort(request.Port, port) : BusyOnServer(request.Port);
        }
    }

    private TallyHttpPostError BusyOnPort(int portNumber, PortState port)
    {
        var holder = port.Calls.Values.OrderBy(c => c.StartedAt).FirstOrDefault();
        var message = holder is null
            ? $"Another Tally request is still running on port {portNumber}; this request was not sent."
            : $"Another Tally request is still running on port {portNumber} (started {(int)(_time.GetUtcNow() - holder.StartedAt).TotalSeconds}s ago, command {holder.CommandId ?? "inventory"}); this request was not sent.";
        return Error(TallyErrorCodes.Busy, TallyErrorPhases.Queue, message);
    }

    private TallyHttpPostError BusyOnServer(int portNumber) => Error(TallyErrorCodes.Busy, TallyErrorPhases.Queue,
        $"The agent is already running {InFlight} Tally request(s) on this PC (limit {EffectiveTotalLimit()} at the current CPU load); the request for port {portNumber} was not sent.");

    /// <summary>
    /// Governor: take one of the CPU-dependent slots atomically (check + increment in one CompareExchange, so two
    /// callers can never both see "one free" and both start).
    /// </summary>
    private bool TryReserveBudget()
    {
        while (true)
        {
            var current = Volatile.Read(ref _active);
            if (current >= EffectiveTotalLimit())
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _active, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    // ------------------------------------------------------------------ ping

    private bool NeedsPing(int portNumber, PortState port, string? company)
    {
        if (company is null || _options.PingBeforeDataSec <= 0)
        {
            return false;
        }

        if (_directory.IsLoaded(portNumber, company) == false)
        {
            return true; // confirm with a fresh list before refusing
        }

        var last = Volatile.Read(ref port.LastSuccessTimestamp);
        return last == 0 || Stopwatch.GetElapsedTime(last) > TimeSpan.FromSeconds(_options.PingBeforeDataSec);
    }

    private async Task<TallyHttpPostError?> PingAsync(ValidatedTallyRequest request, PortState port, ActiveCall call, TallyCallInfo info, Outcome outcome, CancellationToken outer)
    {
        var watch = Stopwatch.StartNew();
        var progress = new TallyCallProgress();
        call.Progress = progress;
        var timeout = Remaining(request) is { } left && left < PingTimeout ? left : PingTimeout;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer, _stopping.Token, call.Abort.Token);
        cts.CancelAfter(timeout);
        try
        {
            var response = await _transport.SendAsync(
                new TallyWireRequest(request.Port, TallyCompanyListParser.RequestBytes, TallyContentTypes.Xml, [], PingMaxResponseBytes),
                progress, Connect(timeout), cts.Token).WaitAsync(call.Abort.Token).ConfigureAwait(false);
            outcome.PingMs = watch.ElapsedMilliseconds;
            outcome.PingOk = true;
            MarkSuccess(port);
            var parsed = TallyCompanyListParser.Parse(TallyCompanyListParser.Decode(response.Body));
            var complete = parsed.Error is null && !parsed.Capped && !response.Truncated;
            var names = parsed.Companies.Select(c => c.Name).ToList();
            _directory.Update(request.Port, new TallyPortKnowledge(_time.GetUtcNow(), true, names, complete));
            if (complete && info.Company is { } company && !names.Any(n => TallyInstanceDirectory.SameCompany(n, company)))
            {
                outcome.CompanyLoaded = false;
                var open = names.Count == 0 ? "no company is open" : "open: " + string.Join(", ", names.Take(10).Select(n => $"'{n}'"));
                return Error(TallyErrorCodes.AgentError, TallyErrorPhases.Ping,
                    $"Company '{company}' is not open in TallyPrime on port {request.Port} ({open}). Open the company in TallyPrime and retry; the request was not sent.",
                    TallyErrorDetails.CompanyNotLoaded);
            }

            return null;
        }
        catch (TallyWireException ex) when (ex.Phase == TallyErrorPhases.Connect)
        {
            outcome.PingMs = watch.ElapsedMilliseconds;
            outcome.Connect ??= progress.ConnectMs;
            _directory.Update(request.Port, new TallyPortKnowledge(_time.GetUtcNow(), false, null, false));
            return Error(TallyErrorCodes.TallyUnreachable, TallyErrorPhases.Connect, ex.Message);
        }
        catch (Exception ex) when (ex is TallyWireException or OperationCanceledException)
        {
            outcome.PingMs = watch.ElapsedMilliseconds;
            outcome.PingOk = false;
            if (StopOrCancel(outer, call) is { } stop)
            {
                return stop;
            }

            return Error(TallyErrorCodes.TallyTimeout, TallyErrorPhases.Ping,
                $"{TallyDialogMessage} (port {request.Port}: no answer to a simple company-list request within {timeout.TotalSeconds:0}s; the request was not sent.)",
                TallyErrorDetails.TallyNotResponding);
        }
    }

    // ------------------------------------------------------------------ the call

    private async Task<TallyHttpPostError?> CallAsync(ValidatedTallyRequest request, PortState port, ActiveCall call, TallyCallInfo info, Outcome outcome, TimeSpan budget, CancellationToken outer)
    {
        var progress = new TallyCallProgress();
        call.Progress = progress;
        outcome.Main = progress;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer, _stopping.Token, call.Abort.Token);
        cts.CancelAfter(budget);
        try
        {
            var response = await _transport.SendAsync(
                new TallyWireRequest(request.Port, request.Body, request.ContentType, request.Headers, request.MaxResponseBytes),
                progress, Connect(budget), cts.Token).WaitAsync(call.Abort.Token).ConfigureAwait(false);
            outcome.Response = response;
            MarkSuccess(port);
            return null;
        }
        catch (TallyWireException ex)
        {
            if (ex.Phase == TallyErrorPhases.Connect)
            {
                return Error(TallyErrorCodes.TallyUnreachable, TallyErrorPhases.Connect, ex.Message);
            }

            if (ex.Detail == TallyErrorDetails.BadResponse)
            {
                return Error(TallyErrorCodes.AgentError, ex.Phase, ex.Message, ex.Detail);
            }

            return Error(TallyErrorCodes.TallyTimeout, ex.Phase, ex.Message, ex.Detail, CompanyLoaded(request.Port, info.Company), outcome.PingOk);
        }
        catch (OperationCanceledException)
        {
            if (StopOrCancel(outer, call) is { } stop)
            {
                return stop;
            }

            return Error(TallyErrorCodes.TallyTimeout, progress.Phase, TimeoutMessage(request, info, outcome, progress, budget),
                progress.Phase == TallyErrorPhases.FirstByte && (outcome.PingOk == true || info.Company is not null) ? TallyErrorDetails.RequestNotAnswered : null,
                CompanyLoaded(request.Port, info.Company), outcome.PingOk);
        }
    }

    private TallyHttpPostError? StopOrCancel(CancellationToken outer, ActiveCall call)
    {
        if (call.AbortedByWatchdog)
        {
            return Error(TallyErrorCodes.TallyTimeout, call.Progress?.Phase ?? TallyErrorPhases.FirstByte,
                $"The call to Tally on port {call.Port} was still running {_options.EffectiveStuckGraceSec}s after its time limit; the agent aborted it.",
                TallyErrorDetails.StuckCallAborted);
        }

        if (_stopping.IsCancellationRequested)
        {
            return Error(TallyErrorCodes.AgentError, call.Progress?.Phase, "The CloudOrc Agent is stopping; the Tally call was abandoned.", TallyErrorDetails.AgentStopping);
        }

        return outer.IsCancellationRequested
            ? Error(TallyErrorCodes.AgentError, call.Progress?.Phase, "The Tally call was cancelled.")
            : null;
    }

    private static string TimeoutMessage(ValidatedTallyRequest request, TallyCallInfo info, Outcome outcome, TallyCallProgress progress, TimeSpan budget)
    {
        var s = $"{budget.TotalSeconds:0}s";
        return progress.Phase switch
        {
            TallyErrorPhases.Connect => $"Could not connect to Tally on 127.0.0.1:{request.Port} within {s}.",
            TallyErrorPhases.Send => $"Tally accepted the connection on port {request.Port} but did not take the request within {s} ({progress.BytesSent} bytes sent).",
            TallyErrorPhases.Read => $"Tally started answering on port {request.Port} but did not finish within {s} ({progress.BytesReceived} bytes received).",
            _ when outcome.PingOk == true =>
                $"TallyPrime on port {request.Port} received the request but sent no answer within {s}. It answered a simple company-list request just before, so it is running: it is stuck on this request (for example a TDL error or a message box inside TallyPrime). If later requests also time out, close the message in TallyPrime or restart it.",
            _ when info.Company is not null =>
                $"TallyPrime on port {request.Port} received the request but sent no answer within {s} (it answered other requests in the last minute). It may be stuck on this request (for example a TDL error or a message box inside TallyPrime).",
            _ => $"TallyPrime on port {request.Port} received the request but sent no answer within {s}."
        };
    }

    private bool? CompanyLoaded(int port, string? company) => company is null ? null : _directory.IsLoaded(port, company);

    // ------------------------------------------------------------------ result

    private TallyHttpPostResult Finish(ValidatedTallyRequest request, TallyCallInfo info, Outcome outcome, TallyHttpPostError? error, Stopwatch total, PortState port, ActiveCall? call = null)
    {
        total.Stop();
        var main = outcome.Main;
        var inFlight = port.Calls.Count;
        var timings = new TallyCallTimings
        {
            QueueMs = outcome.QueueMs,
            PingMs = outcome.PingMs,
            ConnectMs = main?.ConnectMs ?? outcome.Connect,
            SendMs = main?.SendMs,
            FirstByteMs = main?.FirstByteMs,
            ReadMs = main?.ReadMs
        };

        TallyHttpPostResult result;
        if (error is null && outcome.Response is { } response)
        {
            var body = response.Body;
            result = new TallyHttpPostResult
            {
                Ok = true,
                HttpStatus = response.Status,
                LatencyMs = total.ElapsedMilliseconds,
                Truncated = response.Truncated,
                BodyBase64 = Convert.ToBase64String(body),
                BodySha256 = Convert.ToHexStringLower(SHA256.HashData(body)),
                QueueWaitMs = outcome.QueueMs,
                BytesSent = main?.BytesSent,
                BytesReceived = main?.BytesReceived,
                Port = request.Port,
                InFlight = Math.Max(1, inFlight),
                AgentVersion = _agentVersion,
                Timings = timings
            };
        }
        else
        {
            error ??= Error(TallyErrorCodes.AgentError, null, "The Tally call ended without a result.");
            result = new TallyHttpPostResult
            {
                Ok = false,
                Error = new TallyHttpPostError
                {
                    Code = error.Code,
                    Message = error.Message,
                    Phase = error.Phase,
                    Detail = error.Detail,
                    Company = info.Company,
                    CompanyLoaded = error.CompanyLoaded ?? outcome.CompanyLoaded ?? CompanyLoaded(request.Port, info.Company),
                    PingOk = error.PingOk ?? outcome.PingOk
                },
                LatencyMs = total.ElapsedMilliseconds,
                QueueWaitMs = outcome.QueueMs,
                BytesSent = main?.BytesSent ?? 0,
                BytesReceived = main?.BytesReceived ?? 0,
                Port = request.Port,
                InFlight = call is null ? inFlight : Math.Max(1, inFlight),
                AgentVersion = _agentVersion,
                Timings = timings
            };
        }

        WriteLog(request, info, result);
        return result;
    }

    private void WriteLog(ValidatedTallyRequest request, TallyCallInfo info, TallyHttpPostResult result)
    {
        // Every command; background (inventory) calls only when they fail, so the log stays one line per command.
        if (_log is null || (info.CommandId is null && result.Ok))
        {
            return;
        }

        _log.Write(new TallyGatewayLogEntry
        {
            Timestamp = _time.GetUtcNow(),
            Event = info.CommandId is null ? "inventory" : "command",
            CommandId = info.CommandId,
            CommandType = info.CommandType,
            Port = request.Port,
            BodyBytes = request.Body.Length,
            BodySha256 = Convert.ToHexStringLower(SHA256.HashData(request.Body)),
            ContentType = request.ContentType,
            Company = info.Company,
            TimeoutSec = request.TimeoutSec,
            QueueWaitMs = result.QueueWaitMs,
            PingMs = result.Timings?.PingMs,
            ConnectMs = result.Timings?.ConnectMs,
            SendMs = result.Timings?.SendMs,
            FirstByteMs = result.Timings?.FirstByteMs,
            ReadMs = result.Timings?.ReadMs,
            HttpStatus = result.HttpStatus,
            BytesSent = result.BytesSent,
            BytesReceived = result.BytesReceived,
            ResponseBytes = result.BodyBase64 is { } b ? (int)(b.Length * 3L / 4) : null,
            Truncated = result.Ok ? result.Truncated : null,
            Result = result.Ok ? "OK" : result.Error?.Code,
            Phase = result.Error?.Phase,
            Detail = result.Error?.Detail,
            InFlight = result.InFlight,
            LatencyMs = result.LatencyMs,
            Message = result.Error?.Message,
            AgentVersion = _agentVersion
        });
    }

    private static TallyHttpPostError Error(string code, string? phase, string message, string? detail = null, bool? companyLoaded = null, bool? pingOk = null) =>
        new() { Code = code, Phase = phase, Message = message, Detail = detail, CompanyLoaded = companyLoaded, PingOk = pingOk };

    // ------------------------------------------------------------------ helpers

    private TimeSpan? Remaining(ValidatedTallyRequest request) =>
        request.ExpiresAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(request.ExpiresAt) - _time.GetUtcNow() : null;

    /// <summary>The call's own limit: timeoutSec, never past expiresAt.</summary>
    private TimeSpan HttpBudget(ValidatedTallyRequest request)
    {
        var budget = TimeSpan.FromSeconds(Math.Max(1, request.TimeoutSec));
        return Remaining(request) is { } left && left < budget ? left : budget;
    }

    private TimeSpan Connect(TimeSpan budget)
    {
        var connect = TimeSpan.FromSeconds(_options.EffectiveConnectTimeoutSec);
        return budget < connect ? budget : connect;
    }

    private static void MarkSuccess(PortState port) => Volatile.Write(ref port.LastSuccessTimestamp, Stopwatch.GetTimestamp());

    private void NotifyCalls()
    {
        if (_onActiveCallsChanged is null)
        {
            return;
        }

        try
        {
            var calls = _ports.Values.SelectMany(p => p.Calls.Values).ToList();
            DateTimeOffset? until = calls.Count == 0
                ? null
                : _time.GetUtcNow() + TimeSpan.FromTicks(calls.Max(c => c.StuckRemaining().Ticks));
            _onActiveCallsChanged(calls.Count, until);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not publish the Tally call state.");
        }
    }

    /// <summary>Stuck-call watchdog: abort any call past timeoutSec + StuckGraceSec, release its gate, log it.</summary>
    public void SweepStuckCalls()
    {
        foreach (var port in _ports.Values)
        {
            foreach (var call in port.Calls.Values)
            {
                if (call.StuckRemaining() > TimeSpan.Zero || !call.TryMarkStuck())
                {
                    continue;
                }

                _logger.LogWarning("STUCK_CALL_ABORTED: Tally call {CommandId} on port {Port} ran past its limit + {Grace}s; aborting it.",
                    call.CommandId ?? "inventory", call.Port, _options.EffectiveStuckGraceSec);
                call.Progress?.Abort();
                call.Abort.Cancel();
                call.Release();
                _log?.Write(new TallyGatewayLogEntry
                {
                    Timestamp = _time.GetUtcNow(),
                    Event = "stuck",
                    CommandId = call.CommandId,
                    Port = call.Port,
                    Result = TallyErrorCodes.TallyTimeout,
                    Phase = call.Progress?.Phase,
                    Detail = TallyErrorDetails.StuckCallAborted,
                    LatencyMs = (long)(_time.GetUtcNow() - call.StartedAt).TotalMilliseconds,
                    AgentVersion = _agentVersion
                });
            }
        }

        NotifyCalls();
    }

    public void Dispose()
    {
        // Agent stop: every running call ends now (AGENT_STOPPING) and releases its gate in its own finally.
        // The semaphores are not disposed: a call finishing during shutdown must still be able to release.
        _watchdog.Dispose();
        try
        {
            _stopping.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        foreach (var call in _ports.Values.SelectMany(p => p.Calls.Values))
        {
            call.Progress?.Abort();
        }
    }

    // ------------------------------------------------------------------ state

    private sealed class PortState(int limit)
    {
        public readonly SemaphoreSlim Gate = new(limit, limit);
        public readonly ConcurrentDictionary<long, ActiveCall> Calls = new();
        public long LastSuccessTimestamp;
    }

    private sealed class ActiveCall(long id, string? commandId, int port, DateTimeOffset startedAt)
    {
        private readonly Lock _gate = new();
        private readonly List<Action> _releases = [];
        private bool _released;
        private int _stuck;
        private long _stuckAtTimestamp = long.MaxValue;

        public long Id { get; } = id;

        public string? CommandId { get; } = commandId;

        public int Port { get; } = port;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public TallyCallProgress? Progress { get; set; }

        public CancellationTokenSource Abort { get; } = new();

        public bool AbortedByWatchdog => Volatile.Read(ref _stuck) == 1;

        public void StuckAfter(long fromTimestamp, TimeSpan limit) =>
            Volatile.Write(ref _stuckAtTimestamp, fromTimestamp + (long)(limit.TotalSeconds * Stopwatch.Frequency));

        public TimeSpan StuckRemaining()
        {
            var at = Volatile.Read(ref _stuckAtTimestamp);
            return at == long.MaxValue ? TimeSpan.MaxValue : TimeSpan.FromSeconds((at - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency);
        }

        public bool TryMarkStuck() => Interlocked.CompareExchange(ref _stuck, 1, 0) == 0;

        /// <summary>Registers a slot to give back. If the call was already released (watchdog), gives it back at once.</summary>
        public void AddRelease(Action release)
        {
            lock (_gate)
            {
                if (!_released)
                {
                    _releases.Add(release);
                    return;
                }
            }

            release();
        }

        /// <summary>Gives every slot back exactly once, whoever calls first (the call's finally or the watchdog).</summary>
        public void Release()
        {
            List<Action> releases;
            lock (_gate)
            {
                if (_released)
                {
                    return;
                }

                _released = true;
                releases = [.. _releases];
                _releases.Clear();
            }

            for (var i = releases.Count - 1; i >= 0; i--)
            {
                releases[i]();
            }
        }
    }

    private sealed class Outcome
    {
        public long QueueMs;
        public long? PingMs;
        public bool? PingOk;
        public bool? CompanyLoaded;
        public long? Connect;
        public TallyCallProgress? Main;
        public TallyWireResponse? Response;
    }
}
