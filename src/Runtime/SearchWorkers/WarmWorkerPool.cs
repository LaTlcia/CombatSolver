using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Runtime.Loader;

namespace CombatSolver;

// A slot owns exactly one OS process and its RSS charge. A session owns just one exclusive
// dispatch, its CPU permit and its cancellation source. Only a clean DONE may return a slot.
internal static class WarmWorkerPool
{
    internal const int IdleTimeoutMs = 60_000;
    internal const long RotationBytes = 768L << 20;
    private const int MaxRequests = 64;
    private static readonly Lock Gate = new();
    private static readonly List<Slot> Slots = [];
    private static readonly CancellationTokenSource Stop = new();
    private static readonly Timer Reaper = new(_ => Reap(Environment.TickCount64), null, 2_000, 2_000);
    private static bool closed;
    private static readonly AssemblyLoadContext? Context = AssemblyLoadContext.GetLoadContext(typeof(WarmWorkerPool).Assembly);

    static WarmWorkerPool()
    {
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        if (Context != null) Context.Unloading += OnUnload;
    }

    private static void OnUnload(AssemblyLoadContext context) => Shutdown();
    private static void OnProcessExit(object? sender, EventArgs args) => Shutdown();

    internal static int IdleCount { get { lock (Gate) return Slots.Count(s => s.Owner == null); } }

    internal static bool TryStart(WorkerProcess.ProcessWork request, SearchWorkLease cpu, Action<byte[]> offer,
        out IWorkerSession? session)
    {
        session = null;
        lock (Gate)
        {
            if (closed || cpu.Token.IsCancellationRequested)
            {
                request.Trace?.Fail("pool_closed_or_cancelled");
                return false;
            }
            Slot? slot = null;
            foreach (var candidate in Slots)
            {
                if (candidate.Owner != null) continue;
                if (candidate.Reusable(Environment.TickCount64))
                {
                    if (request.Payload is WorkerRequest { AvoidProcessId: > 0 } other &&
                        candidate.Process.Id == other.AvoidProcessId) continue;
                    slot = candidate;
                    break;
                }
                Retire(candidate);
            }
            if (slot == null)
            {
                if (request.Payload is WorkerRequest { WarmOnly: true })
                {
                    request.Trace?.Fail("warm_slot_unavailable");
                    return false;
                }
                slot = new Slot();
                if (!slot.Reserve())
                {
                    request.Trace?.Fail("memory_admission_denied");
                    WorkerProcess.Report(request.RequestId, "memory_admission_denied");
                    return false;
                }
                Slots.Add(slot);
            }
            try
            {
                slot.Memory.MarkActive();
                request.Trace?.Advance(WorkerStage.Admitted);
                var run = new Session(slot, request, cpu, offer);
                session = run;
                return true;
            }
            catch
            {
                Retire(slot);
                throw;
            }
        }
    }

    internal static void Reap(long now)
    {
        lock (Gate)
        {
            if (closed) return;
            foreach (var slot in Slots)
                if (slot.Owner == null && !slot.Reusable(now)) Retire(slot);
        }
    }

    // Called under Gate. A retiring slot stays in both ledgers until the PID is gone.
    private static void Retire(Slot slot) => slot.Owner = Task.Run(async () =>
    {
        try { await slot.CloseAsync().ConfigureAwait(false); }
        finally { lock (Gate) Slots.Remove(slot); }
    });

    internal static void Shutdown()
    {
        Task[] draining;
        lock (Gate)
        {
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            if (Context != null) Context.Unloading -= OnUnload;
            closed = true;
            Reaper.Dispose();
            foreach (var slot in Slots)
                if (slot.Owner == null) Retire(slot);
            draining = Slots.Select(s => s.Owner!).ToArray();
        }
        _ = Stop.CancelAsync();
        try
        {
            Task.WhenAll(draining).WaitAsync(TimeSpan.FromMilliseconds(
                WorkerProcess.ExitLimitMs + 2 * WorkerProcess.DrainLimitMs + 500)).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            WorkerProcess.Report(Guid.Empty, "pool_shutdown_timeout");
        }
    }

    private sealed class Slot
    {
        internal readonly Process Process = new();
        internal WorkerMemoryBudget.Lease Memory { get; private set; } = null!;
        internal Task? Owner;
        internal long IdleSince;
        internal int Completed;
        internal Guid RequestId;
        private string? directory;
        private bool started;
        private WorkerProcess.ResidentWindow resident;
        private long rss;
        private Task<string>? stderr;
        private readonly CancellationTokenSource pipeStop = new();

        internal bool Reserve()
        {
            WorkerMemoryBudget.Lease? lease = null;
            try
            {
                lease = WorkerProcess.Budget.TryReserve(Measure);
                if (lease == null) return false;
                Memory = lease;
                return true;
            }
            finally
            {
                if (lease == null)
                {
                    Process.Dispose();
                    pipeStop.Dispose();
                }
            }
        }

