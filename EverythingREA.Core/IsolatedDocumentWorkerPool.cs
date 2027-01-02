using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace EverythingREA;

public enum WorkerDocumentFormat : byte
{
    Pdf = 1,
    Docx = 2
}

public sealed record WorkerExtractionResponse(
    ContentExtractionOutcome Outcome,
    string Text,
    List<DocumentSectionSpan> Sections,
    string? Detail);

/// <summary>
/// Pool limitato (max 2) di processi worker isolati EverythingREA.DocWorker per l'estrazione
/// di PDF e DOCX fuori processo, con assegnazione obbligatoria di un Job Object Win32
/// (limite memoria, ActiveProcessLimit=1 e KILL_ON_JOB_CLOSE), timeout reale con terminazione
/// del processo, IPC binario length-prefixed su stdin/stdout e revoca coordinata per generazione.
/// Nota sicurezza: il Job Object Win32 garantisce limiti di risorse/processo e terminazione,
/// ma NON costituisce una sandbox di permessi/ACL del sistema operativo (nessun AppContainer/token ristretto).
/// </summary>
public sealed class IsolatedDocumentWorkerPool : IDisposable
{
    public static readonly byte[] FrameMagic = [(byte)'N', (byte)'D', (byte)'W', (byte)'1'];
    public const int MaxResponseJsonBytes = 4 * 1024 * 1024;
    private const int RecycleAfterDocs = 500;

    private readonly int _maxWorkers;
    private readonly long _maxWorkerMemoryBytes;
    private readonly SemaphoreSlim _slotGate;
    private readonly object _workersGate = new();
    private readonly List<WorkerSlot> _idleWorkers = [];
    private readonly HashSet<WorkerSlot> _activeWorkers = [];
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    private CancellationTokenSource _generationCts = new();
    private long _generation;
    private long _peakWorkerWorkingSetBytes;
    private int _killedWorkerCount;
    private int _lastKilledWorkerPid;
    private bool _disposed;

    internal int TestHangMsForTest { get; set; }
    internal Func<Process, long, SafeFileHandle?>? AttachJobObjectOverrideForTest { get; set; }
    internal Func<string>? ResolveWorkerPathOverrideForTest { get; set; }
    internal Action? BeforeSpawnCommitForTest { get; set; }
    internal Action? OnWorkerRequestStartedForTest { get; set; }
    internal Action<Process>? BeforeReadResponseForTest { get; set; }

    internal int KilledWorkerCount => Volatile.Read(ref _killedWorkerCount);
    internal int LastKilledWorkerPid => Volatile.Read(ref _lastKilledWorkerPid);
    internal long PeakWorkerWorkingSetBytes => Volatile.Read(ref _peakWorkerWorkingSetBytes);

    public IsolatedDocumentWorkerPool(int maxWorkers = 2, long maxWorkerMemoryBytes = 384L * 1024 * 1024)
    {
        _maxWorkers = Math.Clamp(maxWorkers, 1, 2);
        _maxWorkerMemoryBytes = Math.Max(64L * 1024 * 1024, maxWorkerMemoryBytes);
        _slotGate = new SemaphoreSlim(_maxWorkers, _maxWorkers);
    }

    public int ActiveWorkerCount
    {
        get
        {
            lock (_workersGate)
                return _activeWorkers.Count + _idleWorkers.Count;
        }
    }

