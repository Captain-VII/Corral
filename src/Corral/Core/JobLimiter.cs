using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Corral.Core;

/// <summary>
/// Limites CPU / mémoire via un Job Object. Le moteur garde le handle du job pour lever les limites à la restauration
/// (Windows ne permet pas de sortir un processus d'un job, mais un job sans limite ne change rien).
/// Sans KILL_ON_JOB_CLOSE, fermer le handle ne tue rien.
/// </summary>
public static class JobLimiter
{
    const int JobObjectExtendedLimitInformation = 9;
    const int JobObjectCpuRateControlInformation = 15;
    const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x100;
    const uint JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK = 0x1000;
    const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x1;
    const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x4;

    /// <summary>Place le processus (pas ceux qu'il lancera : ils ont leur propre règle) dans un job limité ; renvoie le handle du job, à passer à <see cref="Lift"/> puis <see cref="Close"/>.</summary>
    public static IntPtr Apply(Process process, int? cpuPercent, int? memoryMb)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
            throw new Win32Exception();
        try
        {
            if (cpuPercent is > 0 and < 100)
            {
                var cpu = new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
                {
                    ControlFlags = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
                    CpuRate = (uint)cpuPercent.Value * 100, // en centièmes de %
                };
                Set(job, JobObjectCpuRateControlInformation, cpu);
            }
            var ext = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            ext.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK;
            if (memoryMb is > 0)
            {
                ext.BasicLimitInformation.LimitFlags |= JOB_OBJECT_LIMIT_PROCESS_MEMORY;
                ext.ProcessMemoryLimit = (UIntPtr)((ulong)memoryMb.Value * 1024 * 1024);
            }
            Set(job, JobObjectExtendedLimitInformation, ext);
            if (!AssignProcessToJobObject(job, process.Handle))
                throw new Win32Exception();
            return job;
        }
        catch
        {
            CloseHandle(job);
            throw;
        }
    }

    /// <summary>Retire les limites CPU et mémoire du job (le processus y reste, sans limite).</summary>
    public static void Lift(IntPtr job)
    {
        Set(job, JobObjectCpuRateControlInformation, new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION());
        Set(job, JobObjectExtendedLimitInformation, new JOBOBJECT_EXTENDED_LIMIT_INFORMATION());
    }

    public static void Close(IntPtr job) => CloseHandle(job);

    /// <summary>Limites en place : CPU plafonné, mémoire maximale par processus en octets (0 = aucune).</summary>
    public static (bool CpuCapped, ulong MemoryLimit) Limits(IntPtr job)
    {
        var cpu = Get<JOBOBJECT_CPU_RATE_CONTROL_INFORMATION>(job, JobObjectCpuRateControlInformation);
        var ext = Get<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(job, JobObjectExtendedLimitInformation);
        return ((cpu.ControlFlags & JOB_OBJECT_CPU_RATE_CONTROL_ENABLE) != 0,
            (ext.BasicLimitInformation.LimitFlags & JOB_OBJECT_LIMIT_PROCESS_MEMORY) != 0 ? (ulong)ext.ProcessMemoryLimit : 0);
    }

    /// <param name="job">Job précis, ou zéro pour n'importe lequel.</param>
    public static bool IsInJob(Process process, IntPtr job = default) =>
        IsProcessInJob(process.Handle, job, out var result) && result;

    static void Set<T>(IntPtr job, int infoClass, T info) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!SetInformationJobObject(job, infoClass, buffer, (uint)size))
                throw new Win32Exception();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    static T Get<T>(IntPtr job, int infoClass) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(job, infoClass, buffer, (uint)size, IntPtr.Zero))
                throw new Win32Exception();
            return Marshal.PtrToStructure<T>(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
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
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool QueryInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);
}