        // Sampled exclusively under WorkerMemoryBudget's lock, also while idle.
        private long? Measure()
        {
            if (!Volatile.Read(ref started)) return 0;
            long? value = resident.Observe(WorkerProcess.SampleResidentBytes(Process), Environment.TickCount64);
            Interlocked.Exchange(ref rss, value ?? -1);
            return value;
        }

        internal bool ProcessExitedWithTimeout() => started && Process.HasExited && Process.ExitCode == 4;

        internal bool Reusable(long now) => now - IdleSince < IdleTimeoutMs && Completed < MaxRequests &&
            Memory.CanContinue() && Interlocked.Read(ref rss) is > 0 and < RotationBytes &&
            stderr is { IsCompleted: false } && !Process.HasExited;

        internal void Start(CancellationToken token)
        {
            if (started) return;
            directory = Directory.CreateTempSubdirectory("CombatSolver-worker-").FullName;
            Process.StartInfo = WorkerProcess.StartInfo(directory, "--serve",
                Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            token.ThrowIfCancellationRequested();
            if (!Process.Start()) throw new InvalidOperationException("Worker process start failed");
            Volatile.Write(ref started, true);
            stderr = WorkerProcess.ReadErrorTailAsync(Process.StandardError, pipeStop.Token);
        }

        internal async Task CloseAsync(Task? exchange = null)
        {
            try
            {
                if (started)
                {
                    await WorkerProcess.StopProcess(Process).ConfigureAwait(false);
                    if (stderr != null)
                    {
                        string tail = await stderr.WaitAsync(TimeSpan.FromMilliseconds(WorkerProcess.DrainLimitMs)).ConfigureAwait(false);
                        if (exchange != null && tail.Length > 0)
                            WorkerProcess.Report(RequestId, $"stderr_tail={tail}");
                    }
                }
            }
            catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException
                or NotSupportedException or TimeoutException)
            {
                WorkerProcess.Report(RequestId, $"pool_shutdown_{error.GetType().Name}");
            }
            finally
            {
                _ = pipeStop.CancelAsync();
                Memory.Dispose();
                Process.Dispose();
                pipeStop.Dispose();
                if (directory != null)
                {
                    try { Directory.Delete(directory, recursive: true); }
                    catch (DirectoryNotFoundException) { }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { WorkerProcess.Report(RequestId, $"pool_cleanup_{error.GetType().Name}"); }
                }
            }
        }
    }

    private sealed class Session : IWorkerSession
    {
        private readonly Slot slot;
        private readonly WorkerProcess.ProcessWork request;
        private readonly SearchWorkLease cpu;
        private readonly Action<byte[]> offer;
        private readonly CancellationTokenSource cancellation;
        private int disposed;
        private long nodes = -1, transitions = -1;

        public Task Completion { get; }
        public bool BudgetExpired { get; private set; }
        public bool RetiredForMemory { get; private set; }
        public long? ExpandedNodes => Interlocked.Read(ref nodes) is >= 0 and var n ? n : null;
        public long? TotalTransitions => Interlocked.Read(ref transitions) is >= 0 and var n ? n : null;