    public async Task<DocumentExtractionResult> ExtractAsync(
        WorkerDocumentFormat format,
        byte[] verifiedBytes,
        DocumentExtractionLimits limits,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        long myGen;
        CancellationToken genToken;
        lock (_workersGate)
        {
            if (_disposed)
                return new DocumentExtractionResult(ContentExtractionOutcome.WorkerError, "", [], "Pool worker chiuso.");
            myGen = _generation;
            genToken = _generationCts.Token;
        }

        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(ct, genToken);
        await _slotGate.WaitAsync(opCts.Token).ConfigureAwait(false);
        WorkerSlot? slot = null;
        bool reusable = false;
        try
        {
            lock (_workersGate)
            {
                if (_disposed || _generation != myGen || opCts.IsCancellationRequested)
                    throw new OperationCanceledException(opCts.Token);
            }

            slot = RentOrSpawnWorker(myGen, opCts.Token);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(opCts.Token);
            timeoutCts.CancelAfter(timeout);

            await WriteRequestFrameAsync(slot.Stdin, format, limits, TestHangMsForTest, verifiedBytes, timeoutCts.Token).ConfigureAwait(false);
            OnWorkerRequestStartedForTest?.Invoke();
            BeforeReadResponseForTest?.Invoke(slot.Process);

            var resp = await ReadResponseFrameAsync(slot.Stdout, timeoutCts.Token).ConfigureAwait(false);
            UpdatePeakWorkingSet(slot.Process);

            if (IsGenerationRevoked(myGen, opCts.Token))
            {
                KillWorker(slot, trackAsKilled: false);
                throw new OperationCanceledException(opCts.Token);
            }

            slot.DocsProcessed++;
            reusable = !slot.Process.HasExited && slot.DocsProcessed < RecycleAfterDocs;

            return new DocumentExtractionResult(
                resp.Outcome,
                resp.Text ?? "",
                resp.Sections ?? [],
                resp.Detail);
        }
        catch (Exception) when (IsGenerationRevoked(myGen, opCts.Token))
        {
            if (slot is not null)
                KillWorker(slot, trackAsKilled: false);
            throw new OperationCanceledException(opCts.Token);
        }
        catch (WorkerStartupException ex)
        {
            return new DocumentExtractionResult(
                ContentExtractionOutcome.WorkerError,
                "",
                [],
                ex.Message);
        }
        catch (OperationCanceledException)
        {
            if (slot is not null)
                KillWorker(slot);
            return new DocumentExtractionResult(
                ContentExtractionOutcome.Timeout,
                "",
                [],
                $"Estrazione scaduta dopo {timeout.TotalSeconds:F1} s: worker terminato.");
        }
        catch (Exception ex)
        {
            if (slot is not null)
                KillWorker(slot);
            return new DocumentExtractionResult(
                ContentExtractionOutcome.WorkerError,
                "",
                [],
                $"Errore IPC worker: {ex.Message}");
        }
        finally
        {
            if (slot is not null)
                ReturnOrDisposeWorker(slot, myGen, reusable);
            try { _slotGate.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Avanza la generazione del pool, annulla immediatamente le richieste attive, in coda
    /// o in fase di spawn e termina tutti i worker esistenti senza lasciare processi orfani.
    /// </summary>
    public void CancelAndDrainAllWorkers()
    {
        List<WorkerSlot> toKill;
        CancellationTokenSource prevGenCts;
        lock (_workersGate)
        {
            _generation++;
            prevGenCts = _generationCts;
            if (!_disposed)
                _generationCts = new CancellationTokenSource();

            toKill = [.. _idleWorkers, .. _activeWorkers];
            _idleWorkers.Clear();
            _activeWorkers.Clear();
        }

        // Annulla senza Dispose immediato (CTS privo di timer) per evitare ObjectDisposedException
        // su chiamanti concorrenti che stanno creando LinkedTokenSource.
        try { prevGenCts.Cancel(); } catch (ObjectDisposedException) { }

        foreach (var w in toKill)
            KillWorker(w, trackAsKilled: false);
    }

    private WorkerSlot RentOrSpawnWorker(long expectedGeneration, CancellationToken opToken)
    {
        lock (_workersGate)
        {
            if (_disposed || _generation != expectedGeneration || opToken.IsCancellationRequested)
                throw new OperationCanceledException(opToken);

            while (_idleWorkers.Count > 0)
            {
                int last = _idleWorkers.Count - 1;
                var candidate = _idleWorkers[last];
                _idleWorkers.RemoveAt(last);
                if (!candidate.IsDisposed && !candidate.Process.HasExited)
                {
                    _activeWorkers.Add(candidate);
                    return candidate;
                }
                candidate.Dispose();
            }
        }

        var spawned = SpawnWorker();
        BeforeSpawnCommitForTest?.Invoke();

        lock (_workersGate)
        {
            if (_disposed || _generation != expectedGeneration || opToken.IsCancellationRequested)
            {
                KillWorker(spawned, trackAsKilled: false);
                throw new OperationCanceledException(opToken);
            }
            _activeWorkers.Add(spawned);
        }
        return spawned;
    }

    private void ReturnOrDisposeWorker(WorkerSlot slot, long expectedGeneration, bool reusable)
    {
        bool keep;
        lock (_workersGate)
        {
            _activeWorkers.Remove(slot);
            keep = reusable && !_disposed && _generation == expectedGeneration && !slot.IsDisposed && !slot.Process.HasExited;
            if (keep)
            {
                _idleWorkers.Add(slot);
                return;
            }
        }
        KillWorker(slot, trackAsKilled: false);
    }

    private WorkerSlot SpawnWorker()
    {
        string workerExe = ResolveWorkerPathOverrideForTest?.Invoke() ?? ResolveWorkerExecutablePath();
        if (string.IsNullOrWhiteSpace(workerExe) || !File.Exists(workerExe))
            throw new WorkerStartupException($"Worker isolato non trovato: {workerExe}");

        var psi = new ProcessStartInfo
        {
            FileName = workerExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(workerExe) ?? AppContext.BaseDirectory
        };

        var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
                throw new WorkerStartupException("Impossibile avviare il processo worker isolato.");
        }
        catch (WorkerStartupException)
        {
            try { process.Dispose(); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { process.Dispose(); } catch { }
            throw new WorkerStartupException($"Avvio worker isolato fallito: {ex.Message}", ex);
        }

        SafeFileHandle? jobHandle = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var attachFn = AttachJobObjectOverrideForTest ?? TryAttachJobObject;
                jobHandle = attachFn(process, _maxWorkerMemoryBytes);
            }
            catch
            {
                jobHandle = null;
            }

            if (jobHandle is null || jobHandle.IsInvalid)
            {
                try { jobHandle?.Dispose(); } catch { }
                TerminateUnisolatedProcess(process);
                throw new WorkerStartupException(
                    "Impossibile applicare il Job Object Win32 al worker isolato (limiti di memoria/processi figli/terminazione non garantiti): avvio bloccato.");
            }
        }

        // Consuma stderr in background per evitare deadlock su pipe piena.
        _ = Task.Run(async () =>
        {
            try
            {
                char[] buf = new char[1024];
                while (await process.StandardError.ReadAsync(buf).ConfigureAwait(false) > 0) { }
            }
            catch { }
        });

        UpdatePeakWorkingSet(process);
        return new WorkerSlot(process, jobHandle);
    }

    private void TerminateUnisolatedProcess(Process process)
    {
        try
        {
            int pid = process.Id;
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
            Interlocked.Increment(ref _killedWorkerCount);
            Volatile.Write(ref _lastKilledWorkerPid, pid);
        }
        catch { }
        finally
        {
            try { process.Dispose(); } catch { }
        }
    }

    private bool IsGenerationRevoked(long expectedGeneration, CancellationToken opToken)
    {
        if (opToken.IsCancellationRequested)
            return true;
        lock (_workersGate)
            return _disposed || _generation != expectedGeneration;
    }

    private void KillWorker(WorkerSlot slot, bool trackAsKilled = true)
    {
        try
        {
            int pid = slot.Process.Id;
            if (!slot.Process.HasExited)
            {
                slot.Process.Kill(entireProcessTree: true);
                slot.Process.WaitForExit(2000);
                if (trackAsKilled)
                {
                    Interlocked.Increment(ref _killedWorkerCount);
                    Volatile.Write(ref _lastKilledWorkerPid, pid);
                }
            }
        }
        catch { }
        finally
        {
            slot.Dispose();
        }
    }

    private void UpdatePeakWorkingSet(Process proc)
    {
        try
        {
            proc.Refresh();
            long ws = proc.PeakWorkingSet64;
            long prev;
            while (ws > (prev = Volatile.Read(ref _peakWorkerWorkingSetBytes)))
                Interlocked.CompareExchange(ref _peakWorkerWorkingSetBytes, ws, prev);
        }
        catch { }
    }

    public static string ResolveWorkerExecutablePath()
    {
        string? envOverride = Environment.GetEnvironmentVariable("EVERYTHINGREA_WORKER_PATH");
        if (!string.IsNullOrWhiteSpace(envOverride))
            return Path.GetFullPath(envOverride);

        string isolatedSubdir = Path.Combine(AppContext.BaseDirectory, "docworker", "EverythingREA.DocWorker.exe");
        if (File.Exists(isolatedSubdir))
            return isolatedSubdir;

        return Path.Combine(AppContext.BaseDirectory, "EverythingREA.DocWorker.exe");
    }

    private static async Task WriteRequestFrameAsync(
        Stream stdin,
        WorkerDocumentFormat format,
        DocumentExtractionLimits limits,
        int testHangMs,
        byte[] payload,
        CancellationToken ct)
    {
        byte[] header = new byte[29];
        FrameMagic.CopyTo(header, 0);
        header[4] = (byte)format;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(5, 4), limits.MaxPdfPages);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(9, 8), limits.MaxDocxXmlBytes);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(17, 4), limits.MaxExtractedTextBytes);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(21, 4), testHangMs);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(25, 4), payload.Length);

        await stdin.WriteAsync(header, ct).ConfigureAwait(false);
        if (payload.Length > 0)
            await stdin.WriteAsync(payload, ct).ConfigureAwait(false);
        await stdin.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task<WorkerExtractionResponse> ReadResponseFrameAsync(Stream stdout, CancellationToken ct)
    {
        byte[] header = new byte[8];
        await ReadExactAsync(stdout, header, ct).ConfigureAwait(false);
        if (header[0] != FrameMagic[0] || header[1] != FrameMagic[1] || header[2] != FrameMagic[2] || header[3] != FrameMagic[3])
            throw new InvalidDataException("Magic IPC risposta worker non valido.");

        int jsonLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        if (jsonLen <= 0 || jsonLen > MaxResponseJsonBytes)
            throw new InvalidDataException($"Dimensione risposta IPC non valida ({jsonLen} byte).");

        byte[] jsonBytes = new byte[jsonLen];
        await ReadExactAsync(stdout, jsonBytes, ct).ConfigureAwait(false);

        var resp = JsonSerializer.Deserialize<WorkerExtractionResponse>(jsonBytes, _jsonOptions);
        return resp ?? throw new InvalidDataException("Risposta JSON worker vuota.");
    }

    public static async Task ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[offset..], ct).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("Pipe IPC chiusa inaspettatamente.");
            offset += read;
        }
    }

    private static SafeFileHandle? TryAttachJobObject(Process process, long maxMemoryBytes)
    {
        try
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job.IsInvalid)
            {
                job.Dispose();
                return null;
            }

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JobObjectLimitKillOnJobClose | JobObjectLimitActiveProcess | JobObjectLimitProcessMemory,
                    ActiveProcessLimit = 1
                },
                ProcessMemoryLimit = new UIntPtr((ulong)maxMemoryBytes)
            };

            uint len = (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref info, len) ||
                !AssignProcessToJobObject(job, process.Handle))
            {
                job.Dispose();
                return null;
            }
            return job;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        lock (_workersGate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        CancelAndDrainAllWorkers();
        try { _slotGate.Dispose(); } catch { }
    }

    private sealed class WorkerStartupException(string message, Exception? inner = null) : Exception(message, inner);

    private sealed class WorkerSlot(Process process, SafeFileHandle? jobHandle) : IDisposable
    {
        public Process Process { get; } = process;
        public Stream Stdin => Process.StandardInput.BaseStream;
        public Stream Stdout => Process.StandardOutput.BaseStream;
        public SafeFileHandle? JobHandle { get; } = jobHandle;
        public int DocsProcessed { get; set; }
        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            try { JobHandle?.Dispose(); } catch { }
            try { if (!Process.HasExited) Process.Kill(entireProcessTree: true); } catch { }
            try { Process.Dispose(); } catch { }
        }
    }

    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitActiveProcess = 0x00000008;
    private const uint JobObjectLimitProcessMemory = 0x00000100;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle hJob, int jobObjectInfoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle hJob, IntPtr hProcess);
}
