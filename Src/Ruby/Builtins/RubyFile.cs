/* ****************************************************************************
 *
 * Copyright (c) Microsoft Corporation. 
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A 
 * copy of the license can be found in the License.html file at the root of this distribution. If 
 * you cannot locate the  Apache License, Version 2.0, please send an email to 
 * ironruby@microsoft.com. By using this source code in any fashion, you are agreeing to be bound 
 * by the terms of the Apache License, Version 2.0.
 *
 * You must not remove this notice, or any other, from this software.
 *
 *
 * ***************************************************************************/

using System;
using System.IO;
using IronRuby.Runtime;
using Microsoft.Scripting.Utils;

namespace IronRuby.Builtins {
    public class RubyFile : RubyIO {
        public string Path { get; set; }

        /// <summary>
        /// The encoding of the string File.open was given, so File#path can hand it back
        /// unchanged.  Null for files opened from a descriptor or from a CLR string.
        /// </summary>
        public RubyEncoding PathEncoding { get; set; }

        /// <summary>
        /// A copy of the string File.open was given, which File#path hands back as MRI's fptr->pathv
        /// is: <see cref="Path"/> is what the system was asked for, and more than one string of an
        /// encoding can name it ("\xC2\xA1" and "\xA1" in ISO-8859-1 both open "\u00A1").
        /// </summary>
        public MutableString OriginalPath { get; set; }

        public RubyFile(RubyContext/*!*/ context)
            : base(context) {
            Path = null;
        }

        public RubyFile(RubyContext/*!*/ context, string/*!*/ path, IOMode mode)
            : base(context, OpenFileStream(context, path, mode), mode & ~IOMode.NoFollow) {
            Path = path;
        }

        public RubyFile(RubyContext/*!*/ context, Stream/*!*/ stream, int descriptor, IOMode mode)
            : base(context, stream, descriptor, mode) {
            Path = null;
        }

        private const int ENXIO = 6;
        // The C function MRI names in the message of an error from opening a file (rb_sysopen): "No such file or directory @
        // rb_sysopen - path". Every Errno OpenFileStream raises carries it.
        private const string SysOpen = "rb_sysopen";
        private const int HResultInvalidName = unchecked((int)0x8007007B);   // HRESULT of ERROR_INVALID_NAME

        // IR_NATIVE_MISSING=0: a missing file is found by the CLR's open, as before perf/enoent.
        private static readonly bool NativeMissingCheck = Environment.GetEnvironmentVariable("IR_NATIVE_MISSING") != "0" &&
            System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux);

