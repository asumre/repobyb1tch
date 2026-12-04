// SPDX-License-Identifier: GPL-2.0-or-later
// iOS pre-TXM dual-mapped JIT allocator, following Husk's self-granted path.
//
// On iOS 17/A13, TrollStore's Open with JIT (or StikDebug attach) marks the
// process debugged. MAP_JIT is attempted first; if unavailable, the process
// creates split-W^X RW/RX aliases with Mach vm_remap. This is deliberately not
// the TXM/BRK allocator: TrollStore's short attach does not service BRK traps.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Ryujinx.Common.Logging;
using static Ryujinx.Memory.MemoryManagerUnixHelper;

namespace Ryujinx.Memory
{
    [SupportedOSPlatform("ios")]
    public sealed class DualMappedJitAllocator : IDisposable
    {
        private const int VM_FLAGS_ANYWHERE = 1;
        private const int VM_FLAGS_FIXED = 0;
        private const int VM_FLAGS_OVERWRITE = 0x4000;
        private const int VM_INHERIT_NONE = 2;
        private const int KERN_SUCCESS = 0;
        private const int VM_PROT_READ = 1;
        private const int VM_PROT_WRITE = 2;
        private const int VM_PROT_EXECUTE = 4;
        private const uint VM_REGION_SUBMAP_INFO_COUNT_64 = 19;
        private const int CS_OPS_STATUS = 0;
        private const uint CS_DEBUGGED = 0x10000000;

        private static readonly object AllocationLock = new();
        private static readonly uint SelfTask = task_self_trap();

        public nint RwPtr { get; private set; }
        public nint RxPtr { get; private set; }
        public ulong Size { get; }

        // Retained for the existing translator/cache sizing policy. TXM devices
        // are intentionally not routed through this pre-TXM allocator.
        public static bool hasTXM => Environment.GetEnvironmentVariable("HAS_TXM") == "1";
        public static bool dualMappingEnabled => Environment.GetEnvironmentVariable("DUAL_MAPPED_JIT") == "1";

        public DualMappedJitAllocator(ulong size, nint? mapping = null)
        {
            if (!OperatingSystem.IsIOS())
            {
                throw new PlatformNotSupportedException("The Husk-style pre-TXM dual-mapped JIT allocator is iOS-only.");
            }

            if (hasTXM)
            {
                throw new PlatformNotSupportedException(
                    "The pre-TXM dual-mapped allocator cannot be used on TXM devices. This build targets iOS 17.6.1 / A13.");
            }

            if (mapping.HasValue)
            {
                throw new NotSupportedException("Externally supplied executable mappings are not supported by the pre-TXM allocator.");
            }

            ulong pageSize = (ulong)Environment.SystemPageSize;
            if (pageSize == 0 || (pageSize & (pageSize - 1)) != 0)
            {
                throw new InvalidOperationException($"Invalid Darwin page size: {pageSize}.");
            }

            Size = checked((size + pageSize - 1) & ~(pageSize - 1));
            if (Size == 0 || Size > (ulong)IntPtr.MaxValue / 2)
            {
                throw new ArgumentOutOfRangeException(nameof(size), "JIT region size is invalid or too large.");
            }

            lock (AllocationLock)
            {
                if (TryAllocateMapJit(out nint rx, out nint rw, out string mapJitError))
                {
                    RxPtr = rx;
                    RwPtr = rw;
                    Logger.Info?.Print(LogClass.Cpu,
                        $"Husk-style pre-TXM JIT mapping ready via MAP_JIT: RX=0x{(ulong)RxPtr:x}, RW=0x{(ulong)RwPtr:x}, size={Size}");
                    return;
                }

                if (!IsDebugged() && !Directory.Exists("/var/jb"))
                {
                    throw new InvalidOperationException(
                        "MAP_JIT allocation failed and this process is not CS_DEBUGGED. " +
                        "Enable JIT with TrollStore Lite or StikDebug, then return to MeloNX. " + mapJitError);
                }

                if (TryAllocateDebuggedMapping(out rx, out rw, out string debuggedError))
                {
                    RxPtr = rx;
                    RwPtr = rw;
                    Logger.Info?.Print(LogClass.Cpu,
                        $"Husk-style pre-TXM JIT mapping ready via debugged-process mapping: RX=0x{(ulong)RxPtr:x}, RW=0x{(ulong)RwPtr:x}, size={Size}");
                    return;
                }

                throw new InvalidOperationException(
                    "Unable to create executable RW/RX aliases after the JIT provider enabled this process. " +
                    $"MAP_JIT: {mapJitError}; debugged mapping: {debuggedError}");
            }
        }

