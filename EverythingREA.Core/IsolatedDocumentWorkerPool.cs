using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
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
/// di PDF e DOCX fuori processo, con Job Object Win32 (limite memoria, kill-on-close, no child process),
/// timeout reale con terminazione del processo, IPC binario length-prefixed su stdin/stdout e
/// drain completo su revoca/chiusura.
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

    private long _peakWorkerWorkingSetBytes;
    private int _killedWorkerCount;
    private int _lastKilledWorkerPid;
    private bool _disposed;

    internal int TestHangMsForTest { get; set; }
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
        if (_disposed)
            return new DocumentExtractionResult(ContentExtractionOutcome.WorkerError, "", [], "Pool worker chiuso.");

        await _slotGate.WaitAsync(ct).ConfigureAwait(false);
        WorkerSlot? slot = null;
        bool reusable = false;
        try
        {
            if (_disposed || ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);

            slot = RentOrSpawnWorker();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            try
            {
                await WriteRequestFrameAsync(slot.Stdin, format, limits, TestHangMsForTest, verifiedBytes, timeoutCts.Token).ConfigureAwait(false);
                var resp = await ReadResponseFrameAsync(slot.Stdout, timeoutCts.Token).ConfigureAwait(false);
                UpdatePeakWorkingSet(slot.Process);

                slot.DocsProcessed++;
                reusable = !_disposed && !slot.Process.HasExited && slot.DocsProcessed < RecycleAfterDocs;

                return new DocumentExtractionResult(
                    resp.Outcome,
                    resp.Text ?? "",
                    resp.Sections ?? [],
                    resp.Detail);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                KillWorker(slot);
                return new DocumentExtractionResult(
                    ContentExtractionOutcome.Timeout,
                    "",
                    [],
                    $"Estrazione scaduta dopo {timeout.TotalSeconds:F1} s: worker terminato.");
            }
            catch (OperationCanceledException)
            {
                KillWorker(slot);
                throw;
            }
            catch (Exception ex)
            {
                KillWorker(slot);
                return new DocumentExtractionResult(
                    ContentExtractionOutcome.WorkerError,
                    "",
                    [],
                    $"Errore IPC worker: {ex.Message}");
            }
        }
        finally
        {
            if (slot is not null)
                ReturnOrDisposeWorker(slot, reusable);
            _slotGate.Release();
        }
    }

    /// <summary>
    /// Termina immediatamente tutti i worker attivi o in attesa (usato su revoca/clear/dispose)
    /// evitando processi orfani o risultati tardivi.
    /// </summary>
    public void CancelAndDrainAllWorkers()
    {
        List<WorkerSlot> toKill;
        lock (_workersGate)
        {
            toKill = [.. _idleWorkers, .. _activeWorkers];
            _idleWorkers.Clear();
            _activeWorkers.Clear();
        }

        foreach (var w in toKill)
            KillWorker(w, trackAsKilled: false);
    }

    private WorkerSlot RentOrSpawnWorker()
    {
        lock (_workersGate)
        {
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
        lock (_workersGate)
        {
            if (_disposed)
            {
                KillWorker(spawned, trackAsKilled: false);
                throw new ObjectDisposedException(nameof(IsolatedDocumentWorkerPool));
            }
            _activeWorkers.Add(spawned);
        }
        return spawned;
    }

    private void ReturnOrDisposeWorker(WorkerSlot slot, bool reusable)
    {
        lock (_workersGate)
        {
            _activeWorkers.Remove(slot);
            if (reusable && !_disposed && !slot.IsDisposed && !slot.Process.HasExited)
            {
                _idleWorkers.Add(slot);
                return;
            }
        }
        slot.Dispose();
    }

    private WorkerSlot SpawnWorker()
    {
        string workerExe = ResolveWorkerExecutablePath();
        if (!File.Exists(workerExe))
            throw new FileNotFoundException($"Worker isolato non trovato: {workerExe}", workerExe);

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
        if (!process.Start())
            throw new InvalidOperationException("Impossibile avviare il processo worker isolato.");

        SafeFileHandle? jobHandle = null;
        if (OperatingSystem.IsWindows())
            jobHandle = TryAttachJobObject(process, _maxWorkerMemoryBytes);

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
        if (_disposed) return;
        _disposed = true;
        CancelAndDrainAllWorkers();
        _slotGate.Dispose();
    }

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
