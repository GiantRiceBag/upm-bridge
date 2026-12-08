using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UpmBridge.Editor
{
    // Unity 会将单独访问的 Packages 路径映射到已注册包。迁移时需要直接读写项目磁盘。
    internal static class PhysicalPackageFiles
    {
        internal static string ReadManifest(string path)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return File.ReadAllText(WindowsPath(path));

            const int ReadOnly = 0;
            int descriptor = OpenUnix(path, ReadOnly);
            if (descriptor == -1)
                throw FileError($"无法读取嵌入包清单（{path}）。");

            using (var handle = new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true))
            using (var stream = new FileStream(handle, FileAccess.Read))
            using (var reader = new StreamReader(stream))
                return reader.ReadToEnd();
        }

        internal static void MoveDirectory(string source, string destination)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                if (MoveWindows(WindowsPath(source), WindowsPath(destination)))
                    return;
            }
            else if (RenameUnix(source, destination) == 0)
            {
                return;
            }

            throw FileError($"无法移动包目录（{source} → {destination}）。");
        }

        internal static FileAttributes GetAttributes(string path)
        {
            return File.GetAttributes(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? WindowsPath(path) : path);
        }

        private static string WindowsPath(string path)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
                return @"\\?\UNC\" + path.Substring(2);

            return @"\\?\" + path;
        }

        private static IOException FileError(string message)
        {
            return new IOException(message, new Win32Exception(Marshal.GetLastWin32Error()));
        }

        [DllImport("kernel32.dll", EntryPoint = "MoveFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveWindows(string source, string destination);

        [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
        private static extern int RenameUnix(string source, string destination);

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int OpenUnix(string path, int flags);
    }
}