        private const int AT_FDCWD = -100, AT_EACCESS = 0x200, F_OK = 0;
        private static readonly int ENOENT = RubyErrno.GetNumber("ENOENT"), ENOTDIR = RubyErrno.GetNumber("ENOTDIR");

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "faccessat", SetLastError = true)]
        private static extern int sys_faccessat(int dirfd, byte[] path, int mode, int flags);

        /// <summary>
        /// Linux: the open of a file that is not there - a rescued `File.open(path) rescue ...', `File.exist?' written as an
        /// open - cost two CLR exceptions (the FileStream's DirectoryNotFoundException or FileNotFoundException, thrown again by
        /// the CLR's own frames) before the Errno, 56 us against CRuby's 3.4. faccessat(2) with AT_EACCESS resolves the path as
        /// open(2) does, with the effective ids: when it says ENOENT or ENOTDIR so would the open (O_RDONLY, no O_CREAT), and
        /// the Errno the CLR's exception would have become is thrown at once, with the same message. Anything else - the file is
        /// there, EACCES, ELOOP, ENAMETOOLONG - goes on to the open, which reports it as before. Only for the operating system's
        /// own file system (not a host's PlatformAdaptationLayer), and the path is made absolute as the FileStream makes it.
        /// </summary>
        private static void ThrowIfMissing(RubyContext/*!*/ context, string/*!*/ path) {
            if (!NativeMissingCheck || !IsOwnFileSystem(context)) {
                return;
            }
            string full;
            try {
                full = System.IO.Path.GetFullPath(path);
            } catch (ArgumentException) {
                return;
            }
            var bytes = System.Text.Encoding.UTF8.GetBytes(full);
            if (Array.IndexOf(bytes, (byte)0) >= 0) {
                return;
            }
            var cpath = new byte[bytes.Length + 1];
            Array.Copy(bytes, cpath, bytes.Length);
            if (sys_faccessat(AT_FDCWD, cpath, F_OK, AT_EACCESS) == 0) {
                return;
            }
            int errno = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            if (errno == ENOENT) {
                throw RubyExceptionData.Unkept(RubyExceptions.CreateENOENT(String.Format("No such file or directory @ rb_sysopen - {0}", path)));
            }
            if (errno == ENOTDIR) {
                throw RubyExceptionData.Unkept(new DirectoryNotFoundException(String.Format("Not a directory @ rb_sysopen - {0}", path)));
            }
        }

        private static bool IsSymbolicLink(string/*!*/ path) {
            try {
                return new FileInfo(path).LinkTarget != null;
            } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException) {
                return false;
            }
        }

        // the operating system's own file system, not a host's PlatformAdaptationLayer (see IOperatingSystemFileSystem)
        private static bool IsOwnFileSystem(RubyContext/*!*/ context) {
            var platform = context.DomainManager.Platform;
            return platform.GetType() == typeof(Microsoft.Scripting.PlatformAdaptationLayer) || platform is IOperatingSystemFileSystem;
        }

        private static bool HasParentComponent(string/*!*/ path) {
            int i = path.IndexOf("..", StringComparison.Ordinal);
            while (i >= 0) {
                if ((i == 0 || path[i - 1] == '/') && (i + 2 == path.Length || path[i + 2] == '/')) {
                    return true;
                }
                i = path.IndexOf("..", i + 1, StringComparison.Ordinal);
            }
            return false;
        }

        /// <summary>
        /// A path with a `..' component, opened by open(2) as it is written (Unix, the operating system's own file system), as
        /// MRI's rb_sysopen opens every path. The kernel resolves `a/..' by going into a and out again: a missing a is ENOENT,
        /// a file a is ENOTDIR, and a symbolic link a leads out of the directory it points at. The CLR's FileStream normalizes
        /// the path as text first (Path.GetFullPath), which opened ./here for "./sub/../here" with no sub, created ./new for
        /// File.write("sub/../new"), and ./x where "link/../x" means the link target's parent's x. One call resolves and opens,
        /// so nothing can change between the two. The flags are the ones the FileStream would have been opened with (the
        /// caller truncates afterwards, as for any other path); the errno is the Errno, named by the path. A directory opened
        /// for reading is a DescriptorStream, as OpenFileStream makes one. Null where this does not apply (Windows, whose
        /// paths fold `..' as text in CRuby too; a path without `..'; a host's PlatformAdaptationLayer).
        /// </summary>
        private static Stream TryOpenWithParentComponents(RubyContext/*!*/ context, string/*!*/ path, FileMode fileMode, FileAccess access) {
            // (browser-wasm has '/' and no libc to P/Invoke: the platform layer opens its files)
            if (System.IO.Path.DirectorySeparatorChar != '/' || OperatingSystem.IsBrowser() || !HasParentComponent(path) || !IsOwnFileSystem(context)
                || path.IndexOf('\0') >= 0) {
                return null;
            }
            int flags = (access == FileAccess.Read ? 0 : access == FileAccess.Write ? 1 : 2) | IOModeNative.CloseOnExec;
            if (fileMode == FileMode.OpenOrCreate) {
                flags |= IOModeNative.CreateIfNotExists;
            } else if (fileMode == FileMode.CreateNew) {
                flags |= IOModeNative.CreateIfNotExists | IOModeNative.ErrorIfExists;
            }
            IntPtr cpath = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8(path);
            int fd, errno;
            try {
                // 0666, less the umask, as MRI's rb_sysopen creates a file
                fd = LibcVariadic.Open(cpath, flags, 0x1b6);
                errno = (fd < 0) ? System.Runtime.InteropServices.Marshal.GetLastWin32Error() : 0;
            } finally {
                System.Runtime.InteropServices.Marshal.FreeCoTaskMem(cpath);
            }
            if (fd < 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateErrno(context, errno, path, SysOpen));
            }
            var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)fd, true);
            try {
                // A directory, which open(2) gives only for reading: a FileStream takes its descriptor as it takes any other
                // (only its path constructors refuse one) and its reads then fail with an IOError; a DescriptorStream's say
                // EISDIR, as MRI's do, as for a directory opened without `..'.
                if ((File.GetAttributes(handle) & FileAttributes.Directory) != 0) {
                    handle.SetHandleAsInvalid();
                    return DescriptorStream.ForDirectory(fd, path);
                }
                return new FileStream(handle, access);
            } catch {
                handle.Dispose();
                throw;
            }
        }

        public static Stream/*!*/ OpenFileStream(RubyContext/*!*/ context, string/*!*/ path, IOMode mode) {
            ContractUtils.RequiresNotNull(path, "path");
            FileAccess access = mode.ToFileAccess();

            FileMode fileMode;
  
            if ((mode & IOMode.CreateIfNotExists) != 0) {
                if ((mode & IOMode.ErrorIfExists) != 0) {
                    access |= FileAccess.Write;
                    fileMode = FileMode.CreateNew;
                } else {
                    fileMode = FileMode.OpenOrCreate;
                }
            } else {
                fileMode = FileMode.Open;
            }

            // O_RDONLY|O_TRUNC and O_RDONLY|O_APPEND are legal on Unix: the file opens
            // read-only (a later write raises IOError "not opened for writing") and
            // O_TRUNC still empties it.  Truncating needs write access on the handle
            // even though the Ruby-level mode stays read-only.
            bool truncateReadOnly = (mode & IOMode.Truncate) != 0 && (access & FileAccess.Write) == 0;
            if (truncateReadOnly) {
                access |= FileAccess.Write;
            }

            if (String.IsNullOrEmpty(path)) {
                // MRI treats the empty path as a missing file, not a bad argument.
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateENOENT("No such file or directory @ rb_sysopen - {0}", path));
            }

            // open(2) with O_NOFOLLOW refuses a symbolic link as the last component
            if ((mode & IOMode.NoFollow) != 0 && path != "NUL" && IsSymbolicLink(path)) {
                throw RubyExceptionData.Unkept(RubyExceptions.CreateErrno(context, RubyErrno.GetNumber("ELOOP"), path, SysOpen));
            }

            Stream stream;
            if (path == "NUL") {
                stream = Stream.Null;
            } else if ((stream = TryOpenWithParentComponents(context, path, fileMode, access)) != null) {
                // opened as written, the kernel resolving `sub/..'; what follows is as for any other path
            } else {
                if (fileMode == FileMode.Open) {
                    ThrowIfMissing(context, path);
                }
                try {
                    stream = context.DomainManager.Platform.OpenInputFileStream(path, fileMode, access, FileShare.ReadWrite);
                } catch (FileNotFoundException) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateENOENT(String.Format("No such file or directory @ rb_sysopen - {0}", path)));
                } catch (DirectoryNotFoundException e) {
                    // The CLR says this for a missing directory on the way to the file and for a
                    // file standing where a directory should be alike; MRI names the path, and
                    // tells the two apart: ENOENT, and ENOTDIR (which is what a CLR
                    // DirectoryNotFoundException surfaces as in Ruby, so it is rethrown as one).
                    for (string parent = System.IO.Path.GetDirectoryName(path); !String.IsNullOrEmpty(parent); parent = System.IO.Path.GetDirectoryName(parent)) {
                        if (File.Exists(parent)) {
                            throw new DirectoryNotFoundException(String.Format("Not a directory @ rb_sysopen - {0}", path), e);
                        }
                        if (Directory.Exists(parent)) {
                            break;
                        }
                    }
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateENOENT(e, "No such file or directory @ rb_sysopen - {0}", path));
                } catch (PathTooLongException e) {
                    // open(2) says ENAMETOOLONG; win32.c maps ERROR_FILENAME_EXCED_RANGE to ENOENT.
                    if (System.IO.Path.DirectorySeparatorChar == '/') {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateErrno(context, RubyErrno.GetNumber("ENAMETOOLONG"), path, SysOpen));
                    }
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateENOENT(e, "No such file or directory @ rb_sysopen - {0}", path));
                } catch (IOException e) {
                    if ((mode & IOMode.ErrorIfExists) != 0) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateEEXIST("File exists @ rb_sysopen - {0}", path));
                    }
                    // On Unix the CLR puts the raw errno in HResult (Interop.GetExceptionForIoErrno);
                    // on Windows HResult is an HRESULT and is negative. ENXIO is what open(2) answers
                    // for /dev/tty without a controlling terminal, and MRI raises Errno::ENXIO there -
                    // a bare IOException would have surfaced as IOError.
                    if (e.HResult == ENXIO && System.IO.Path.DirectorySeparatorChar == '/') {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateENXIO("No such device or address @ rb_sysopen - " + path));
                    }
                    // Windows: a name with a character no file name may hold (<, |, ? ...) is
                    // ERROR_INVALID_NAME, which MRI raises as Errno::EINVAL. method_source opens the
                    // path of a method defined in "<internal:kernel>" and expects a SystemCallError.
                    if (e.HResult == HResultInvalidName) {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateEINVAL(e, "Invalid argument @ rb_sysopen - {0}", path));
                    }
                    // Any other errno open(2) gave (ELOOP for a symbolic link loop, ...) is its Errno,
                    // not the IOError a bare IOException surfaces as.
                    if (e.HResult > 0 && System.IO.Path.DirectorySeparatorChar == '/') {
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateErrno(context, e.HResult, path, SysOpen));
                    }
                    throw;
                } catch (UnauthorizedAccessException e) {
                    // .NET reports opening a directory as an access violation; MRI
                    // distinguishes it, so only a genuine one stays EACCES (which is
                    // what UnauthorizedAccessException already maps to).
                    if (context.DomainManager.Platform.DirectoryExists(path)) {
                        // MRI opens a directory read-only like any other file
                        if (access == FileAccess.Read) {
                            Stream directory = DescriptorStream.TryOpenDirectory(path);
                            if (directory != null) {
                                return directory;
                            }
                        }
                        throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateEISDIR("Is a directory @ rb_sysopen - " + path));
                    }
                    // Named by the path, as MRI's rb_sysopen does ("Permission denied @ rb_sysopen - /etc/x"),
                    // rather than by the CLR's own sentence about it.
                    throw new UnauthorizedAccessException("Permission denied @ rb_sysopen - " + path, e);
                } catch (ArgumentException e) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateEINVAL(e.Message, e));
                }
            }

            var fileStream = stream as FileStream;
            if (fileStream != null) {
                Stream terminal = DescriptorStream.TryWrapTerminal(fileStream);
                if (terminal != null) {
                    return terminal;
                }
            }

            // O_TRUNC does nothing to what cannot be truncated, a FIFO for one
            if ((mode & IOMode.Truncate) != 0 && stream.CanSeek) {
                try {
                    stream.SetLength(0);
                } catch (IOException) {
                    // O_TRUNC is defined to do nothing to anything that is not a regular file, but
                    // ftruncate(2) on a character device reports EINVAL, which .NET raises -- so
                    // File.open("/dev/null", "w") failed outright. A stream that already measures
                    // zero has nothing to truncate either way; anything longer really did fail.
                    if (stream.CanSeek && stream.Length != 0) {
                        throw;
                    }
                }
            }

            return stream;
        }
    }
}