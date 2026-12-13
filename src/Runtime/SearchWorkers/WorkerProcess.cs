using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;

namespace CombatSolver;

internal interface IWorkerSession : IDisposable
{
    Task Completion { get; }
    bool BudgetExpired { get; }
    bool RetiredForMemory { get; }
    long? ExpandedNodes { get; }
    long? TotalTransitions { get; }
}

internal static class WorkerProcess
{
    // Cover simultaneous cold starts and leave headroom between RSS samples.
    internal static readonly WorkerMemoryBudget Budget = new(WorkerMemoryBudget.LimitBytes, 768L << 20, 512L << 20);
    internal const int ExitLimitMs = 750;
    internal const int DrainLimitMs = 250;
    private static string? WorkerDll
    {
        get
        {
            if (ModuleDirectory(typeof(WorkerRequest)) is not { } modDir) return null;
            for (var parent = Directory.GetParent(modDir); parent != null; parent = parent.Parent)
                if (parent.Name.Equals("mods", StringComparison.OrdinalIgnoreCase) && parent.Parent is { } game)
                    return Path.Combine(game.FullName, "CombatSolver.Workers", "CombatSolver.SearchWorker.dll");
            return Path.Combine(modDir, "worker", "CombatSolver.SearchWorker.dll");
        }
    }

