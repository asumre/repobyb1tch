# MeloNX 2.7 — Husk-style JIT integration for iOS 17 / pre-TXM

## Target and design decision

This change targets the stated A13 / ARM64e / iOS 17.6.1 configuration, where JIT is enabled for MeloNX through TrollStore Lite. It follows the **pre-TXM self-granted memory path implemented in Husk**.

The distinction matters: Husk's bundled `StikJIT.xcframework` is used by its built-in helper extension, which Husk selects on iOS 26+. On iOS 17, Husk instead relies on an external JIT provider (TrollStore's short attach or StikDebug) to establish the debug/JIT state, then allocates its own executable mappings. TrollStore's short attach does not service the StikDebug `brk #0xf00d` protocol, so this iOS 17 path intentionally does not issue BRK requests or embed the iOS 26 helper extension.

This is not a claim that the iOS 26 StikJIT helper is embedded into MeloNX. It is a port of Husk's applicable pre-TXM JIT substrate and the existing provider hand-off.

## Runtime sequence

1. The JIT provider (TrollStore Lite or StikDebug) marks the running MeloNX process as debugged. The StikDebug URL hand-off includes both `bundle-id` and the current `pid`.
2. On foreground activation, `JITChecker.swift` checks `dynamic-codesigning` / `CS_DEBUGGED` and calls the real Ryujinx cache initializer.
3. `DualMappedJitAllocator` first attempts Darwin `MAP_JIT` and creates a separate RW alias with `vm_remap`.
4. If `MAP_JIT` cannot provide a working mapping, and the process is debugged (or jailbroken), it tries Husk's two pre-TXM layouts: RWX initial mapping then RX, and RX initial mapping then RX. The writable alias is created from the same backing pages with `vm_remap`; it must have maximum write permission and is kept within the ARM64 2 GiB PC-relative window.
5. Before returning the mapping, the allocator queries the kernel's current VM protection, writes `mov w0, #42; ret` through RW, invalidates the RX instruction cache, verifies the RX bytes, and executes the function through RX. Any Mach operation or validation failure aborts initialization.
6. Ryujinx's existing ARM64 translator emits generated code into RW and returns the corresponding RX pointer. Existing cache invalidation remains on the RX address.

The allocator refuses TXM devices. A TXM path requires the separate StikDebug debugger-serviced per-region preparation protocol; it is not silently treated as supported here.

## Changed components

- `src/Ryujinx.Memory/DualMappedJitAllocator.cs`: replaced BreakpointJIT imports with the Husk-style pre-TXM allocator, MAP_JIT and debugged-process fallbacks, RW/RX alias checks, kernel protection query, native ARM64 execute test, and cleanup.
- `src/Ryujinx.Memory/ios-jit-probe.c` and `src/Ryujinx.Library/Ryujinx.Library.csproj`: compile and statically link a small iOS ARM64 probe with the NativeAOT library. The probe uses `sigsetjmp` to catch SIGBUS/SIGSEGV/SIGILL during the test, matching Husk’s guarded self-test.
- `src/Ryujinx.Memory/MemoryManagerUnixHelper.cs`: translates the Darwin `MAP_JIT` flag for the iOS allocator. The unrelated legacy `MemoryManagementUnix` JIT allocation path is kept unchanged.
- `src/Ryujinx.Memory/MemoryBlock.cs`: removes the BreakpointJIT detach call; the selected pre-TXM path has no BRK detach handshake.
- `src/Ryujinx.Cpu/LightningJit/Translator.cs`: uses the serialized dual-mapping initializer and fails explicitly if the code cache cannot be allocated.
- `src/Ryujinx.Cpu/Signal/NativeSignalHandler.cs`: flushes the RX instruction cache after writing its generated handler through the RW alias.
- `src/MeloNX/MeloNX/Common/JITChecker.swift`: validates the real Ryujinx dual-mapped cache instead of a permissions-only test mapping.
- `src/MeloNX/MeloNX/Common/JIT/EnableJIT.swift`: StikDebug hand-off supplies PID and bundle ID; the obsolete TXM-era inline script was removed from this pre-TXM path.
- `src/MeloNX/MeloNX/Info.plist`: allows `canOpenURL` checks for TrollStore Lite (`apple-magnifier`) and the optional JIT providers.
- `src/MeloNX/MeloNX/UI/MeloNXApp.swift`: enables the dual-mapped cache on physical pre-TXM iOS and removes the old global breakpoint handler invocation.
- `src/MeloNX/MeloNX.xcodeproj/project.pbxproj`: removes the BreakpointJIT embed-phase membership.
- Deleted `src/MeloNX/MeloNX/Common/JIT26Breakpoint.swift` and `src/MeloNX/MeloNX/Dependencies/BreakpointJIT.framework`.

## Compatibility boundaries

- The ARM64 Ryujinx JIT backend, MoltenVK, emulator core, and MeloNX settings UI are left in place.
- The new allocator is for pre-TXM iOS. The code explicitly rejects TXM rather than attempting to use the wrong mechanism.
- The built-in `StikJIT.xcframework` and the iOS 26-only Husk Helper Extension are not copied into MeloNX for this iOS 17 target. The target flow uses TrollStore Lite / external StikDebug plus Husk's local pre-TXM allocator. The `StikJIT.xcframework` bundled by Husk is not loaded on iOS 17.
- The allocator's execute self-test is performed at initialization. The native probe checks the VM region's execute protection before branching and catches synchronous SIGBUS/SIGSEGV/SIGILL with `sigsetjmp`, as Husk does. A kernel-level kill (for example, jetsam/SIGKILL) is not recoverable by this guard.

## Build and verification status

Static source checks were performed in this environment: no remaining BreakpointJIT framework/API references were found under `src/`; the Xcode project and Info.plist parse; and the changed Swift files pass `swiftc -frontend -parse`. The C# allocator and NativeAOT project integration were structurally reviewed, but no C# compiler or Apple SDK was available to compile the C shim or NativeAOT output.

An iOS build or device test was not possible here: this is a Linux workspace without Xcode / `xcodebuild` or the .NET SDK / `dotnet`. In addition, the uploaded archive does not include the original repository-root build assets referenced by the project: `distribution/ios/build.sh`, `distribution/legal/THIRDPARTY.md`, and `LICENSE.txt`. Restore those from the complete MeloNX checkout before using its existing build target.

After restoring the full repository, build the `Ryujinx.Library` NativeAOT iOS arm64 dylib using the checkout's `distribution/ios/build.sh`, then build the `MeloNX` Xcode target for a physical iPhone. In MeloNX settings, select `TrollStore` as the JIT provider, invoke TrollStore Lite's Open with JIT flow, return to MeloNX, and confirm the JIT check succeeds before testing games.

The following remain **unverified** until built and run on the iPhone 11 Pro: NativeAOT compilation, Swift app type-check/link, Mach API resolution in the signed app, actual RW/RX allocation and ARM64 self-test, Ryujinx initialization, Undertale, Mii Maker, MoltenVK interaction, and whether the reported `EXC_BAD_ACCESS` is eliminated. The supplied crash PC is not sufficient on its own to attribute the original fault to JIT. The native probe's `sigsetjmp` guard protects the synchronous test branch, but an OS-level kill (for example, jetsam/SIGKILL) cannot be recovered by that guard.