        private bool TryAllocateMapJit(out nint rx, out nint rw, out string error)
        {
            rx = nint.Zero;
            rw = nint.Zero;
            error = string.Empty;

            MmapFlags flags = MmapFlags.MAP_ANONYMOUS | MmapFlags.MAP_PRIVATE | MmapFlags.MAP_JIT_DARWIN;
            nint mapping = Mmap(nint.Zero, Size,
                MmapProts.PROT_READ | MmapProts.PROT_WRITE | MmapProts.PROT_EXEC,
                flags, -1, 0);

            if (mapping == MAP_FAILED)
            {
                error = $"mmap(MAP_JIT) failed: {Marshal.GetLastPInvokeErrorMessage()}";
                return false;
            }

            if (!TryCreateWritableAlias(mapping, nint.Zero, fixedAddress: false, out nint alias, out error))
            {
                munmap(mapping, Size);
                return false;
            }

            int protectResult = vm_protect(SelfTask, (ulong)mapping, Size, 0, VM_PROT_READ | VM_PROT_EXECUTE);
            if (protectResult != KERN_SUCCESS)
            {
                error = $"vm_protect(RX) failed with Mach error {protectResult}.";
                vm_deallocate(SelfTask, (ulong)alias, Size);
                munmap(mapping, Size);
                return false;
            }

            if (!RunExecutableSelfTest(mapping, alias, out error))
            {
                vm_deallocate(SelfTask, (ulong)alias, Size);
                munmap(mapping, Size);
                return false;
            }

            rx = mapping;
            rw = alias;
            return true;
        }

        private bool TryAllocateDebuggedMapping(out nint rx, out nint rw, out string error)
        {
            rx = nint.Zero;
            rw = nint.Zero;
            error = string.Empty;

            // Match Husk's two pre-TXM layouts. On some Darwin builds, asking
            // mmap for RWX first is rejected while an RX mapping can still be
            // remapped to a writable alias because its maximum protection is RWX.
            (MmapProts protection, string name)[] layouts =
            [
                (MmapProts.PROT_READ | MmapProts.PROT_WRITE | MmapProts.PROT_EXEC, "RWX then RX"),
                (MmapProts.PROT_READ | MmapProts.PROT_EXEC, "RX initial mapping")
            ];

            foreach ((MmapProts initialProtection, string layoutName) in layouts)
            {
                ulong reserveSize = checked(Size * 2);
                nint reservation = Mmap(nint.Zero, reserveSize, MmapProts.PROT_NONE,
                    MmapFlags.MAP_ANONYMOUS | MmapFlags.MAP_PRIVATE, -1, 0);
                if (reservation == MAP_FAILED)
                {
                    error = $"{layoutName}: reserving address space failed: {Marshal.GetLastPInvokeErrorMessage()}";
                    continue;
                }

                nint executable = Mmap(reservation, Size, initialProtection,
                    MmapFlags.MAP_ANONYMOUS | MmapFlags.MAP_PRIVATE | MmapFlags.MAP_FIXED, -1, 0);
                if (executable == MAP_FAILED)
                {
                    error = $"{layoutName}: mmap at reserved address failed: {Marshal.GetLastPInvokeErrorMessage()}";
                    munmap(reservation, reserveSize);
                    continue;
                }

                nint aliasAddress = reservation + (nint)Size;
                if (!TryCreateWritableAlias(executable, aliasAddress, fixedAddress: true,
                        out nint alias, out string aliasError))
                {
                    error = $"{layoutName}: {aliasError}";
                    munmap(reservation, reserveSize);
                    continue;
                }

                int protectResult = vm_protect(SelfTask, (ulong)executable, Size, 0,
                    VM_PROT_READ | VM_PROT_EXECUTE);
                if (protectResult != KERN_SUCCESS)
                {
                    error = $"{layoutName}: vm_protect(RX) failed with Mach error {protectResult}.";
                    munmap(reservation, reserveSize);
                    continue;
                }

                if (!RunExecutableSelfTest(executable, alias, out string selfTestError))
                {
                    error = $"{layoutName}: {selfTestError}";
                    munmap(reservation, reserveSize);
                    continue;
                }

                rx = executable;
                rw = alias;
                error = string.Empty;
                return true;
            }

            return false;
        }

