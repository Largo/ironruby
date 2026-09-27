/* ****************************************************************************
 *
 * Floating-point arguments to a variadic C function.
 *
 * libffi's ffi_prep_cif_var exists because a variadic call is not an ordinary
 * call on every ABI.  A calli with a fixed signature is an ordinary call, so
 * what a variadic callee needs beyond that has to be arranged here, per ABI:
 *
 *   System V x86-64 (Linux, macOS, the BSDs):  the caller puts in AL an upper
 *     bound on the number of vector registers the arguments use, and the
 *     callee's prologue saves xmm0-7 for va_arg only when AL is non-zero.  A
 *     calli leaves in AL whatever the JIT last had in RAX - measured on .NET 8
 *     and 10, the low byte of some address, which is non-zero most of the time
 *     and silently drops every double when it is not.  .NET has no way to say
 *     "vararg" either: CallingConventions.VarArgs and __arglist throw
 *     InvalidProgramException ("Vararg calling convention not supported") on
 *     every non-Windows platform.  So the call goes through a stub:
 *
 *         mov  al, 8            ; b0 08            8 is always a valid bound
 *         jmp  [rip + 4088]     ; ff 25 f8 0f 00 00
 *
 *     eight bytes of machine code that jump to the real function without
 *     touching the stack, so the callee returns straight to the thunk.  The
 *     stubs live on a page that is written once, before it is made read+execute;
 *     each stub's target is read from the data page right after it (4096 bytes
 *     past the stub, less the 8 already stepped over), which stays read+write
 *     and never executable.  One stub per target address, made on first use.
 *
 *   Windows x64:  a variadic callee reads every variadic argument - doubles too -
 *     from the home area its prologue fills from RCX, RDX, R8 and R9, so a
 *     variadic double has to travel in the integer register for its position.
 *     No machine code is needed: the double is passed as the long long with the
 *     same bits.  (The caller is supposed to put it in both registers; a
 *     prototyped variadic callee only ever reads the integer one.)
 *
 *   AAPCS64 as Linux uses it:  variadic arguments go exactly where fixed ones
 *     would and va_start saves both register files, so an ordinary calli is right.
 *
 *   32-bit x86:  everything is on the stack; an ordinary calli is right.
 *
 *   Apple arm64 puts *every* variadic argument on the stack, and Windows arm64
 *   passes variadic doubles in general registers; neither is expressible as a
 *   calli signature without knowing how the JIT will assign registers, so
 *   Apple arm64 refuses variadic calls and Windows arm64 refuses variadic
 *   doubles (as does every other architecture), with NotImplementedError.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using IronRuby.Builtins;
using IronRuby.Runtime;

namespace IronRuby.StandardLibrary.Fiddle {

    public static partial class FiddleOps {

        internal static class Variadics {

            internal enum FloatPolicy {
                /// <summary>An ordinary calli passes variadic doubles correctly.</summary>
                Plain,
                /// <summary>SysV x86-64: call through a stub that sets AL.</summary>
                SetVectorCount,
                /// <summary>Win64: pass a variadic double as the integer with its bits.</summary>
                GeneralRegisters,
                /// <summary>Nothing here knows how; refuse variadic doubles.</summary>
                Unsupported,
            }

            internal static readonly FloatPolicy Policy = ChoosePolicy();

            /// <summary>
            /// Apple arm64 passes every variadic argument on the stack, which a calli with
            /// the same parameter list puts in registers; there is no correct way to make
            /// such a call here at all.
            /// </summary>
            internal static readonly bool Unavailable =
                RuntimeInformation.ProcessArchitecture == Architecture.Arm64 &&
                RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

            private static FloatPolicy ChoosePolicy() {
                switch (RuntimeInformation.ProcessArchitecture) {
                    case Architecture.X64:
                        return IsWindows ? FloatPolicy.GeneralRegisters : FloatPolicy.SetVectorCount;
                    case Architecture.X86:
                        return FloatPolicy.Plain;
                    case Architecture.Arm64:
                        if (IsWindows || RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) {
                            return FloatPolicy.Unsupported;
                        }
                        return FloatPolicy.Plain;
                    default:
                        return FloatPolicy.Unsupported;
                }
            }

            #region The SysV x86-64 stub pages

            private const int PageSize = 4096;
            private const int StubSize = 8;
            private const int StubsPerPage = PageSize / StubSize;

            private const int PROT_READ = 1, PROT_WRITE = 2, PROT_EXEC = 4;
            private const int MAP_PRIVATE = 2;

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate IntPtr MmapFn(IntPtr addr, UIntPtr length, int prot, int flags, int fd, IntPtr offset);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int MprotectFn(IntPtr addr, UIntPtr length, int prot);

            private static readonly object _lock = new object();
            private static readonly Dictionary<IntPtr, IntPtr>/*!*/ _stubs = new Dictionary<IntPtr, IntPtr>();
            private static IntPtr _page;
            private static int _used = StubsPerPage;
            private static MmapFn _mmap;
            private static MprotectFn _mprotect;

            /// <summary>The stub that sets AL and jumps to <paramref name="target"/>.</summary>
            internal static IntPtr SetVectorCountStub(IntPtr target) {
                lock (_lock) {
                    IntPtr stub;
                    if (_stubs.TryGetValue(target, out stub)) {
                        return stub;
                    }
                    if (_used == StubsPerPage) {
                        _page = MapStubPage();
                        _used = 0;
                    }
                    // the data slot is written before the stub's address is handed out
                    Marshal.WriteIntPtr(_page, PageSize + _used * StubSize, target);
                    stub = _page + _used * StubSize;
                    _used++;
                    _stubs[target] = stub;
                    return stub;
                }
            }

            /// <summary>
            /// Two pages: the first filled with stubs and then made read+execute, the second
            /// holding one target address per stub and left read+write.
            /// </summary>
            private static IntPtr MapStubPage() {
                if (_mmap == null) {
                    IntPtr mmap, mprotect;
                    if (MainProgramHandle == IntPtr.Zero ||
                        !NativeLibrary.TryGetExport(MainProgramHandle, "mmap", out mmap) ||
                        !NativeLibrary.TryGetExport(MainProgramHandle, "mprotect", out mprotect)) {
                        throw Refuse("mmap and mprotect are not available in this process");
                    }
                    _mmap = Marshal.GetDelegateForFunctionPointer<MmapFn>(mmap);
                    _mprotect = Marshal.GetDelegateForFunctionPointer<MprotectFn>(mprotect);
                }

                int mapAnonymous = RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? 0x20 : 0x1000;
                IntPtr page = _mmap(IntPtr.Zero, (UIntPtr)(2 * PageSize), PROT_READ | PROT_WRITE,
                    MAP_PRIVATE | mapAnonymous, -1, IntPtr.Zero);
                if (page == IntPtr.Zero || page == new IntPtr(-1)) {
                    throw Refuse("mmap failed");
                }

                // mov al, 8 ; jmp qword ptr [rip + (PageSize - StubSize)]
                int disp = PageSize - StubSize;
                var stub = new byte[] {
                    0xB0, 0x08,
                    0xFF, 0x25, (byte)disp, (byte)(disp >> 8), (byte)(disp >> 16), (byte)(disp >> 24),
                };
                var code = new byte[PageSize];
                for (int i = 0; i < StubsPerPage; i++) {
                    Buffer.BlockCopy(stub, 0, code, i * StubSize, StubSize);
                }
                Marshal.Copy(code, 0, page, PageSize);

                if (_mprotect(page, (UIntPtr)PageSize, PROT_READ | PROT_EXEC) != 0) {
                    throw Refuse("the system refused to make a page executable");
                }
                return page;
            }

            private static Exception/*!*/ Refuse(string why) {
                return new NotImplementedError(
                    "a floating-point variadic argument cannot be passed here: " + why +
                    ", and the System V x86-64 ABI needs a few bytes of machine code to set AL for it");
            }

            #endregion
        }
    }
}