    internal static long? SampleResidentBytes(Process? child)
    {
        if (child == null) return 0;
        try
        {
            child.Refresh();
            if (child.HasExited) return 0;
            long bytes = child.WorkingSet64;
            return bytes > 0 ? bytes : child.HasExited ? 0 : null;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    // PID publication and process teardown can each race an RSS sample on macOS.
    // Keep the last charge for one poll, including the original startup reservation.
    internal struct ResidentWindow
    {
        internal const int PollMs = 100;
        private long last;
        private long? missingSince;

        internal long? Observe(long? bytes, long nowMs)
        {
            if (bytes is { } current)
            {
                missingSince = null;
                return last = current;
            }
            missingSince ??= nowMs;
            return nowMs - missingSince.Value < PollMs ? last : null;
        }
    }

    private static string? ModuleDirectory(Type type)
    {
        string location = type.Assembly.Location;
        return !string.IsNullOrWhiteSpace(location) && Path.IsPathFullyQualified(location) && File.Exists(location) ? Path.GetDirectoryName(location) : null;
    }

    internal static void Report(Guid requestId, string reason) =>
        Entry.Logger?.Warn($"[CombatSolver] SEARCH_WORKER request={requestId} reason={reason}");

    // A handled replay failure returns exit code 0. Carry the reason with the
    // receipt rather than relying on the process failure path to forward stderr.
    internal static string DescribeFailure(Exception error)
    {
        string detail = $"{error.GetType().Name}: {error.Message}".Replace('\r', ' ').Replace('\n', ' ');
        return detail.Length <= 240 ? detail : detail[..240] + "…";
    }

    internal static async Task<string> ReadErrorTailAsync(TextReader reader, CancellationToken token = default)
    {
        const int limit = 4096;
        var tail = new StringBuilder(limit);
        var buffer = new char[512];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            int excess = tail.Length + read - limit;
            if (excess > 0) tail.Remove(0, excess);
            tail.Append(buffer, 0, read);
        }
        return tail.ToString().Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private static string? lastUnavailableReason;
    internal static bool Available
    {
        get
        {
            var dll = WorkerDll;
            string? reason = !File.Exists(dll) ? "worker_dll_missing" :
                !File.Exists(Path.ChangeExtension(dll, ".runtimeconfig.json")) ? "worker_runtimeconfig_missing" :
                !File.Exists(Path.ChangeExtension(dll, ".deps.json")) ? "worker_deps_missing" :
                ModuleDirectory(typeof(CombatState)) == null ? "game_assembly_unavailable" :
                FindDotnet() == null ? "dotnet9_host_missing" : null;
            if (Interlocked.Exchange(ref lastUnavailableReason, reason) != reason && reason != null)
                Entry.Logger?.Warn($"[CombatSolver/Workers] unavailable={reason} path={dll}");
            return reason == null;
        }
    }

    private static string? FindDotnet()
    {
        string binary = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string?[] roots = [
            WorkerDll is { } dll ? Path.Combine(Path.GetDirectoryName(dll)!, "runtime") : null,
            Environment.GetEnvironmentVariable("DOTNET_ROOT_" + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant()),
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet"),
            OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet") : "/usr/local/share/dotnet",
            "/usr/share/dotnet", "/opt/homebrew/bin",
            .. (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        ];
        return roots.Where(r => !string.IsNullOrEmpty(r) && Path.IsPathFullyQualified(r))
            .Select(r => Path.Combine(r!, binary)).Distinct().FirstOrDefault(HasCompatibleRuntime);
    }

    private static bool HasCompatibleRuntime(string host)
    {
        if (!File.Exists(host)) return false;
        try
        {
            string path = File.ResolveLinkTarget(host, returnFinalTarget: true)?.FullName ?? host;
            string frameworks = Path.Combine(Path.GetDirectoryName(path)!, "shared", "Microsoft.NETCore.App");
            return Directory.Exists(frameworks) && Directory.EnumerateDirectories(frameworks, "9.0.*")
                .Any(version => File.Exists(Path.Combine(version, "System.Private.CoreLib.dll")));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool TryStart(WorkerRequest request, CancellationToken token, Action<byte[]> onVictory,
        out IWorkerSession? session, WorkerTrace? trace = null)
    {
        session = null;
        var cpu = SearchWorkScheduler.TryAcquire(SearchWorkKind.RefineCurrentCombat, token);
        if (cpu == null) { trace?.Fail("cpu_unavailable"); return false; }
        return StartReserved(request, cpu, onVictory, out session, trace);
    }

    internal static bool StartReserved(WorkerRequest request, SearchWorkLease cpu, Action<byte[]> onVictory,
        out IWorkerSession? session, WorkerTrace? trace)
    {
        return Start(new(request, request.RequestId, request.Nodes, request.TimeMs, trace), cpu, onVictory, out session);
    }

    internal static bool TryStartTeam(TeamWorkerRequest request, CancellationToken token, Action<byte[]> offer,
        out IWorkerSession? session, WorkerTrace? trace = null)
    {
        session = null;
        var cpu = SearchWorkScheduler.TryAcquire(SearchWorkKind.RefineCurrentCombat, token);
        if (cpu == null) { trace?.Fail("cpu_unavailable"); return false; }
        return Start(new(request, request.RequestId, request.Nodes, request.TimeMs, trace), cpu, offer, out session);
    }

    internal static bool TryStartTeam(TeamWorkerRequest request, SearchWorkLease cpu, Action<byte[]> offer,
        out IWorkerSession? session) =>
        Start(new(request, request.RequestId, request.Nodes, request.TimeMs), cpu, offer, out session);

    // Ownership of cpu moves to the session, including the rejection path.
    internal static bool TryStartPreview(MapPreviewRequest request, SearchWorkLease cpu, Action<byte[]> onUpdate,
        out IWorkerSession? session) =>
        Start(new(request, request.RequestId, request.Nodes, request.TimeMs), cpu, onUpdate, out session);

    internal sealed record ProcessWork(object Payload, Guid RequestId, int Nodes, int TimeMs, WorkerTrace? Trace = null)
    {
        // The frame reader is serialized per assignment. A prefix receipt
        // belongs to one request, never to a PID or a recycled warm slot.
        private bool _acceptedPrefix;

        internal void RequirePrefixReceipt()
        {
            if (Payload is WorkerRequest { TacticalSeed: not null } && !_acceptedPrefix)
                throw new InvalidDataException("Worker returned a result before verifying its tactical prefix.");
        }

        internal (long Nodes, long Transitions, long AllocatedBytes) ReadCounts(string control, string verb)
        {
            if (verb == "DONE") RequirePrefixReceipt();
            var fields = control.Split(' ');
            bool allocation = verb == "DONE" && Payload is WorkerRequest;
            long bytes = 0;
            if (fields.Length != (allocation ? 5 : 4) || fields[0] != verb || fields[1] != RequestId.ToString() ||
                !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out long nodes) ||
                nodes > Nodes || !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out long transitions) ||
                allocation && !long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out bytes) ||
                Payload is TeamWorkerRequest && nodes != transitions)
                throw new InvalidDataException($"Invalid worker {verb} counters for {RequestId}.");
            return (nodes, transitions, bytes);
        }

        internal void AcknowledgePrefix(string control)
        {
            if (_acceptedPrefix || Payload is not WorkerRequest { TacticalSeed: not null } request || request.PrefixReceipt != control)
                throw new InvalidDataException("Tactical acknowledgement does not match the dispatched prefix.");
            Trace?.AcceptPrefix();
            _acceptedPrefix = true;
        }

        internal void Progress(string control)
        {
            var work = ReadCounts(control, "PROGRESS");
            Trace?.Report(work.Nodes, work.Transitions, final: false);
        }
    }

    private static bool Start(ProcessWork request, SearchWorkLease cpu, Action<byte[]> onUpdate, out IWorkerSession? session)
    {
        session = null;
        try
        {
            if (request.Payload is WorkerRequest solo) request.Trace?.Assign(solo);
            if (cpu.Token.IsCancellationRequested || request.TimeMs <= 0 || request.Nodes <= 0 || !Available)
            {
                request.Trace?.Fail("unavailable_or_cancelled");
                return false;
            }
            // Native verdicts and previews install additional one-shot hooks and never enter the search pool.
            if (request.Payload is WorkerRequest or TeamWorkerRequest { VerifyActions: null })
                return WarmWorkerPool.TryStart(request, cpu, onUpdate, out session);
            var candidate = new Session(request, cpu, onUpdate);
            if (!candidate.Start()) return false;
            session = candidate;
            return true;
        }
        finally { if (session == null) cpu.Dispose(); }
    }

    internal static async Task StopProcess(Process process)
    {
        try { process.StandardInput.Close(); } catch (IOException) { }
        if (process.HasExited) return;
        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            if (!process.HasExited) process.Kill();
        }
        using var timeout = new CancellationTokenSource(ExitLimitMs);
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        { throw new TimeoutException("Worker did not exit after termination"); }
    }

    internal static ProcessStartInfo StartInfo(string directory, params string[] arguments)
    {
        var info = new ProcessStartInfo(FindDotnet()!)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        info.ArgumentList.Add(WorkerDll!);
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        info.Environment["COMBATSOLVER_GAME_DIR"] = Path.GetDirectoryName(typeof(CombatState).Assembly.Location);
        info.Environment["COMBATSOLVER_MOD_DLL"] = typeof(WorkerRequest).Assembly.Location;
        // Ritsu's public facade forwards this type into its version-specific runtime DLL.
        if (ModuleDirectory(typeof(STS2RitsuLib.CardPiles.ModCardPileRegistry)) is { } ritsuPath)
        {
            info.Environment["COMBATSOLVER_RITSU_DIR"] = ritsuPath;
            info.Environment["COMBATSOLVER_RITSU_SHARED_DIR"] = Path.GetFullPath(Path.Combine(ritsuPath, "..", "..", "shared"));
        }
        info.Environment["DOTNET_GCHeapHardLimit"] = 1_000_000_000L.ToString("X", CultureInfo.InvariantCulture);
        return info;
    }

    private sealed class Session : IWorkerSession
    {
        private readonly ProcessWork request;
        private readonly SearchWorkLease cpu;
        private readonly Action<byte[]> onVictory;
        private readonly CancellationTokenSource cancel;
        private readonly Process process = new();
        private readonly CancellationToken externalToken;
        private int disposed;
        private bool started;
        private long expanded = -1;
        private long transitions = -1;
        internal Session(ProcessWork request, SearchWorkLease cpu, Action<byte[]> onVictory)
        {
            this.request = request;
            this.cpu = cpu;
            var token = cpu.Token;
            externalToken = token;
            this.onVictory = onVictory;
            cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            cancel.CancelAfter(request.TimeMs);
        }

        public bool BudgetExpired { get; private set; }
        public bool RetiredForMemory { get; private set; }
        public Task Completion { get; private set; } = Task.CompletedTask;
        public long? TotalTransitions => Interlocked.Read(ref transitions) is >= 0 and var count ? count : null;
        public long? ExpandedNodes => Interlocked.Read(ref expanded) is >= 0 and var count ? count : null;

        internal bool Start()
        {
            WorkerMemoryBudget.Lease? lease = null;
            bool scheduled = false;
            try
            {
                lease = Budget.TryReserve(ResidentBytes);
                if (lease == null)
                {
                    request.Trace?.Fail("memory_admission_denied");
                    Report(request.RequestId, "memory_admission_denied");
                    return false;
                }
                request.Trace?.Advance(WorkerStage.Admitted);
                Completion = Task.Run(() => RunAsync(lease));
                scheduled = true;
                return true;
            }
            finally
            {
                if (!scheduled)
                {
                    try { lease?.Dispose(); }
                    finally { try { process.Dispose(); } finally { cancel.Dispose(); } }
                }
            }
        }

        private ResidentWindow resident;

        private long? ResidentBytes()
        {
            if (!Volatile.Read(ref started)) return 0;
            return resident.Observe(SampleResidentBytes(process), Environment.TickCount64);
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref disposed, 1);
            try { _ = cancel.CancelAsync(); }
            catch (ObjectDisposedException) { }
        }

        private async Task RunAsync(WorkerMemoryBudget.Lease lease)
        {
            string? directory = null;
            Task? streams = null;
            Task<string>? stderr = null;
            string? failure = null;
            CancellationToken token = cancel.Token;
            try
            {
                token.ThrowIfCancellationRequested();
                directory = Directory.CreateTempSubdirectory("CombatSolver-worker-").FullName;
                string input = Path.Combine(directory, "request.json");
                string output = Path.Combine(directory, "result.json");
                await using (var file = new FileStream(input, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await JsonSerializer.SerializeAsync(file, request.Payload, request.Payload.GetType(), cancellationToken: token).ConfigureAwait(false);
                process.StartInfo = StartInfo(directory, input, output);
                token.ThrowIfCancellationRequested();
                if (!process.Start()) { failure = "process_start_failed"; return; }
                Volatile.Write(ref started, true);
                request.Trace?.ProcessStarted(process.Id);
                // Start draining promptly. Keep stdin open until cancellation/exit; worker watches EOF.
                Task stdout = ReadOutputAsync(output, lease, token);
                stderr = ReadErrorTailAsync(process.StandardError, token);
                Task exit = process.WaitForExitAsync(token);
                streams = Task.WhenAll(stdout, stderr);
                while (!exit.IsCompleted)
                {
                    token.ThrowIfCancellationRequested();
                    if (stdout.IsFaulted) await stdout.ConfigureAwait(false);
                    if (!lease.CanContinue())
                    {
                        RetiredForMemory = true;
                        failure = "memory_retirement_or_sample_unavailable";
                        cancel.Cancel();
                        throw new OperationCanceledException(token);
                    }
                    await Task.WhenAny(exit, Task.Delay(ResidentWindow.PollMs, token)).ConfigureAwait(false);
                }
                await exit.ConfigureAwait(false);
                await streams.WaitAsync(TimeSpan.FromMilliseconds(DrainLimitMs), token).ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    Interlocked.Exchange(ref expanded, -1);
                    Interlocked.Exchange(ref transitions, -1);
                    BudgetExpired = process.ExitCode == 4;
                    failure = $"worker_exit_{process.ExitCode}";
                }
                else if (ExpandedNodes is null)
                    failure = "completion_message_missing";
                else if (request.Trace is { } trace)
                {
                    if (TotalTransitions == null || trace.Read().Stage != WorkerStage.SearchStarted)
                        failure = "incomplete_worker_protocol";
                    else
                    {
                        trace.Report(ExpandedNodes.Value, TotalTransitions.Value, final: true);
                        trace.Advance(WorkerStage.Completed);
                    }
                }
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref expanded, -1);
                Interlocked.Exchange(ref transitions, -1);
                if (ex is not OperationCanceledException)
                    failure = $"worker_failure_{ex.GetType().Name}";
                else if (!RetiredForMemory && !externalToken.IsCancellationRequested && Volatile.Read(ref disposed) == 0)
                {
                    BudgetExpired = true;
                    failure = "deadline";
                }
                else request.Trace?.Fail(failure ?? "cancelled");
            }
            finally
            {
                try
                {
                    if (Volatile.Read(ref started))
                    {
                        try { await StopProcess(process).ConfigureAwait(false); }
                        finally
                        {
                            if (streams != null && !streams.IsCompletedSuccessfully)
                            {
                                await cancel.CancelAsync().WaitAsync(TimeSpan.FromMilliseconds(DrainLimitMs)).ConfigureAwait(false);
                                try { await streams.WaitAsync(TimeSpan.FromMilliseconds(DrainLimitMs)).ConfigureAwait(false); }
                                catch (Exception error) when (error is OperationCanceledException or TimeoutException
                                    or IOException or ObjectDisposedException or InvalidDataException or JsonException)
                                { failure ??= $"pipe_{error.GetType().Name}"; }
                            }
                        }
                    }
                }
                catch (Exception error) when (error is TimeoutException or InvalidOperationException
                    or Win32Exception or NotSupportedException or IOException)
                {
                    failure ??= $"shutdown_{error.GetType().Name}";
                }
                finally
                {
                    try { lease.Dispose(); }
                    finally
                    {
                        try { cpu.Dispose(); }
                        finally
                        {
                            try { process.Dispose(); }
                            finally { cancel.Dispose(); }
                        }
                    }
                }
                if (failure != null)
                {
                    request.Trace?.Fail(failure);
                    string detail = stderr is { IsCompletedSuccessfully: true } ? stderr.Result : "";
                    Report(request.RequestId, detail.Length == 0 ? failure : $"{failure} stderr_tail={detail}");
                }
                if (directory != null)
                {
                    try { Directory.Delete(directory, recursive: true); }
                    catch (DirectoryNotFoundException) { }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { Report(request.RequestId, $"cleanup_{ex.GetType().Name}"); }
                }
            }
        }

        private async Task ReadOutputAsync(string path, WorkerMemoryBudget.Lease lease, CancellationToken token)
        {
            while (await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (line == $"ROOT {request.RequestId}")
                {
                    lease.MarkRootRestored();
                    request.Trace?.Advance(WorkerStage.RootRestored);
                }
                else if (line == $"SEARCH {request.RequestId}")
                    request.Trace?.Advance(WorkerStage.SearchStarted);
                else if (line.StartsWith("PROGRESS ", StringComparison.Ordinal))
                    request.Progress(line);
                else if (line.StartsWith("WIN ", StringComparison.Ordinal)
                    && Guid.TryParse(line.AsSpan(4), out Guid id) && id == request.RequestId)
                {
                    await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.Read | FileShare.Delete);
                    if (input.Length is <= 0 or > WorkerFrame.MaxVictoryBytes)
                        continue;
                    byte[] bytes = new byte[checked((int)input.Length)];
                    await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    onVictory(bytes);
                }
                else if (request.Payload is TeamWorkerRequest &&
                    line.StartsWith($"BOUNDARY {request.RequestId} team_root_unreached ", StringComparison.Ordinal) && line.Length < 160)
                    Report(request.RequestId, line.Split(' ', 3)[2]);
                else if (line.StartsWith("DONE ", StringComparison.Ordinal))
                {
                    string[] fields = line.Split(' ');
                    if (fields.Length is 3 or 4 && Guid.TryParse(fields[1], out Guid doneId)
                        && doneId == request.RequestId && long.TryParse(fields[2], NumberStyles.None,
                            CultureInfo.InvariantCulture, out long count) && count <= request.Nodes)
                    {
                        Interlocked.Exchange(ref expanded, count);
                        if (fields.Length == 4 && long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out long total))
                            Interlocked.Exchange(ref transitions, total);
                    }
                }
            }
        }
    }
}