        private bool TryCreateWritableAlias(nint source, nint requestedAddress, bool fixedAddress,
            out nint alias, out string error)
        {
            alias = nint.Zero;
            error = string.Empty;

            ulong targetAddress = fixedAddress ? (ulong)requestedAddress : 0;
            uint currentProtection = 0;
            uint maximumProtection = 0;
            int flags = fixedAddress ? VM_FLAGS_FIXED | VM_FLAGS_OVERWRITE : VM_FLAGS_ANYWHERE;

            int result = vm_remap(SelfTask, ref targetAddress, Size, 0, flags,
                SelfTask, (ulong)source, 0, ref currentProtection,
                ref maximumProtection, VM_INHERIT_NONE);

            if (result != KERN_SUCCESS)
            {
                error = $"vm_remap(RW alias) failed with Mach error {result}.";
                return false;
            }

            if ((maximumProtection & VM_PROT_WRITE) == 0)
            {
                error = $"vm_remap returned a mapping without maximum write permission (max=0x{maximumProtection:x}).";
                vm_deallocate(SelfTask, targetAddress, Size);
                return false;
            }

            // ARM64 code generators commonly emit PC-relative address materialization.
            // Keep the write view within the same 2 GiB window as the RX view, as
            // Husk does, rather than accepting an arbitrary vm_remap address.
            long distance = unchecked((long)targetAddress - (long)(ulong)source);
            if (distance > (2L << 30) || distance < -(2L << 30))
            {
                error = $"RW alias is outside the ARM64 2 GiB address window (delta={distance}).";
                vm_deallocate(SelfTask, targetAddress, Size);
                return false;
            }

            int protectResult = vm_protect(SelfTask, targetAddress, Size, 0, VM_PROT_READ | VM_PROT_WRITE);
            if (protectResult != KERN_SUCCESS)
            {
                error = $"vm_protect(RW alias) failed with Mach error {protectResult}.";
                vm_deallocate(SelfTask, targetAddress, Size);
                return false;
            }

            alias = (nint)targetAddress;
            return true;
        }

        private bool RunExecutableSelfTest(nint rx, nint rw, out string error)
        {
            if (!IsExecutableMapping(rx, out error))
            {
                return false;
            }

            // The native shim performs the write/read/execute probe inside a
            // sigsetjmp guard, so an ordinary synchronous protection fault is
            // returned as an allocator failure rather than escaping to Swift.
            int result = melnx_jit_probe_execute(rx, rw);
            error = result switch
            {
                0 => string.Empty,
                1 => "The RX alias did not reflect bytes written through the RW alias.",
                2 => "The generated ARM64 probe returned an unexpected value.",
                3 => "The generated ARM64 probe raised SIGBUS, SIGSEGV or SIGILL.",
                _ => $"The native JIT probe could not install its signal guard (code {result})."
            };

            return result == 0;
        }

