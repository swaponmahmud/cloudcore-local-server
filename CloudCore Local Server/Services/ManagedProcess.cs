using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CloudCoreLocalServer.Services;

internal sealed class ManagedProcess : IDisposable
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x00002000;
    private readonly Process process;
    private readonly SafeFileHandle job;
    private readonly ConcurrentQueue<string> output = new();

    private ManagedProcess(Process process, SafeFileHandle job, Action<string>? log, string? secret)
    {
        this.process = process;
        this.job = job;
        process.OutputDataReceived += (_, args) => Capture(args.Data);
        process.ErrorDataReceived += (_, args) => Capture(args.Data);

        void Capture(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;

            if (!string.IsNullOrEmpty(secret))
                line = line.Replace(secret, "[hidden]", StringComparison.Ordinal);

            output.Enqueue(line);
            while (output.Count > 12)
                output.TryDequeue(out _);
            log?.Invoke(line);
        }
    }

    internal bool IsRunning
    {
        get
        {
            try { return !process.HasExited; }
            catch (InvalidOperationException) { return false; }
        }
    }

    internal int ExitCode => process.ExitCode;

    internal string RecentOutput => string.Join(Environment.NewLine, output);

    internal static ManagedProcess Start(ProcessStartInfo startInfo, Action<string>? log = null, string? secret = null)
    {
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        SafeFileHandle job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error);
        }

        var lifetime = new Process { StartInfo = startInfo };
        var managed = new ManagedProcess(lifetime, job, log, secret);
        bool attached = false;
        try
        {
            var limits = new JobLimits { BasicLimits = new BasicLimits { Flags = KillOnJobClose } };
            if (!SetInformationJobObject(job, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<JobLimits>()))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            lifetime.Start();
            attached = AssignProcessToJobObject(job, lifetime.SafeHandle);
            if (!attached)
            {
                var error = Marshal.GetLastWin32Error();
                if (!lifetime.HasExited)
                    throw new Win32Exception(error);
            }

            lifetime.BeginOutputReadLine();
            lifetime.BeginErrorReadLine();
            return managed;
        }
        catch
        {
            if (!attached && managed.IsRunning)
            {
                try { lifetime.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }

            managed.Dispose();
            throw;
        }
    }

    internal Task WaitForExitAsync(CancellationToken cancellationToken) =>
        process.WaitForExitAsync(cancellationToken);

    internal async Task TerminateAsync()
    {
        job.Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await process.WaitForExitAsync(timeout.Token);
    }

    public void Dispose()
    {
        job.Dispose();
        process.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessTimeLimit;
        public long PerJobTimeLimit;
        public uint Flags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicLimits BasicLimits;
        public IoCounters IoCounters;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref JobLimits information, uint informationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