        internal Session(Slot slot, WorkerProcess.ProcessWork request, SearchWorkLease cpu, Action<byte[]> offer)
        {
            this.slot = slot;
            this.request = request;
            this.cpu = cpu;
            this.offer = offer;
            slot.RequestId = request.RequestId;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(cpu.Token, Stop.Token);
            long deadline = request.Payload is WorkerRequest single
                ? single.DeadlineTimestamp : ((TeamWorkerRequest)request.Payload).DeadlineTimestamp;
            double remaining = deadline > 0 ? Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline).TotalMilliseconds : request.TimeMs;
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(remaining, 0, request.TimeMs)));
            slot.Owner = Completion = Task.Run(RunAsync);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { _ = cancellation.CancelAsync(); }
            catch (ObjectDisposedException) { }
        }

        private async Task RunAsync()
        {
            var token = cancellation.Token;
            bool returned = false;
            Task<(long Nodes, long Transitions, long AllocatedBytes)>? exchange = null;
            try
            {
                token.ThrowIfCancellationRequested();
                slot.Start(token);
                request.Trace?.ProcessStarted(slot.Process.Id);
                exchange = ExchangeAsync(token);
                while (!exchange.IsCompleted)
                {
                    token.ThrowIfCancellationRequested();
                    if (!slot.Memory.CanContinue())
                    {
                        RetiredForMemory = true;
                        throw new OperationCanceledException(token);
                    }
                    if (slot.Process.HasExited)
                    {
                        BudgetExpired = slot.Process.ExitCode == 4;
                        throw new EndOfStreamException($"worker_exit_{slot.Process.ExitCode}");
                    }
                    await Task.WhenAny(exchange, Task.Delay(WorkerProcess.ResidentWindow.PollMs, token)).ConfigureAwait(false);
                }
                var result = await exchange.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                request.Trace?.Report(result.Nodes, result.Transitions, final: true, allocatedBytes: result.AllocatedBytes);
                Interlocked.Exchange(ref transitions, result.Transitions);
                Interlocked.Exchange(ref nodes, result.Nodes);
                request.Trace?.Advance(WorkerStage.Completed);
                lock (Gate)
                {
                    slot.Completed++;
                    slot.IdleSince = Environment.TickCount64;
                    if (!closed && !token.IsCancellationRequested && slot.Reusable(slot.IdleSince))
                    {
                        slot.Memory.MarkIdle();
                        cpu.Dispose();
                        cancellation.Dispose();
                        slot.Owner = null;
                        returned = true;
                    }
                }
            }
            catch (Exception error) when (error is not (OutOfMemoryException or AccessViolationException))
            {
                bool cancelled = cpu.Token.IsCancellationRequested || Stop.IsCancellationRequested || Volatile.Read(ref disposed) != 0;
                BudgetExpired |= !cancelled && !RetiredForMemory &&
                    (token.IsCancellationRequested || error is TimeoutException || slot.ProcessExitedWithTimeout());
                string reason = RetiredForMemory ? "memory_retirement_or_sample_unavailable" :
                    cancelled ? "cancelled" : BudgetExpired ? "deadline" : $"worker_failure_{error.GetType().Name}";
                request.Trace?.Fail(reason);
                if (!cancelled) WorkerProcess.Report(request.RequestId, reason);
            }
            finally
            {
                if (!returned)
                {
                    try
                    {
                        _ = cancellation.CancelAsync();
                        await slot.CloseAsync(exchange).ConfigureAwait(false);
                        if (exchange is { IsCompleted: false })
                        {
                            // Observe a broken pipe after kill, never wait on a descendant's inherited handle.
                            await Task.WhenAny(exchange, Task.Delay(WorkerProcess.DrainLimitMs)).ConfigureAwait(false);
                            if (!exchange.IsCompleted) WorkerProcess.Report(request.RequestId, "pool_pipe_drain_timeout");
                        }
                        _ = exchange?.Exception;
                    }
                    finally
                    {
                        cpu.Dispose();
                        cancellation.Dispose();
                        lock (Gate) Slots.Remove(slot);
                    }
                }
            }
        }

        private async Task<(long Nodes, long Transitions, long AllocatedBytes)> ExchangeAsync(CancellationToken token)
        {
            Guid id = request.RequestId;
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request.Payload, request.Payload.GetType());
            token.ThrowIfCancellationRequested();
            await WorkerFrame.WriteAsync(slot.Process.StandardInput.BaseStream, $"REQUEST {id}", payload, token).ConfigureAwait(false);
            if (slot.Completed > 0) request.Trace?.WarmDispatched();
            WorkerStage stage = WorkerStage.ProcessStarted;
            while (true)
            {
                var frame = await WorkerFrame.ReadAsync(slot.Process.StandardOutput.BaseStream, false, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                string control = frame.Control;
                if (stage == WorkerStage.ProcessStarted && control == $"ROOT {id}")
                {
                    slot.Memory.MarkRootRestored();
                    stage = WorkerStage.RootRestored;
                    request.Trace?.Advance(stage);
                }
                else if (stage == WorkerStage.RootRestored && control == $"SEARCH {id}")
                {
                    stage = WorkerStage.SearchStarted;
                    request.Trace?.Advance(stage);
                }
                else if (stage == WorkerStage.SearchStarted && control == $"WIN {id}")
                {
                    request.RequirePrefixReceipt();
                    offer(frame.Payload);
                }
                else if (stage == WorkerStage.SearchStarted && control.StartsWith("PROGRESS ", StringComparison.Ordinal))
                    request.Progress(control);
                else if (stage == WorkerStage.SearchStarted && control.StartsWith("PREFIX ", StringComparison.Ordinal))
                    request.AcknowledgePrefix(control);
                else if (stage == WorkerStage.SearchStarted && control.StartsWith("DONE ", StringComparison.Ordinal))
                    return request.ReadCounts(control, "DONE");
                else if (stage == WorkerStage.ProcessStarted && request.Payload is TeamWorkerRequest &&
                    control.StartsWith($"BOUNDARY {id} team_root_unreached ", StringComparison.Ordinal))
                {
                    WorkerProcess.Report(id, control.Split(' ', 3)[2]);
                    throw new TimeoutException("Team root was not reached");
                }
                else throw new InvalidDataException($"Unexpected worker response at {stage} for {id}");
            }
        }
    }
}