        private static bool IsExecutableMapping(nint address, out string error)
        {
            ulong regionAddress = (ulong)address;
            ulong regionSize = 0;
            uint depth = 0;

            for (int attempt = 0; attempt < 8; attempt++)
            {
                VmRegionSubmapInfo64 info = default;
                uint count = VM_REGION_SUBMAP_INFO_COUNT_64;
                int result = vm_region_recurse_64(SelfTask, ref regionAddress,
                    ref regionSize, ref depth, ref info, ref count);
                if (result != KERN_SUCCESS)
                {
                    error = $"vm_region_recurse_64 failed with Mach error {result}; refusing to execute unverified memory.";
                    return false;
                }

                if (info.IsSubmap != 0)
                {
                    depth++;
                    continue;
                }

                if ((info.Protection & VM_PROT_EXECUTE) == 0)
                {
                    error = $"The kernel reports the RX mapping as non-executable (protection=0x{info.Protection:x}).";
                    return false;
                }

                error = string.Empty;
                return true;
            }

            error = "vm_region_recurse_64 did not resolve the executable mapping.";
            return false;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct VmRegionSubmapInfo64
        {
            public int Protection;
            public int MaximumProtection;
            public uint Inheritance;
            public ulong Offset;
            public uint UserTag;
            public uint PagesResident;
            public uint PagesSharedNowPrivate;
            public uint PagesSwappedOut;
            public uint PagesDirtied;
            public uint ReferenceCount;
            public ushort ShadowDepth;
            public byte ExternalPager;
            public byte ShareMode;
            public int IsSubmap;
            public int Behavior;
            public uint ObjectId;
            public ushort UserWiredCount;
            public ushort Flags;
            public uint PagesReusable;
            public ulong ObjectIdFull;
        }

        private static bool IsDebugged()
        {
            uint status = 0;
            int result = csops(Environment.ProcessId, CS_OPS_STATUS, ref status, sizeof(uint));
            return result == 0 && (status & CS_DEBUGGED) != 0;
        }

        public void Dispose()
        {
            nint rx = RxPtr;
            nint rw = RwPtr;
            RxPtr = nint.Zero;
            RwPtr = nint.Zero;

            if (rw != nint.Zero)
            {
                vm_deallocate(SelfTask, (ulong)rw, Size);
            }

            if (rx != nint.Zero)
            {
                munmap(rx, Size);
            }
        }

        [DllImport("libSystem.B.dylib", EntryPoint = "task_self_trap")]
        private static extern uint task_self_trap();

        [DllImport("melnxjitprobe", EntryPoint = "melnx_jit_probe_execute")]
        private static extern int melnx_jit_probe_execute(nint rx, nint rw);

        [DllImport("libSystem.B.dylib", EntryPoint = "vm_remap", SetLastError = true)]
        private static extern int vm_remap(uint targetTask, ref ulong targetAddress, ulong size,
            ulong mask, int flags, uint sourceTask, ulong sourceAddress, int copy,
            ref uint currentProtection, ref uint maximumProtection, int inheritance);

        [DllImport("libSystem.B.dylib", EntryPoint = "vm_protect", SetLastError = true)]
        private static extern int vm_protect(uint task, ulong address, ulong size,
            int setMaximum, int newProtection);

        [DllImport("libSystem.B.dylib", EntryPoint = "vm_deallocate", SetLastError = true)]
        private static extern int vm_deallocate(uint task, ulong address, ulong size);

        [DllImport("libSystem.B.dylib", EntryPoint = "vm_region_recurse_64", SetLastError = true)]
        private static extern int vm_region_recurse_64(uint task, ref ulong address, ref ulong size,
            ref uint nestingDepth, ref VmRegionSubmapInfo64 info, ref uint infoCount);

        [DllImport("libc", EntryPoint = "csops", SetLastError = true)]
        private static extern int csops(int pid, int operations, ref uint userAddress, int userSize);

        [DllImport("libc", EntryPoint = "sys_icache_invalidate")]
        private static extern void sys_icache_invalidate(nint start, nint length);
    }
}
